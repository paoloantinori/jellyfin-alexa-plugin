#!/usr/bin/env python3
"""JF-995 v1.1 (JF-1003): offline RVH mining loop, maintainer-side only.

Reads Alexa voice-history dumps, finds the spoken phrases that matched
nothing (a null/absent/Unknown intent, or a FallbackIntent delivery) and
the phrases that were stolen by built-in transport intents, clusters the
recurring shapes deterministically, and emits a PROPOSED-ROWS REPORT for
maintainer review. The tool proposes; it never changes models. Zero
plugin footprint: this script and its tests are the whole surface, and it
is read-only over its inputs (no network, no skill, no file writes except
the report path given with --report).

INPUT-AGNOSTIC DESIGN (the recorded JF-995 maintainer constraint: any
history source). Accept one or more dump files (--input, repeatable, each
value may be a glob). Three shapes are auto-detected per file:

1. JSONL / JSON list rows, flattened (fields matched by name):

   text      transcription | utterance | text | phrase
   timestamp timestamp | timestampMS | date | creationTime | creationTimestamp
   intent    intentName | intent | alexaIntentName
   skill     skillName | skill
   device    device | deviceName | deviceType
   locale    locale | alexaLocale

2. JSONL / JSON list rows in the NATIVE RVH v2 shape (the hassio dump,
   first-class since v1.1): objects with no known top-level text alias
   but a conversionDetails.ASR_REPLACEMENT_TEXT list. The transcription
   is the first non-null transcriptText in that list; the timestamp is
   the top-level creationTimestamp (epoch ms); intent, skillName, and
   deviceType come from the top level. Rows of this shape that carry no
   transcriptText anywhere (PROFILE-only rows, empty ASR replacements)
   are silently skipped and counted as no-transcript rows, never errors.
   Epoch-millis timestamps are normalized to local-time ISO dates at
   ingestion, so raw epoch values never appear anywhere user-facing.

ROUTING CLASSIFIER (v1.1, live-dump-verified): RVH v2 dumps carry an
always-empty skillName, so the INTENT is the primary routing identity; a
NON-EMPTY skillName (flattened dumps) is routing evidence too. A row is
matched-nothing when its intent is null/absent/Unknown or contains
"FallbackIntent". A row with any other non-null intent is OTHER-SKILL
traffic (a CaldaiaIntent row with skillName="" did reach another skill);
other-skill rows are excluded from the interesting set and reported as a
one-line count, pass --all to include them. --skill-scope (repeatable)
names intents that belong to your skill; scoped rows count as in-scope
traffic (in the report only under --all, like any successful traffic).
Text-shape rows (pasted, no intent data) stay matched-nothing.

WAKE-WORD NOISE FILTER (v1.1): transcripts that normalize to exactly a
wake word (alexa, echo, amazon, computer; case-insensitive, alone) are
false wakes: excluded from clustering and from the interesting set even
under --all, and reported as a wake-word-only count (plus a Warnings
note when nonzero).

3. Plain text / CSV (the manual-paste shape): one utterance per line. A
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
import datetime
import glob
import io
import json
import re
import sys
from collections import defaultdict, namedtuple

EXIT_OK = 0
EXIT_NO_INPUT = 2

# Field-name candidate lists for the JSON shape, keyed by our canonical
# record field. First key present in the object wins (per file, the same
# mapping is reused once detected).
FIELD_ALIASES = {
    "text": ("transcription", "utterance", "text", "phrase"),
    "timestamp": ("timestamp", "timestampMS", "date", "creationTime", "creationTimestamp"),
    "intent": ("intentName", "intent", "alexaIntentName"),
    "skill": ("skillName", "skill"),
    "device": ("device", "deviceName", "deviceType"),
    "locale": ("locale", "alexaLocale"),
}

# Native RVH v2 dump shape: the transcript lives nested inside
# conversionDetails.ASR_REPLACEMENT_TEXT[].transcriptText, never at the
# top level (JF-1003 fix 3).
NATIVE_TRANSCRIPT_CONTAINER = "conversionDetails"
NATIVE_TRANSCRIPT_KEY = "ASR_REPLACEMENT_TEXT"
NATIVE_TRANSCRIPT_FIELD = "transcriptText"

# Wake words (JF-1003 fix 1): a transcript that normalizes to exactly one
# of these, alone, is a false wake / wake-only capture. Checked against
# the normalized transcript BEFORE any head stripping.
WAKE_WORDS = frozenset({"alexa", "echo", "amazon", "computer"})

# Parse outcome for one dump file. no_transcript counts native RVH rows
# that carried no transcriptText (silently skipped); native marks that
# the file was read through the nested RVH extraction (report note).
ParseResult = namedtuple(
    "ParseResult", ["rows", "shape", "warning", "no_transcript", "native"], defaults=[0, False]
)

# Built-in transport/media intents that are the documented steal class
# (CLAUDE.md: pause/resume plus the nine delivered-without-name intents;
# StopIntent included because bare "stop" claims are the reported shape).
# Lowercase by contract (JF-1003 review): the classifier is case-insensitive
# end to end, so an "amazon.pauseintent" spelling must not degrade to
# other-skill.
BUILT_IN_STEAL_INTENTS = {
    "amazon.cancelintent",
    "amazon.loopoffintent",
    "amazon.looponintent",
    "amazon.nextintent",
    "amazon.pauseintent",
    "amazon.previousintent",
    "amazon.repeatintent",
    "amazon.resumeintent",
    "amazon.shuffleoffintent",
    "amazon.shuffleonintent",
    "amazon.startoverintent",
    "amazon.stopintent",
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


def _looks_like_epoch_ms(value):
    """Value-magnitude bound, not digit count: epoch-ms for 2001-2286 AD
    spans 1e12 to 1e13, while compact YYYYMMDDHHMMSS dates (20261201103000)
    sit at ~2e13, so the numeric range cleanly separates them where a
    12-plus-digit regex cannot (both are 12-14 digits)."""
    text = str(value).strip()
    if not text.isdigit():
        return False
    return 1e12 <= int(text) < 1e13


class Row:
    __slots__ = ("text", "timestamp", "intent", "skill", "device", "locale", "source", "native")

    def __init__(self, text, timestamp, intent, skill, device, locale, source, native=False):
        self.text = text
        self.timestamp = timestamp
        self.intent = intent
        self.skill = skill
        self.device = device
        self.locale = locale
        self.source = source
        # True when the transcription came from the nested RVH extraction
        # rather than a top-level text alias.
        self.native = native


def normalize_text(text):
    """Lowercase, strip punctuation, collapse whitespace."""
    lowered = text.lower()
    stripped = PUNCT_RE.sub(" ", lowered)
    return WS_RE.sub(" ", stripped).strip()


def is_wake_word_only(text):
    """True when the transcript normalizes to exactly a wake word, alone
    (JF-1003 fix 1): the false-wake / wake-only captures that would
    otherwise drown the report as one giant noise cluster."""
    return normalize_text(text) in WAKE_WORDS


def wake_word_list():
    """The wake-word vocabulary as report prose, derived from WAKE_WORDS
    so adding a word updates every output site at once."""
    return "/".join(sorted(WAKE_WORDS))


def normalize_timestamp(value):
    """Ingestion-side timestamp normalization: epoch-millis values become
    local-time ISO dates; anything else (already ISO, or free text from a
    flattened dump) passes through unchanged. Applied where rows are
    built, so every stored timestamp is ISO-shaped, cluster date sorting
    is total across mixed dump kinds, and raw epoch millis never reach
    any user-facing output (JF-1003 fix 3 polish)."""
    if value and _looks_like_epoch_ms(value):
        try:
            return datetime.datetime.fromtimestamp(int(value) / 1000).isoformat(
                sep=" ", timespec="seconds"
            )
        except (OverflowError, OSError, ValueError):
            return value
    return value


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


def _intent_key(row):
    """The ONE intent normalization: stripped and lowercased (classify and
    is_matched_nothing share it; the strip/no-strip divergence was a drift)."""
    return (row.intent or "").strip().lower()


def _is_matched_nothing_key(row, lowered_intent):
    """The matched-nothing core over the pre-normalized intent key (classify
    computes the key once and threads it here; is_matched_nothing wraps it
    for its public shape)."""
    if (row.skill or "").strip():
        return False
    return not lowered_intent or lowered_intent == "unknown" or "fallbackintent" in lowered_intent


def is_matched_nothing(row):
    """MATCHED-NOTHING (the tool's target class): the utterance routed
    nowhere. Contract (JF-1003, live-dump-verified, two rounds): the
    INTENT is the primary routing identity (RVH v2 dumps carry an
    always-empty skillName, and the v1 "empty skillName means it never
    reached a skill" reading is wrong: CaldaiaIntent rows with
    skillName="" did reach another skill); a NON-EMPTY skillName is ALSO
    routing evidence on flattened rows (a row that reached a skill with a
    null intent is not matched-nothing). A row is matched-nothing when
    its skill is empty AND its intent is null/absent/Unknown (text-shape
    pasted rows carry no intent data and land here) or when its intent
    contains "fallbackintent" (case-insensitive; the Echo.SDK fallback
    delivery)."""
    # JF-1003 review: a NON-EMPTY skillName is routing evidence too (the
    # flattened shape carries it; only the native RVH dumps have it always
    # empty), so a row that reached a named skill with a null intent is NOT
    # matched-nothing. Intent-only applies when skillName is empty/absent.
    return _is_matched_nothing_key(row, _intent_key(row))


def classify(row, skill_scopes=()):
    """One of 'fallback', 'steal', 'other-skill', or None (the single
    classification source; row_is_interesting and cluster_class both
    derive from it).

    'fallback' is the matched-nothing class (is_matched_nothing);
    'steal' is the built-in transport/media steal class; 'other-skill'
    is traffic that routed to ANOTHER skill: any non-null non-fallback
    intent not named in skill_scopes. None is in-scope skill traffic,
    an intent named in skill_scopes (the --skill-scope set, lowercased
    once by main); it enters the report only under --all, exactly like
    v1 successful traffic.

    cluster_class and the report's per-class totals call this WITHOUT
    scopes by design: scopes only separate other-skill from in-scope
    traffic, and neither consumer distinguishes those two."""
    lowered_intent = _intent_key(row)
    if _is_matched_nothing_key(row, lowered_intent):
        return "fallback"
    if lowered_intent in BUILT_IN_STEAL_INTENTS:
        return "steal"
    if lowered_intent in skill_scopes:
        return None
    return "other-skill"


def row_is_interesting(row, include_all, skill_scopes=()):
    if include_all:
        return True
    kind = classify(row, skill_scopes)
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
    """One of 'fallback', 'steal', or 'other' (only reached with --all).
    Other-skill and in-scope traffic both render as 'other' so cluster
    rendering stays byte-identical to v1; the other-skill total lives in
    the summary table instead."""
    kind = classify(row)
    return kind if kind in ("fallback", "steal") else "other"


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


def native_transcript_from_obj(obj):
    """First non-null transcriptText inside conversionDetails.ASR_REPLACEMENT_TEXT
    (the native RVH v2 shape; the transcript never sits at the top level
    there). Only the ASR replacement list is read: in the real dumps the
    wake-word captures, arbitration rows, and routine/tap rows carry their
    replacement text there, while CUSTOMER_TRANSCRIPT rows are separate
    general-speech records this mining loop does not consume."""
    details = obj.get(NATIVE_TRANSCRIPT_CONTAINER)
    if not isinstance(details, dict):
        return None
    items = details.get(NATIVE_TRANSCRIPT_KEY)
    if not isinstance(items, list):
        return None
    for item in items:
        if not isinstance(item, dict):
            continue
        text = item.get(NATIVE_TRANSCRIPT_FIELD)
        if isinstance(text, str) and text.strip():
            return text.strip()
    return None


def is_native_rvh_row(obj):
    """True for any row of a native RVH dump (conversionDetails present).
    Rows of this shape that yield no transcriptText are no-transcript
    skips counted in the summary, never unknown-shape errors."""
    return isinstance(obj.get(NATIVE_TRANSCRIPT_CONTAINER), dict)


def record_from_obj(obj, source):
    text = None
    for alias in FIELD_ALIASES["text"]:
        value = obj.get(alias)
        if isinstance(value, str) and value.strip():
            text = value.strip()
            break
    native = False
    if text is None:
        # No top-level text alias: try the nested RVH extraction (a
        # top-level alias always wins, so flattened dumps are unaffected).
        text = native_transcript_from_obj(obj)
        native = text is not None
    if text is None:
        return None

    def first(*names):
        for name in names:
            value = obj.get(name)
            if value is not None and str(value).strip():
                return str(value).strip()
        return None

    timestamp = normalize_timestamp(first(*FIELD_ALIASES["timestamp"]))
    intent = first(*FIELD_ALIASES["intent"])
    skill_raw = None
    for alias in FIELD_ALIASES["skill"]:
        if alias in obj:
            skill_raw = obj.get(alias)
            break
    # Present-but-empty keeps "" (the RVH v2 skillName shape). The v1.1
    # classifier reads the skill field as routing evidence when present
    # future use and stays parse-compatible with flattened dumps.
    skill = None if skill_raw is None else (str(skill_raw).strip() or "")
    return Row(
        text=text,
        timestamp=timestamp,
        intent=intent,
        skill=skill,
        device=first(*FIELD_ALIASES["device"]),
        locale=first(*FIELD_ALIASES["locale"]),
        source=source,
        native=native,
    )


def _collect_rows(objects, source):
    """Shared JSON-object consumer. Returns (rows, no_transcript, native):
    parsed rows, the count of native RVH rows that carried no transcript,
    and whether any row came from (or was skipped by) the nested shape."""
    rows = []
    no_transcript = 0
    native = False
    for obj in objects:
        rec = record_from_obj(obj, source)
        if rec is not None:
            rows.append(rec)
            native = native or rec.native
        elif is_native_rvh_row(obj):
            no_transcript += 1
            native = True
    return rows, no_transcript, native


def parse_dump(path):
    """Parse one dump file. Returns a ParseResult (rows, shape, warning,
    no_transcript, native) where shape is one of 'jsonl', 'json-list',
    'text-csv', or 'unknown'; no_transcript counts native RVH rows that
    carried no transcriptText (silently skipped, JF-1003 fix 3) and
    native marks a file read through the nested RVH extraction."""
    try:
        with open(path, encoding="utf-8", errors="replace") as handle:
            content = handle.read()
    except OSError as exc:
        return ParseResult([], "unknown", f"unreadable: {exc}")

    stripped = content.strip()
    if not stripped:
        return ParseResult([], "unknown", "empty file")

    # Shape detection: JSON list first (whole-document), then JSONL
    # (first non-empty line parses as a JSON object), then text/CSV.
    if stripped.startswith("["):
        try:
            value = json.loads(stripped)
        except json.JSONDecodeError:
            value = None
        if isinstance(value, list):
            objects = []
            non_objects = 0
            for obj in value:
                if isinstance(obj, dict):
                    objects.append(obj)
                else:
                    # A non-object entry is a lost entry all the same;
                    # count it so size discrepancies surface in a warning
                    # instead of silently vanishing (the JSONL branch
                    # counts its non-object lines the same way).
                    non_objects += 1
            rows, no_transcript, native = _collect_rows(objects, path)
            warning = None
            if non_objects:
                warning = (
                    f"{non_objects} non-object entr{'y' if non_objects == 1 else 'ies'} "
                    "skipped (possible truncation)"
                )
            return ParseResult(rows, "json-list", warning, no_transcript, native)

    first_line = next((ln for ln in stripped.splitlines() if ln.strip()), "")
    first_line = first_line.strip()
    if first_line.startswith("{"):
        try:
            probe = json.loads(first_line)
        except json.JSONDecodeError:
            probe = None
        if isinstance(probe, dict):
            objects = []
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
                    objects.append(obj)
                else:
                    # Valid JSON but not an object: a lost line all the
                    # same, counted so line-vs-row discrepancies surface
                    # in the truncation warning instead of silently
                    # vanishing (review finding).
                    skipped += 1
            rows, no_transcript, native = _collect_rows(objects, path)
            if rows or no_transcript:
                warning = None
                if skipped:
                    warning = (
                        f"{skipped} unparseable line{'s' if skipped != 1 else ''} "
                        "skipped (possible truncation)"
                    )
                return ParseResult(rows, "jsonl", warning, no_transcript, native)
            # JSON-shaped but no recognizable text field: unknown, never
            # let JSON rows degrade into text utterances.
            return ParseResult([], "unknown", "JSON rows carry no known text field")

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
        return ParseResult([], "unknown", "no utterance rows found")
    return ParseResult(rows, "text-csv", None)


def parse_file(path):
    """v1-compatible triple (rows, shape, warning); parse_dump carries the
    v1.1 counters (no-transcript rows, native-RVH flag) that main consumes."""
    result = parse_dump(path)
    return result.rows, result.shape, result.warning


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
        # Sort on a separator-canonicalized key: ingestion-normalized epoch
        # values use a space ("2026-12-04 23:30:00") while pass-through ISO
        # timestamps keep "T", and on the same calendar day " " sorts before
        # "T", so a raw sort could reverse a mixed-kind range (review
        # finding; the values themselves keep their native rendering).
        self.dates = sorted(
            (row.timestamp or "" for row, _t, _s in all_rows),
            key=lambda d: d.replace("T", " "),
        )
        self.samples = [row.text for row, _t, _s in all_rows]

    def date_range(self):
        known = [d for d in self.dates if d]
        if not known:
            return "n/a"
        # Values are ingestion-normalized (epoch-ms already became local
        # ISO), so the plain sort is total across mixed dump kinds.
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


def render_report(
    per_locale,
    shapes,
    warnings,
    min_cluster,
    include_all,
    wake_word_rows=0,
    other_skill_rows=0,
    no_transcript_rows=0,
):
    out = io.StringIO()
    out.write("# JF-995 v1 RVH mining report\n\n")
    out.write("PROPOSED-ROWS REPORT: this tool proposes; it never changes models. ")
    out.write("Action labels are heuristic v1; the maintainer and the ")
    out.write("nlu-debug-protocol decide.\n\n")
    out.write("Routing classification is intent-based (RVH v2 dumps carry an ")
    out.write("always-empty skillName, so the intent is the primary routing identity\n")
    out.write("(a non-empty skillName on flattened rows is routing evidence too): ")
    out.write("matched-nothing means a null/absent/Unknown intent or a FallbackIntent ")
    out.write("delivery; any other non-null intent is other-skill traffic, excluded ")
    out.write("from the interesting set unless --all is passed (name your own intents ")
    out.write("with --skill-scope). Wake-word-only captures (a transcript normalizing ")
    out.write(f"to exactly {wake_word_list()}) are noise and never cluster. ")
    out.write("Epoch-millis timestamps are rendered in this host's local time; ")
    out.write("timestamps already in another format pass through as given.\n\n")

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
    if include_all:
        out.write(f"| other-skill rows (included via --all) | {other_skill_rows} |\n")
    else:
        out.write(f"| other-skill rows (excluded, pass --all to include) | {other_skill_rows} |\n")
    out.write(f"| wake-word-only rows | {wake_word_rows} |\n")
    out.write(f"| no-transcript rows (all files, pre-locale-filter) | {no_transcript_rows} |\n")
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
        description="JF-995 v1.1 offline RVH mining: cluster unmatched voice-history phrases and propose model rows."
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
        help="Include every row, not only matched-nothing and steal-suspect rows (other-skill rows included; wake-word-only rows stay excluded).",
    )
    parser.add_argument(
        "--skill-scope",
        action="append",
        dest="skill_scope",
        metavar="INTENT",
        help="Intent name that belongs to your skill (repeatable, case-insensitive): rows carrying it count as in-scope traffic instead of other-skill. RVH dumps never name skills (skillName is always empty), so intent names are the primary routing identity (a non-empty skillName still counts as routing evidence on flattened rows).",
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
    no_transcript_total = 0
    for path in paths:
        result = parse_dump(path)
        if result.warning is not None and result.shape == "unknown":
            warnings.append(f"{path}: skipped ({result.warning})")
            shapes.append((path, "unknown", 0, result.warning))
            continue
        readable += 1
        note = "native RVH v2" if result.native else ""
        if result.warning is not None:
            warnings.append(f"{path}: {result.warning}")
            note = f"{note}; {result.warning}" if note else result.warning
        shapes.append((path, result.shape, len(result.rows), note))
        all_rows.extend(result.rows)
        no_transcript_total += result.no_transcript

    if readable == 0:
        for warning in warnings:
            print(f"warning: {warning}", file=sys.stderr)
        print("error: no input files found or readable", file=sys.stderr)
        return EXIT_NO_INPUT

    # Locale filter first so every row-level summary count (interesting,
    # matched-nothing, steal, other-skill, wake-word-only) describes the
    # same population; no-transcript is a parse-level metric and stays
    # per-file by nature.
    scoped_rows = all_rows
    if args.locale:
        want = args.locale.lower()
        scoped_rows = [row for row in scoped_rows if locale_key(row) == want]
        if all_rows and not scoped_rows:
            warnings.append(
                "--locale excluded every row (native RVH v2 and pasted rows "
                "carry no locale field and bucket under unknown-locale); the "
                "report is EMPTY by that filter, not by absence of data"
            )

    # Wake-word noise next (JF-1003 fix 1): bare wake words are excluded
    # from clustering and from the interesting set even under --all. One
    # predicate pass partitions the rows; the count is the noise side.
    wake_word_count = 0
    considered = []
    for row in scoped_rows:
        if is_wake_word_only(row.text):
            wake_word_count += 1
        else:
            considered.append(row)
    if wake_word_count:
        warnings.append(
            f"{wake_word_count} wake-word-only row{'s' if wake_word_count != 1 else ''} "
            f"excluded as noise (transcript normalizes to exactly {wake_word_list()})"
        )

    skill_scopes = {scope.lower() for scope in args.skill_scope or ()}

    interesting = [row for row in considered if row_is_interesting(row, args.all, skill_scopes)]
    other_skill_count = sum(1 for row in considered if classify(row, skill_scopes) == "other-skill")

    per_locale = defaultdict(list)
    buckets = defaultdict(list)
    for row in interesting:
        buckets[locale_key(row)].append(row)
    for locale, rows in buckets.items():
        per_locale[locale] = build_clusters(rows, head_patterns)

    report = render_report(
        per_locale,
        shapes,
        warnings,
        args.min_cluster,
        args.all,
        wake_word_rows=wake_word_count,
        other_skill_rows=other_skill_count,
        no_transcript_rows=no_transcript_total,
    )
    if args.report:
        with open(args.report, "w", encoding="utf-8") as handle:
            handle.write(report)
        print(f"report written to {args.report}")
    else:
        sys.stdout.write(report)
    return EXIT_OK


if __name__ == "__main__":
    sys.exit(main())
