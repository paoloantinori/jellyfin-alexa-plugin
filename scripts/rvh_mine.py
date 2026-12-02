#!/usr/bin/env python3
"""JF-995 v1: offline RVH mining loop, maintainer-side only.

Reads Alexa voice-history dumps, finds the spoken phrases that matched
nothing (AMAZON.FallbackIntent rows, or rows that never reached a skill)
and the phrases that were stolen by built-in transport intents, clusters
the recurring shapes deterministically, and emits a PROPOSED-ROWS REPORT
for maintainer review. The tool proposes; it never changes models. Zero
plugin footprint: this script and its tests are the whole surface, and it
is read-only over its inputs (no network, no skill, no file writes except
the report path given with --report).

INPUT-AGNOSTIC DESIGN (the recorded JF-995 maintainer constraint: any
history source). Accept one or more dump files (--input, repeatable, each
value may be a glob). Two shapes are auto-detected per file:

1. JSONL / JSON list rows (the hassio RVH pull shape): objects whose
   fields are matched by name against the table below.

   text      transcription | utterance | text | phrase
   timestamp timestamp | timestampMS | date | creationTime
   intent    intentName | intent | alexaIntentName
   skill     skillName | skill
   device    device | deviceName
   locale    locale | alexaLocale

   An empty skillName means the utterance never reached a skill, which
   counts as matched-nothing. intentName containing "FallbackIntent"
   means the NLU matched nothing. A built-in transport/media intent with
   a content-shaped transcription counts as the steal class.

2. Plain text / CSV (the manual-paste shape): one utterance per line. A
   first line that looks like a header (contains "transcription" or
   "utterance") is skipped. These rows carry no intent/skill data, so
   every row is treated as potentially matched-nothing.

Unknown shapes are skipped with a warning on stderr, never a crash.

Exit codes: 0 ok, 2 no input files found or readable.

CLUSTERING (deterministic, no ML): each transcription is normalized
(lowercase, punctuation stripped, whitespace collapsed, then a leading
wake/invocation head removed when one of the head patterns matches; the
default heads are the it/en invocation names "mia collezione", "jellyfin
player", "chiedi a", "ask"; override/extend with repeated --head-pattern,
regex syntax). Clusters form in two passes: exact normalized-duplicate
groups first, then groups sharing a near-duplicate key (same first two
tokens and a similar token-length bucket) merge into one cluster; the
heuristic is labeled v1 in the report. Each cluster reports count, date
range, sample transcription, intents seen, and a proposed ACTION category
(new-carrier candidate / new-sample candidate / noise). The classification
is CONSERVATIVE and labeled heuristic: the report proposes, the maintainer
and the nlu-debug-protocol decide.

Usage:

    python3 scripts/rvh_mine.py --input 'rvh/*.jsonl' --report /tmp/rvh.md
    python3 scripts/rvh_mine.py --input pasted.txt --locale it
    python3 scripts/rvh_mine.py --input dump.json --all --min-cluster 2
"""

import argparse
import csv
import glob
import io
import json
import re
import sys
from collections import defaultdict

EXIT_OK = 0
EXIT_NO_INPUT = 2

# Field-name candidate lists for the JSON shape, keyed by our canonical
# record field. First key present in the object wins (per file, the same
# mapping is reused once detected).
FIELD_ALIASES = {
    "text": ("transcription", "utterance", "text", "phrase"),
    "timestamp": ("timestamp", "timestampMS", "date", "creationTime"),
    "intent": ("intentName", "intent", "alexaIntentName"),
    "skill": ("skillName", "skill"),
    "device": ("device", "deviceName"),
    "locale": ("locale", "alexaLocale"),
}

# Built-in transport/media intents that are the documented steal class
# (CLAUDE.md: pause/resume plus the nine delivered-without-name intents;
# StopIntent included because bare "stop" claims are the reported shape).
BUILT_IN_STEAL_INTENTS = {
    "AMAZON.CancelIntent",
    "AMAZON.LoopOffIntent",
    "AMAZON.LoopOnIntent",
    "AMAZON.NextIntent",
    "AMAZON.PauseIntent",
    "AMAZON.PreviousIntent",
    "AMAZON.RepeatIntent",
    "AMAZON.ResumeIntent",
    "AMAZON.ShuffleOffIntent",
    "AMAZON.ShuffleOnIntent",
    "AMAZON.StartOverIntent",
    "AMAZON.StopIntent",
}

DEFAULT_HEAD_PATTERNS = [
    r"mia\s+collezione",
    r"jellyfin\s+player",
    r"chiedi\s+a\b",
    r"\bask\b",
]

# A transcription on a built-in transport intent counts as content-shaped
# (and thus a steal suspect) when it has at least this many tokens after
# normalization. Two tokens is the pure-transport band ("la musica").
CONTENT_TOKEN_FLOOR = 3

# Token-length bucket width for the near-duplicate heuristic (v1): rows
# with the same first two tokens cluster together when their token counts
# land in the same bucket of this width.
LENGTH_BUCKET = 2

PUNCT_RE = re.compile(r"[^\w\s]", re.UNICODE)
WS_RE = re.compile(r"\s+")


class Row:
    __slots__ = ("text", "timestamp", "intent", "skill", "device", "locale", "source")

    def __init__(self, text, timestamp, intent, skill, device, locale, source):
        self.text = text
        self.timestamp = timestamp
        self.intent = intent
        self.skill = skill
        self.device = device
        self.locale = locale
        self.source = source


def normalize_text(text):
    """Lowercase, strip punctuation, collapse whitespace."""
    lowered = text.lower()
    stripped = PUNCT_RE.sub(" ", lowered)
    return WS_RE.sub(" ", stripped).strip()


def strip_head(tokens, head_patterns):
    """Remove leading wake/invocation heads when patterns match them.

    Patterns are applied to the normalized string anchored at the START
    only (re.match), one match each per pass, and passes repeat while any
    pattern removes something, bounded at 3 passes, so a chained head
    ("chiedi a mia collezione di ...") strips to the bare tail while an
    interior token that merely resembles a head word ("metti ask la
    musica jazz") is preserved. A user-supplied pattern that already
    carries a leading ^ anchor has it stripped here (the tool anchors
    every pattern itself; a doubled ^ is harmless but noisy). Returns
    (tokens_after_head, head_was_stripped).
    """
    if not tokens:
        return tokens, False
    current = " ".join(tokens)
    stripped_any = False
    for _pass in range(3):
        changed = False
        for pattern in head_patterns:
            if pattern.startswith("^"):
                pattern = pattern[1:]
            try:
                match = re.match(pattern, current, flags=re.IGNORECASE)
            except re.error as exc:
                print(f"warning: bad head pattern {pattern!r}: {exc}", file=sys.stderr)
                continue
            if match is None:
                continue
            remainder = WS_RE.sub(" ", current[match.end():]).strip()
            if remainder and remainder != current:
                current = remainder
                changed = True
                stripped_any = True
        if not changed:
            break
    return (current.split(), True) if stripped_any else (tokens, False)


def is_content_shaped(tokens):
    """A transport-intent row with a content-shaped transcription is the
    steal class. Three or more tokens is content; shorter shapes are the
    pure transport band and stay out of the steal bucket (conservative)."""
    return len(tokens) >= CONTENT_TOKEN_FLOOR


def is_fallback_row(row):
    """Matched nothing: a FallbackIntent delivery, a skillName that is
    empty (never reached a skill), or a text-shape row carrying no intent
    data at all (the manual-paste shape is pasted as interesting)."""
    if row.intent is None and row.skill is None:
        return True
    if row.intent and "FallbackIntent" in row.intent:
        return True
    if row.skill is not None and not row.skill.strip():
        return True
    return False


def classify(row):
    """One of 'fallback', 'steal', or None (the single classification source;
    row_is_interesting and cluster_class both derive from it)."""
    if is_fallback_row(row):
        return "fallback"
    if row.intent in BUILT_IN_STEAL_INTENTS:
        return "steal"
    return None


def row_is_interesting(row, include_all):
    if include_all:
        return True
    kind = classify(row)
    if kind == "fallback":
        # The unmatched tail is interesting at ANY length: a 1-2-token
        # fallback row ("pink floyd" after the head stripped) is exactly
        # the phrase this tool exists to find. The token floor is a steal
        # class concept only (below).
        return True
    if kind == "steal":
        tokens = normalize_text(row.text).split()
        return is_content_shaped(tokens)
    return False


def cluster_class(row):
    """One of 'fallback', 'steal', or 'other' (only reached with --all)."""
    return classify(row) or "other"


def locale_key(row):
    loc = (row.locale or "").strip()
    if not loc:
        return "unknown-locale"
    # "it-IT" style values bucket under their language code, matching the
    # --locale CLI shape.
    return loc.split("-")[0].lower()


def iter_input_paths(input_values):
    seen = []
    for value in input_values:
        matches = sorted(glob.glob(value))
        if matches:
            seen.extend(matches)
        else:
            seen.append(value)
    deduped = []
    had = set()
    for path in seen:
        if path not in had:
            had.add(path)
            deduped.append(path)
    return deduped


def record_from_obj(obj, source):
    text = None
    for alias in FIELD_ALIASES["text"]:
        value = obj.get(alias)
        if isinstance(value, str) and value.strip():
            text = value.strip()
            break
    if text is None:
        return None

    def first(*names):
        for name in names:
            value = obj.get(name)
            if value is not None and str(value).strip():
                return str(value).strip()
        return None

    timestamp = first(*FIELD_ALIASES["timestamp"])
    intent = first(*FIELD_ALIASES["intent"])
    skill_raw = None
    for alias in FIELD_ALIASES["skill"]:
        if alias in obj:
            skill_raw = obj.get(alias)
            break
    # Distinguish "field present but empty" (never reached a skill) from
    # "field absent": present-but-empty keeps "" so is_fallback_row sees it.
    skill = None if skill_raw is None else (str(skill_raw).strip() or "")
    return Row(
        text=text,
        timestamp=timestamp,
        intent=intent,
        skill=skill,
        device=first(*FIELD_ALIASES["device"]),
        locale=first(*FIELD_ALIASES["locale"]),
        source=source,
    )


def rows_from_json_value(value, source):
    if isinstance(value, list):
        for obj in value:
            if isinstance(obj, dict):
                rec = record_from_obj(obj, source)
                if rec is not None:
                    yield rec
        return
    if isinstance(value, dict):
        rec = record_from_obj(value, source)
        if rec is not None:
            yield rec


def parse_file(path):
    """Parse one dump file. Returns (rows, shape, warning_or_None) where
    shape is one of 'jsonl', 'json-list', 'text-csv', or 'unknown'."""
    try:
        with open(path, encoding="utf-8", errors="replace") as handle:
            content = handle.read()
    except OSError as exc:
        return [], "unknown", f"unreadable: {exc}"

    stripped = content.strip()
    if not stripped:
        return [], "unknown", "empty file"

    # Shape detection: JSON list first (whole-document), then JSONL
    # (first non-empty line parses as a JSON object), then text/CSV.
    if stripped.startswith("["):
        try:
            value = json.loads(stripped)
        except json.JSONDecodeError:
            value = None
        if isinstance(value, list):
            return list(rows_from_json_value(value, path)), "json-list", None

    first_line = next((ln for ln in stripped.splitlines() if ln.strip()), "")
    first_line = first_line.strip()
    if first_line.startswith("{"):
        try:
            probe = json.loads(first_line)
        except json.JSONDecodeError:
            probe = None
        if isinstance(probe, dict):
            rows = []
            skipped = 0
            for line in stripped.splitlines():
                line = line.strip()
                if not line:
                    continue
                try:
                    obj = json.loads(line)
                except json.JSONDecodeError:
                    skipped += 1
                    continue
                if isinstance(obj, dict):
                    rec = record_from_obj(obj, path)
                    if rec is not None:
                        rows.append(rec)
            if rows:
                warning = None
                if skipped:
                    warning = (
                        f"{skipped} unparseable line{'s' if skipped != 1 else ''} "
                        "skipped (possible truncation)"
                    )
                return rows, "jsonl", warning
            # JSON-shaped but no recognizable text field: unknown, never
            # let JSON rows degrade into text utterances.
            return [], "unknown", "JSON rows carry no known text field"

    # Text / CSV: one utterance per line. A header-looking first line
    # (it names known field aliases) switches the file to headered-CSV
    # parsing: the column named by a text-field alias is the utterance,
    # other columns are ignored. Without a header, each line is taken
    # verbatim as one utterance.
    lines = [ln.strip() for ln in stripped.splitlines() if ln.strip()]
    first_lower = lines[0].lower()
    header_names = [alias for names in FIELD_ALIASES.values() for alias in names]
    looks_like_header = any(alias in first_lower for alias in FIELD_ALIASES["text"]) or (
        "," in first_lower
        and sum(1 for alias in header_names if alias in first_lower) >= 3
    )
    texts = None
    if looks_like_header:
        header_row = next(csv.reader([lines[0]]))
        text_idx = None
        for idx, cell in enumerate(header_row):
            if cell.strip().lower() in FIELD_ALIASES["text"]:
                text_idx = idx
                break
        if text_idx is not None:
            texts = []
            for line in lines[1:]:
                fields = next(csv.reader([line]), None)
                if fields and len(fields) > text_idx and fields[text_idx].strip():
                    texts.append(fields[text_idx].strip())
        # text_idx still None: the line LOOKS like a header (an alias
        # appears as a substring) but no cell maps exactly to a text
        # column, so headered parsing is impossible. Fall through to the
        # plain per-line utterance path rather than losing the dump; the
        # header line itself is EXCLUDED (it IS a header), the rest are
        # read verbatim.
    if texts is None:
        texts = lines[1:] if looks_like_header else lines
    rows = [
        Row(text=t, timestamp=None, intent=None, skill=None, device=None, locale=None, source=path)
        for t in texts
    ]
    if not rows:
        return [], "unknown", "no utterance rows found"
    return rows, "text-csv", None


class _Cluster:
    def __init__(self, members, variants, all_rows, head_stripped):
        self.variants = variants
        self.rows = all_rows
        self.count = len(all_rows)
        tokens = all_rows[0][1]
        if len(members) > 1:
            # A merged near-duplicate cluster is presented by its shared
            # head shape: the first two tokens plus the variant count.
            self.representative = " ".join(tokens[:2]) + " ..."
        else:
            self.representative = " ".join(tokens)
        self.head_stripped = head_stripped
        self.classes = sorted({cluster_class(row) for row, _t, _s in all_rows})
        self.intents = sorted({row.intent for row, _t, _s in all_rows if row.intent})
        self.dates = sorted((row.timestamp or "") for row, _t, _s in all_rows)
        self.samples = [row.text for row, _t, _s in all_rows]

    def date_range(self):
        known = [d for d in self.dates if d]
        if not known:
            return "n/a"
        if len(known) == 1:
            return known[0]
        return f"{known[0]} .. {known[-1]}"

    def action(self, min_cluster):
        """Heuristic v1 action label, conservative by construction.

        - new-carrier candidate: the phrase recurs AND a wake/invocation
          head was stripped, meaning users address the skill with a head
          shape that the model then failed on.
        - new-sample candidate: the phrase recurs (count >= min_cluster)
          without a head, the classic unmatched tail shape.
        - noise: anything else, singletons included. The report proposes;
          the maintainer and the nlu-debug-protocol decide.
        """
        if self.count >= min_cluster and self.head_stripped:
            return "new-carrier candidate"
        if self.count >= min_cluster:
            return "new-sample candidate"
        return "noise"


def build_clusters(rows, head_patterns):
    """Deterministic two-pass clustering over interesting rows.

    Pass 1 groups by exact normalized text (after head-stripping). Pass 2
    merges clusters whose near-duplicate keys agree: same first two tokens
    and the same token-length bucket. The near-duplicate heuristic is v1
    and documented as such in the report.
    """
    exact = defaultdict(list)
    for row in rows:
        norm = normalize_text(row.text).split()
        tokens, stripped = strip_head(norm, head_patterns)
        if not tokens:
            tokens = norm
        key = " ".join(tokens)
        exact[key].append((row, tokens, stripped))

    near = defaultdict(list)
    for key, members in exact.items():
        tokens = members[0][1]
        head2 = tuple(tokens[:2]) if len(tokens) >= 2 else (tokens[0],)
        bucket = len(tokens) // LENGTH_BUCKET
        near[(head2, bucket)].append((key, members))

    clusters = []
    for groups in near.values():
        members = [r for _k, g in groups for r in g]
        any_stripped = any(stripped for _k, g in groups for _r, _t, stripped in g)
        clusters.append(_Cluster(groups, [(k, len(g)) for k, g in groups], members, any_stripped))
    clusters.sort(key=lambda c: (-c.count, c.representative))
    return clusters


def render_report(per_locale, shapes, warnings, min_cluster, include_all):
    out = io.StringIO()
    out.write("# JF-995 v1 RVH mining report\n\n")
    out.write("PROPOSED-ROWS REPORT: this tool proposes; it never changes models. ")
    out.write("Action labels are heuristic v1; the maintainer and the ")
    out.write("nlu-debug-protocol decide.\n\n")

    total = sum(c.count for clusters in per_locale.values() for c in clusters)
    # Per-class totals count ROWS, not clusters: a mixed cluster's full
    # count must not land in both totals when one of its classes merely
    # appears in cluster.classes alongside another.
    fallback_total = 0
    steal_total = 0
    for clusters in per_locale.values():
        for c in clusters:
            for row, _t, _s in c.rows:
                kind = classify(row)
                if kind == "fallback":
                    fallback_total += 1
                elif kind == "steal":
                    steal_total += 1
    cluster_total = sum(len(clusters) for clusters in per_locale.values())

    out.write("## Summary\n\n")
    out.write("| metric | value |\n|---|---|\n")
    out.write(f"| interesting rows | {total} |\n")
    out.write(f"| matched-nothing rows | {fallback_total} |\n")
    out.write(f"| steal-suspect rows | {steal_total} |\n")
    out.write(f"| clusters | {cluster_total} |\n")
    out.write(f"| min-cluster threshold | {min_cluster} |\n")
    out.write(f"| include-all mode | {'yes' if include_all else 'no'} |\n\n")

    out.write("## Input shapes detected\n\n")
    out.write("| file | shape | rows | note |\n|---|---|---|---|\n")
    for path, shape, count, note in shapes:
        out.write(f"| {path} | {shape} | {count} | {note or ''} |\n")
    out.write("\n")

    if warnings:
        out.write("## Warnings\n\n")
        for warning in warnings:
            out.write(f"- {warning}\n")
        out.write("\n")

    out.write("## Clustering heuristic (v1)\n\n")
    out.write("Normalization: lowercase, punctuation stripped, whitespace ")
    out.write("collapsed, leading wake/invocation head removed. Exact ")
    out.write("normalized-duplicate groups form first; groups sharing the ")
    out.write("same first two tokens and the same token-length bucket merge ")
    out.write("into one cluster. Near-duplicate merging is heuristic v1, ")
    out.write("documented here so the maintainer can judge every group.\n\n")

    for locale in sorted(per_locale):
        clusters = per_locale[locale]
        out.write(f"## Locale: {locale}\n\n")
        for cluster in clusters:
            action = cluster.action(min_cluster)
            out.write(
                f"### {cluster.representative}\n\n"
                f"- count: {cluster.count}\n"
                f"- date range: {cluster.date_range()}\n"
                f"- classes: {', '.join(cluster.classes)}\n"
                f"- intents seen: {', '.join(cluster.intents) or 'none'}\n"
                f"- proposed action: {action}\n"
            )
            if len(cluster.variants) > 1:
                variant_list = ", ".join(f"'{v}' x{n}" for v, n in cluster.variants)
                out.write(f"- variants: {variant_list}\n")
            head_rows = cluster.samples[:3]
            tail_rows = cluster.samples[-3:]
            out.write(f"- head rows: {'; '.join(head_rows)}\n")
            out.write(f"- tail rows: {'; '.join(tail_rows)}\n\n")
    return out.getvalue()


def main(argv=None):
    parser = argparse.ArgumentParser(
        description="JF-995 v1 offline RVH mining: cluster unmatched voice-history phrases and propose model rows."
    )
    parser.add_argument(
        "--input",
        action="append",
        required=True,
        help="Dump file or glob; repeatable.",
    )
    parser.add_argument("--report", help="Write the markdown report here (default stdout).")
    parser.add_argument(
        "--locale",
        help="Bucket only rows whose locale starts with this language code (e.g. it). Default: all locales.",
    )
    parser.add_argument(
        "--all",
        action="store_true",
        help="Include every row, not only matched-nothing and steal-suspect rows.",
    )
    parser.add_argument(
        "--head-pattern",
        action="append",
        dest="head_patterns",
        help="Regex for a leading wake/invocation head to strip; repeatable. Default: it/en invocation names.",
    )
    parser.add_argument(
        "--min-cluster",
        type=int,
        default=2,
        help="Minimum cluster count for a new-sample/new-carrier proposal (default 2).",
    )
    args = parser.parse_args(argv)

    head_patterns = args.head_patterns or DEFAULT_HEAD_PATTERNS

    paths = iter_input_paths(args.input)
    readable = 0
    all_rows = []
    shapes = []
    warnings = []
    for path in paths:
        rows, shape, warning = parse_file(path)
        if warning is not None and shape == "unknown":
            warnings.append(f"{path}: skipped ({warning})")
            shapes.append((path, "unknown", 0, warning))
            continue
        readable += 1
        shapes.append((path, shape, len(rows), warning or ""))
        if warning is not None:
            warnings.append(f"{path}: {warning}")
        all_rows.extend(rows)

    if readable == 0:
        for warning in warnings:
            print(f"warning: {warning}", file=sys.stderr)
        print("error: no input files found or readable", file=sys.stderr)
        return EXIT_NO_INPUT

    interesting = [row for row in all_rows if row_is_interesting(row, args.all)]
    if args.locale:
        want = args.locale.lower()
        interesting = [row for row in interesting if locale_key(row) == want]

    per_locale = defaultdict(list)
    buckets = defaultdict(list)
    for row in interesting:
        buckets[locale_key(row)].append(row)
    for locale, rows in buckets.items():
        per_locale[locale] = build_clusters(rows, head_patterns)

    report = render_report(per_locale, shapes, warnings, args.min_cluster, args.all)
    if args.report:
        with open(args.report, "w", encoding="utf-8") as handle:
            handle.write(report)
        print(f"report written to {args.report}")
    else:
        sys.stdout.write(report)
    return EXIT_OK


if __name__ == "__main__":
    sys.exit(main())
