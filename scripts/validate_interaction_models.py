#!/usr/bin/env python3
"""Validate all interaction model JSON files for structural correctness and cross-locale consistency.

Catches the failure modes that have caused broken models in the past:
  - Malformed JSON
  - Missing required fields (invocationName, intents, types)
  - Slot type inconsistencies (same slot name, different type across intents)
  - AMAZON.SearchQuery coexistence violations
  - Cross-locale intent drift (locale X missing an intent others have)
  - Undefined slot types (slot references a type not in the types array)
  - Intents with zero sample utterances
  - Duplicate sample utterances within an intent
  - CJK slot-glue: a slot ref whose brace sits directly against a CJK
    character (Hiragana, Katakana, CJK punctuation, ideographs incl.
    Extension A, halfwidth katakana, fullwidth forms) with no ASCII
    space; SMAPI rejects it at build time (JF-638, after the three
    live incidents JF-513, JF-326, JF-636). The halfwidth/fullwidth
    ranges are also banned anywhere in a sample, glue-adjacent or
    not (JF-644)
  - DecadeSuggestions drift (JF-996): every decade a locale's
    DecadeSuggestions speech names must exist as a value or synonym of
    that locale's Decade slot type in templates/<locale>.yaml, and the
    sentence must keep at least two resolvable citations; a template
    edit renaming or removing a decade otherwise dead-ends the spoken
    follow-up on device with no server-side signal. The pure core's
    broken-case battery lives in tests/scripts/test_decade_guard.py.

WARNING-level checks (never affect the exit code; error-level checks do, and the
CI validate-models job has been blocking on errors since JF-556):
  - Bare album carriers: a PlayAlbumIntent sample whose carrier text does not
    name the media noun, in locales whose album slot is an AMAZON.* free-text
    type (CLAUDE.md anti-pattern #11; the catalog-backed AlbumName architecture
    of it-IT is skipped automatically via the slot type, not a locale list).
  - Stale NLU fixtures: a PlayAlbumIntent fixture utterance whose carrier shape
    matches no current sample of that intent in that locale (heuristic; caught
    the JF-459 case where a fixture referenced a deleted sample and only a
    manual profile-nlu probe noticed). Guards the fixtures mirror only; the
    remaining sample mirrors (docs/, docs-site/) stay manual (CLAUDE.md
    anti-pattern #11 lists them all).
  - VOICE_COMMANDS.md row drift (JF-513.1 item 7): every hand-maintained row
    must map to a model intent and list only utterances the model still
    carries, every custom intent with samples must have a row, and every md
    section must correspond to a model file. Partial rows are the table's
    documented convention and are not warned.
  - BrowseCategory id drift (JF-468): every locale must carry the English
    canonical ids artists/albums/songs on the shared concept values, and
    every locale other than it-IT must carry no ids beyond those three.
    it-IT also ids its extra it-IT-only concepts (film, serie, playlist,
    ...), which are deliberately not enumerated here.
  - Token-ownership collisions (JF-954.2, Phase 11): a word that is at the
    same time a carrier word of one intent and an entry of the custom type
    another intent uses (the issue #46 class), when the finding is NOT in
    scripts/nlu_static/token_collision_baseline.json. Implemented in
    scripts/nlu_static/token_collisions.py; regenerate that baseline with
    `python3 scripts/nlu_static/cli.py tokens --update-baseline` only when
    the new collisions are deliberate design.
  - Fixture slot values versus slot type vocabulary (JF-954.3, Phase 12): a
    fixture row whose pinned value is not a value or synonym of the effective
    slot type, an any-value row whose utterance carries no entry of a STATIC
    type, or a fixture slot no expected intent declares (CLAUDE.md
    anti-pattern #8, the Breaking Bad class). Implemented in
    scripts/nlu_static/fixture_vocab.py. Committed-mode rows on CATALOG
    types are expected (library-only values the committed seed lacks) and
    are counted in one summary line instead of warned per row.
  - es trio PlayEpisodeIntent mirroring: RETIRED by JF-855. The generator's
    `mirror` directive sources the es-MX / es-US PlayEpisode samples from
    templates/es-ES.yaml minus the declared exclude rows, so the mirroring is
    enforced at generation time and the JF-844.1 warning lint (plus its
    whitelist tables and its pytest harness) is gone. What the mechanism does
    NOT cover, and what stayed linted: the per-locale one-shot word-order
    check (JF-549, PLAY_EPISODE_ONESHOT_PREFIXES) is a cross-vocabulary
    presence invariant, not a mirroring one, and a NEW es locale that should
    join the mirror group but hand-authors instead is a maintainer decision
    the mechanism cannot express (the retired lint's coverage finding; a new
    locale is a review-heavy change and the template headers document the
    directive).
  - Template regen equality (JF-316): every locale that has a YAML template
    (templates/<locale>.yaml) must regenerate its committed model JSON
    byte-identically. A mismatch means the committed JSON was hand-edited
    past the template (or the template was edited without regenerating);
    the template is the one writer. Along the same walk, the JellyfinArtist
    static seed (JF-415) must stay identical across the en-* family (it-IT's
    block legitimately differs); that sub-check retires when the generator
    owns the seed from a shared table.

Exit code: 0 if all checks pass, 1 if any error found. Warnings alone exit 0.
--verbose prints every warning instead of the first 20.
"""

import json
import re
import sys
from collections.abc import Callable

import yaml
from pathlib import Path

from generate_interaction_model import (  # the one layout owner + its type-value grammar
    MODELS_DIR,
    build_type_value,
)
from nlu_static.normalize import SLOT_PLACEHOLDER_RE  # the one placeholder regex

FIXTURES_DIR = Path(__file__).resolve().parent.parent / "tests" / "integration" / "fixtures"

# Intents that are expected to exist in all locales
# (Amazon built-in intents may vary, so we only check custom intents)
REQUIRED_CUSTOM_INTENTS = {
    "MarkFavoriteIntent",
    "UnmarkFavoriteIntent",
    "MediaInfoIntent",
    "PlayFavoritesIntent",
    "PlayAlbumIntent",
    "PlayArtistSongsIntent",
    "PlayBookIntent",
    "PlayChannelIntent",
    "PlayIntent",
    "PlayLastAddedIntent",
    "PlayPlaylistIntent",
    "PlaySongIntent",
    "PlayVideoIntent",
    "PlayRandomIntent",
    "PlayByGenreIntent",
    "PlayByDecadeIntent",
    "PlayMoodMusicIntent",
    "ContinueWatchingIntent",
    "GoToChapterIntent",
    "InProgressMediaListIntent",
    "BrowseLibraryIntent",
    "RecommendIntent",
    "SleepTimerIntent",
    "PlayEpisodeIntent",
    "LoopSongOnIntent",
    "AddToQueueIntent",
    "PlayNextIntent",
    "ClearQueueIntent",
    "ListQueueIntent",
    "PlayRadioIntent",
    "TurnRadioOnIntent",
    "TurnRadioOffIntent",
    "LearnMyVoiceIntent",
    "WhoAmIIntent",
    "QueryArtistLibraryIntent",
    "PlayPodcastIntent",
    "SearchMediaIntent",
    "SetReminderIntent",
    "QueryRecentlyAddedIntent",
    "FollowMeIntent",
}

# Intents that legitimately may not have slots
SLOTLESS_INTENTS = {
    "PlayIntent",
    "PlayFavoritesIntent",
    "PlayRandomIntent",
    "ContinueWatchingIntent",
    "InProgressMediaListIntent",
    "LoopSongOnIntent",
    "ClearQueueIntent",
    "ListQueueIntent",
    "TurnRadioOnIntent",
    "TurnRadioOffIntent",
    "LearnMyVoiceIntent",
    "WhoAmIIntent",
    "FollowMeIntent",
}

# Media nouns a PlayAlbumIntent carrier must name, keyed by language prefix.
# SOURCE OF TRUTH: CLAUDE.md "Interaction Model Anti-Patterns" #11 (bare album
# carriers); if that table changes, change this one in the same commit. The
# truncated stems ('lbum', 'لبوم') intentionally match both plain and
# accented/case variants ('album', 'Album', 'álbum', 'ألبوم') without needing
# unicode accent folding; matching is case-insensitive.
ALBUM_CARRIER_NOUNS: dict[str, list[str]] = {
    "en": ["lbum", "record"],
    "de": ["lbum", "Platte"],
    "es": ["lbum", "disco"],
    "fr": ["lbum", "disque"],
    "pt": ["lbum"],
    "nl": ["lbum"],
    "ar": ["لبوم"],
    "ja": ["アルバム"],
    "hi": ["एल्बम"],
}

# Queue nouns a LoopAllOnIntent sample must name, keyed by language prefix.
# SOURCE OF TRUTH: the queue word of each locale's own ListQueue/ClearQueue
# vocabulary, i.e. exactly the word every JF-904 queue carrier uses, verified
# against all 17 committed models (JF-905). A LoopAllOnIntent sample that drops
# the queue noun regresses to the bare-loop class JF-902 eliminated (a bare
# loop sample is repeat-ONE, so a queue utterance routed there silently
# repeats the wrong thing). Deliberately a QUEUE-word subset: several locales'
# queue intents also carry a playlist/lista word (en 'clear my playlist', de
# 'Lösche meine Playlist', es 'Limpia mi lista'); a repeat-all carrier phrased
# with that word is NOT accepted, it warns, so wording a LoopAllOn sample away
# from the queue noun is always a conscious decision. Truncated stems match
# orthographic variants without unicode folding, same rationale as
# ALBUM_CARRIER_NOUNS: fr 'attente' survives straight vs typographic apostrophe
# drift inside "file d'attente"; ar 'نتظار' drops the leading alif (the ALBUM
# ar precedent) so the hamza variants انتظار/إنتظار and the article-elided form
# all match. Matching is case-insensitive; a stem inside an unrelated token
# also passes (the #10 substring trade, warning level is the net).
QUEUE_CARRIER_NOUNS: dict[str, list[str]] = {
    "en": ["queue"],
    "de": ["Warteschlange"],
    "es": ["cola"],
    "fr": ["attente"],
    "it": ["coda"],
    "ja": ["キュー"],
    "nl": ["wachtrij"],
    "pt": ["fila"],
    "hi": ["कतार"],
    "ar": ["نتظار"],
}

# CJK text glued to a slot ref is an SMAPI build failure (JF-638; live
# InvalidCharInSamples/InvalidSample hits: JF-513 {musician}を再生, JF-326
# 星{star_rating}で, JF-636 速度{speed}). The documented rule
# (templates/ja-JP.yaml header) allows ONLY a regular ASCII space between a
# slot and adjacent CJK text, so there is no legitimate glued form to exempt.
# U+3000 (ideographic space) sits inside the span on purpose: the same header
# bans it in samples entirely, so a U+3000 "separator" must flag, not pass.
# JF-644 widens the class with the Halfwidth/Fullwidth Forms tail and lowers
# the ideograph floor to Extension A (U+3400), staying contiguous.
_FULLWIDTH_FORMS = (0xFF01, 0xFF5E)  # fullwidth ASCII variants
_HALFWIDTH_KATAKANA = (0xFF66, 0xFF9D)  # halfwidth katakana


def _is_banned_ff(ch: str) -> bool:
    # Both spans the ja-JP template header bans from samples outright
    # (InvalidCharInSamples, live-verified on U+FF1F).
    o = ord(ch)
    return (
        _FULLWIDTH_FORMS[0] <= o <= _FULLWIDTH_FORMS[1]
        or _HALFWIDTH_KATAKANA[0] <= o <= _HALFWIDTH_KATAKANA[1]
    )


def _is_cjk(ch: str) -> bool:
    # One contiguous span covers CJK punctuation (U+3000-U+303F, including
    # U+3000), Hiragana (U+3040-U+309F), and Katakana (U+30A0-U+30FF, incl.
    # ー U+30FC); the second covers CJK Unified Ideographs including
    # Extension A (U+3400-U+4DBF) through U+9FFF; the tail joins
    # _is_banned_ff, whose characters are banned anyway, so a glue-adjacent
    # occurrence is certainly wrong.
    o = ord(ch)
    return 0x3000 <= o <= 0x30FF or 0x3400 <= o <= 0x9FFF or _is_banned_ff(ch)


# BrowseCategory slot-value id conventions (JF-468). Every locale carries the
# English canonical ids on the three concepts shared across the model family
# (artists/albums/songs); every locale other than it-IT carries ids on
# exactly those three values. it-IT ids its extra it-IT-only concepts too
# (film, serie, playlist, ...), so only the shared three are pinned for it,
# never the extras (they may evolve). The rule is per-locale, NOT keyed on
# the templated/hand-maintained split, which shifts as JF-316 milestones
# land; the constant below is named *_TEMPLATE_LOCALE for historical
# reasons (it-IT was the only templated locale when JF-468 landed) and
# marks the extra-concepts exemption only.
BROWSE_CATEGORY_SHARED_IDS = {"artists", "albums", "songs"}
BROWSE_CATEGORY_TEMPLATE_LOCALE = "it-IT"


def load_model(path: Path) -> dict | None:
    """Load and return the languageModel from a model file, or None on parse error."""
    try:
        with open(path) as f:
            data = json.load(f)
    except json.JSONDecodeError as e:
        print(f"  FAIL: {path.name}: Invalid JSON: {e}")
        return None

    lm = data.get("languageModel")
    if lm is None:
        print(f"  FAIL: {path.name}: Missing top-level 'languageModel' key")
        return None

    return lm


def intent_by_name(lm: dict, name: str) -> dict | None:
    """Return the intent dict with this name, or None if the locale lacks it."""
    return next((i for i in lm.get("intents", []) if i.get("name") == name), None)


def _carrier_misses_noun(sample: str, lowered_nouns: list[str]) -> bool:
    """True when a sample's placeholder-stripped carrier names none of the nouns.

    The ONE noun-match rule behind the #10 album and #12 loop carrier checks:
    placeholders are stripped first (a slot named like the noun must not defeat
    detection), then _lint_normalize (lowercase + whitespace collapse) makes
    the containment case-insensitive. Checks #10/#12 own their extra gates
    (which intent, which samples, the #10 free-text-slot condition) and their
    warning wording; only this match rule is shared so it cannot drift.
    """
    carrier = _lint_normalize(SLOT_PLACEHOLDER_RE.sub("", sample))
    return not any(n in carrier for n in lowered_nouns)


def validate_single_model(locale: str, lm: dict) -> tuple[list[str], list[str]]:
    """Validate a single locale's languageModel.

    Returns (errors, warnings) where errors are structural issues that break
    the model and warnings are quality issues (duplicates, zero samples).
    """
    errors: list[str] = []
    warnings: list[str] = []
    prefix = f"  [{locale}]"

    # Cross-intent exact-duplicate collector (the collision audit's fix,
    # 2026-11-24: fires at ERROR level because no legitimate reason exists
    # for the same exact sample on two different intents; the trainer coin
    # decides the winner per locale and per build, which is the documented
    # whack-a-mole pattern).
    cross_intent_samples: dict[str, str] = {}

    # 1. Required fields
    invocation = lm.get("invocationName")
    if not invocation or not invocation.strip():
        errors.append(f"{prefix} Missing or empty 'invocationName'")

    intents = lm.get("intents")
    if not intents or not isinstance(intents, list):
        errors.append(f"{prefix} Missing or empty 'intents' array")
        return errors, warnings

    types = lm.get("types", [])
    types_by_name = {t["name"]: t for t in types if isinstance(t, dict) and "name" in t}

    intent_names = set()
    slot_type_usage: dict[str, str] = {}  # slot_name -> type_name (for consistency check)

    for intent in intents:
        name = intent.get("name", "<unnamed>")
        intent_names.add(name)

        # 2. Samples existence (warning, not error)
        samples = intent.get("samples", [])
        if not samples and name not in SLOTLESS_INTENTS and not name.startswith("AMAZON."):
            warnings.append(f"{prefix} Intent '{name}' has zero sample utterances")

        # 3. Duplicate samples (warning, not error)
        if samples:
            seen = set()
            for s in samples:
                if s in seen:
                    warnings.append(f"{prefix} Intent '{name}': duplicate sample '{s[:60]}'")
                seen.add(s)
                # Cross-intent collection
                key = s.lower().strip()
                if key in cross_intent_samples and cross_intent_samples[key] != name:
                    errors.append(
                        f"{prefix} Exact duplicate sample '{s[:60]}' on both "
                        f"'{cross_intent_samples[key]}' and '{name}': no legitimate "
                        f"reason exists for the same utterance on two intents")
                else:
                    cross_intent_samples[key] = name

        # 4. Slot validation
        slots = intent.get("slots", [])
        has_search_query = False
        other_slots = []

        for slot in slots:
            slot_name = slot.get("name")
            slot_type = slot.get("type")

            if not slot_name or not slot_type:
                errors.append(f"{prefix} Intent '{name}': slot missing 'name' or 'type'")
                continue

            # Track slot_name -> type consistency
            if slot_name in slot_type_usage and slot_type_usage[slot_name] != slot_type:
                errors.append(
                    f"{prefix} Slot '{slot_name}' uses different types: "
                    f"'{slot_type_usage[slot_name]}' vs '{slot_type}' (intent '{name}')"
                )
            slot_type_usage[slot_name] = slot_type

            # Check AMAZON.SearchQuery coexistence
            if slot_type == "AMAZON.SearchQuery":
                has_search_query = True
            else:
                other_slots.append(slot_name)

            # 5. Undefined custom slot type (not AMAZON.* and not in types array)
            if not slot_type.startswith("AMAZON.") and slot_type not in types_by_name:
                errors.append(
                    f"{prefix} Intent '{name}': slot '{slot_name}' references "
                    f"undefined slot type '{slot_type}'"
                )

        # 6. AMAZON.SearchQuery coexistence violation (JF-557 refinement: SAMPLE-level
        # error, intent-level warning). SMAPI's enforced constraint is that no single
        # utterance combines SearchQuery with another slot; the intent-level
        # prohibition this check used to enforce is NOT what SMAPI rejects today -
        # live 2026-09-13: BrowseLibraryIntent carries filter (SearchQuery) +
        # browse_category in all 17 locales and every build SUCCEEDED (JF-550/JF-557
        # batches). The historical 9+ incidents were sample-level combinations.
        # The intent-level shape still warns: it is unusual and worth a look.
        if has_search_query and other_slots:
            warnings.append(
                f"{prefix} Intent '{name}': AMAZON.SearchQuery coexists with other "
                f"slots ({other_slots}) at INTENT level; legal only while no single "
                f"sample combines them (check below enforces that)"
            )
        if has_search_query:
            sq_slots = {
                s["name"]
                for s in slots
                if isinstance(s, dict) and s.get("type") == "AMAZON.SearchQuery"
            }
            for sample in intent.get("samples", []):
                placeholders = {
                    p.strip("{}") for p in SLOT_PLACEHOLDER_RE.findall(sample)
                }
                if len(placeholders) > 1 and placeholders & sq_slots:
                    errors.append(
                        f"{prefix} Intent '{name}': sample '{sample}' combines "
                        f"AMAZON.SearchQuery with another slot (SMAPI rejects the build)"
                    )
                    break

    # 7. Required custom intents check (only for intents present in ALL other locales)
    # Handled by cross-locale validation below; per-locale only checks structural issues

    # 8. Custom slot types must have at least one value (SMAPI rejects empty types)
    for t in types:
        tname = t.get("name", "<unnamed>")
        tvals = t.get("values", [])
        if isinstance(tvals, list) and len(tvals) == 0:
            errors.append(f"{prefix} Custom slot type '{tname}' has no values (SMAPI rejects empty types)")

    # 9. fallbackIntentSensitivity only valid for English and German locales
    mc = lm.get("modelConfiguration")
    if mc and "fallbackIntentSensitivity" in mc:
        if not (locale.startswith("en-") or locale == "de-DE"):
            errors.append(
                f"{prefix} fallbackIntentSensitivity is only supported "
                f"for English and German locales (de-DE)"
            )

    # 10a. Orphan dialog prompts (WARNING, JF-542): a prompt definition no
    # dialog slot references is inert on SMAPI (Alexa ignores it) and the
    # code-driven ElicitSlot flow reads ResponseStrings text, never these
    # ids - dead weight and a cross-locale shape drift.
    prompt_ids = [p.get("id") for p in (lm.get("prompts") or [])]
    if prompt_ids:
        referenced = set()
        for dialog_intent in lm.get("dialog", {}).get("intents", []):
            for slot in dialog_intent.get("slots", []):
                elicitation = (slot.get("prompts") or {}).get("elicitation")
                if elicitation:
                    referenced.add(elicitation)
        for pid in prompt_ids:
            if pid not in referenced:
                warnings.append(
                    f"{prefix} orphan dialog prompt '{pid}' (no slot references it; JF-542)"
                )

    # 10. Bare album carriers (WARNING, CLAUDE.md anti-pattern #11): a
    # PlayAlbumIntent sample whose carrier (placeholders stripped) does not name
    # the media makes PlayAlbumIntent greedily compete with PlaySongIntent on
    # free-text album slots. Only applies when the album slot is an AMAZON.*
    # free-text type (read from the model itself): a catalog-backed custom type
    # such as it-IT's AlbumName constrains matching via the catalog instead, so
    # its carriers are exempt. Locales whose language prefix has no noun table
    # entry (currently 'it') are also skipped: CLAUDE.md #11 defines no nouns
    # for the catalog-backed locale, and inventing them here would drift from
    # the documented source. Placeholders are stripped BEFORE the noun check
    # because '{album}' itself contains the noun and would defeat detection.
    nouns = ALBUM_CARRIER_NOUNS.get(locale.split("-")[0])
    intent = intent_by_name(lm, "PlayAlbumIntent")
    if intent and nouns:
        album_type = next(
            (s.get("type") for s in intent.get("slots", []) if s.get("name") == "album"),
            None,
        )
        if album_type and album_type.startswith("AMAZON."):
            lowered_nouns = [n.lower() for n in nouns]
            for sample in intent.get("samples", []):
                if "{album}" not in sample:
                    continue
                if _carrier_misses_noun(sample, lowered_nouns):
                    warnings.append(
                        f"{prefix} PlayAlbumIntent bare album carrier "
                        f"(CLAUDE.md anti-pattern #11): '{sample}'"
                    )

    # 11. CJK slot-glue (ERROR, JF-638): a slot ref whose brace sits directly
    # against a CJK character passes this validator but SMAPI rejects it at
    # model-build time (InvalidCharInSamples; three live incidents: JF-513,
    # JF-326, JF-636, each found only on the box). The trigger class also
    # covers halfwidth katakana and fullwidth forms (JF-644): they are banned
    # from samples outright, so a glue-adjacent occurrence is certainly
    # wrong. Scanned in EVERY locale, not behind a ja-JP gate: the other 16
    # locales carry no CJK characters in samples at all, so the scan is a
    # no-op there while a locale list would only rot.
    for intent in intents:
        iname = intent.get("name", "<unnamed>")
        for sample in intent.get("samples", []):
            for m in SLOT_PLACEHOLDER_RE.finditer(sample):
                before = sample[m.start() - 1] if m.start() > 0 else ""
                after = sample[m.end()] if m.end() < len(sample) else ""
                sides = []
                if before and _is_cjk(before):
                    sides.append(f"U+{ord(before):04X} directly before '{{'")
                if after and _is_cjk(after):
                    sides.append(f"U+{ord(after):04X} directly after '}}'")
                if sides:
                    errors.append(
                        f"{prefix} Intent '{iname}': sample '{sample}' glues a slot "
                        f"to CJK text ({', '.join(sides)}); separate with a regular "
                        f"ASCII space (SMAPI rejects the build; JF-638)"
                    )
            # Anywhere-level scan (JF-644): the two Halfwidth/Fullwidth ranges
            # fail wherever they appear in a sample, adjacency aside. Same
            # no-locale-gate argument as above: no committed sample in ANY
            # locale carries one, so the scan is a no-op on the real tree.
            banned = sorted({f"U+{ord(ch):04X}" for ch in sample if _is_banned_ff(ch)})
            if banned:
                errors.append(
                    f"{prefix} Intent '{iname}': sample '{sample}' carries "
                    f"fullwidth/halfwidth characters ({', '.join(banned)}); rewrite "
                    f"with standard-width text (banned from samples outright; JF-644)"
                )

    # 12. Bare loop carriers (WARNING, JF-905): every LoopAllOnIntent sample
    # must name the queue. A sample that drops the noun regresses to the
    # bare-loop class JF-902 eliminated (a bare loop sample is repeat-ONE), so
    # the regression must surface at validation instead of waiting for a
    # fixture pin or a live NLU steal. Nouns come from QUEUE_CARRIER_NOUNS, the
    # queue word of each locale's own ListQueue/ClearQueue vocabulary exactly
    # as the JF-904 carriers were built; unlike #10 there is no unlisted-locale
    # escape, because the LoopAllOn invariant is universal: a locale declaring
    # the intent with no table entry warns too, so an 18th locale cannot grow a
    # silently unenforced carrier invariant. Every sample is checked (the
    # intent is slotless today; the shared predicate strips placeholders
    # anyway, so the shape cannot defeat detection if a slot ever lands).
    # WARNING-level per the #10 precedent: a false positive must not break CI
    # while errors still can. Promotion condition: the first real missed
    # regression this check catches flips it to ERROR.
    loop_all = intent_by_name(lm, "LoopAllOnIntent")
    if loop_all:
        lang = locale.split("-")[0]
        loop_nouns = QUEUE_CARRIER_NOUNS.get(lang)
        if not loop_nouns:
            warnings.append(
                f"{prefix} LoopAllOnIntent declared but '{lang}' has "
                f"no QUEUE_CARRIER_NOUNS entry: the queue-carrier invariant is "
                f"unenforced here; add the locale's queue noun (JF-905)"
            )
        else:
            lowered_loop_nouns = [n.lower() for n in loop_nouns]
            for sample in loop_all.get("samples", []):
                if _carrier_misses_noun(sample, lowered_loop_nouns):
                    warnings.append(
                        f"{prefix} LoopAllOnIntent bare loop carrier "
                        f"(must name the queue; JF-905): '{sample}'"
                    )

    return errors, warnings


def validate_cross_locale(all_models: dict[str, dict]) -> list[str]:
    """Check consistency across locales. Returns list of error strings."""
    errors: list[str] = []

    # Build intent sets per locale (excluding Amazon built-ins)
    locale_intents: dict[str, set[str]] = {}
    for locale, lm in all_models.items():
        intents = set()
        for intent in lm.get("intents", []):
            name = intent.get("name", "")
            if not name.startswith("AMAZON."):
                intents.add(name)
        locale_intents[locale] = intents

    if not locale_intents:
        return errors

    # Count how many locales have each intent
    intent_counts: dict[str, int] = {}
    for intents in locale_intents.values():
        for name in intents:
            intent_counts[name] = intent_counts.get(name, 0) + 1

    num_locales = len(locale_intents)
    # Only flag intents present in majority of locales (>50%) but missing from one
    threshold = num_locales // 2 + 1

    for locale, intents in sorted(locale_intents.items()):
        for name in sorted(intent_counts):
            if name not in intents and intent_counts[name] >= threshold:
                errors.append(
                    f"  [{locale}] Missing intent '{name}' "
                    f"(present in {intent_counts[name]}/{num_locales} locales)"
                )

    return errors


def validate_slot_types_cross_locale(all_models: dict[str, dict]) -> list[str]:
    """Check that custom slot types are consistent across locales."""
    errors: list[str] = []

    # Collect slot type names per locale
    locale_types: dict[str, set[str]] = {}
    for locale, lm in all_models.items():
        types = set()
        for t in lm.get("types", []):
            if isinstance(t, dict) and "name" in t:
                types.add(t["name"])
        locale_types[locale] = types

    if not locale_types:
        return errors

    all_types = set()
    for s in locale_types.values():
        all_types |= s

    for locale, types in sorted(locale_types.items()):
        missing = all_types - types
        if missing:
            for m in sorted(missing):
                errors.append(f"  [{locale}] Missing slot type present in other locales: '{m}'")

    return errors


# Intents the fixture lint covers. Scoped to the concrete JF-459 case; extend
# only with intents whose fixtures are known to be sample-shaped (the lint is a
# heuristic, not an oracle; see lint_fixture_carriers).
FIXTURE_LINT_INTENTS = {"PlayAlbumIntent"}


def _lint_normalize(text: str) -> str:
    """Lowercase and collapse whitespace so sample/utterance comparison is shape-only."""
    return re.sub(r"\s+", " ", text.lower()).strip()


def _sample_fragments(sample: str) -> list[str]:
    """Literal (non-placeholder) fragments of a sample, in order, normalized."""
    return [_lint_normalize(part) for part in SLOT_PLACEHOLDER_RE.split(sample) if part.strip()]


def _fragments_in_order(text: str, fragments: list[str]) -> bool:
    """True when every fragment appears in text (already _lint_normalize'd), in order.

    Subsequence-of-fragments containment: the sample 'Lis l'album {album} de {musician}'
    requires the literal spans 'lis l'album' and 'de' to appear in the utterance in that
    order (the placeholder spans absorb whatever sits between them). A sample with no
    literal fragments (a bare '{album}') matches every utterance: lenient by design,
    this is a warning heuristic, never a gate.
    """
    pos = 0
    for fragment in fragments:
        idx = text.find(fragment, pos)
        if idx < 0:
            return False
        pos = idx + len(fragment)
    return True


def lint_fixture_carriers(all_models: dict[str, dict], fixtures_dir: Path = FIXTURES_DIR) -> list[str] | None:
    """WARNING lint: NLU fixture utterances that no current sample covers.

    Returns the warning list, or None when the lint did NOT run (PyYAML
    missing, fixtures directory absent), so the caller cannot mistake a
    skip for an all-clear.

    HEURISTIC, NOT AN ORACLE: profile-nlu legitimately routes utterances that are
    not literal samples (NLU generalization), so a warning means "no current
    sample shares this carrier shape", which is a stale-fixture smell rather
    than a broken test, and never a failure. The concrete case (JF-459): trimming bare
    album carriers deleted 'Lis {album} de {musician}' while fixture
    'Lis la musique de the beatles' still expected PlayAlbumIntent; profile-nlu
    kept routing it via other samples, so only a manual probe caught the drift.
    """
    warnings: list[str] = []
    if not fixtures_dir.is_dir():
        print("  SKIP: fixtures directory not found:", fixtures_dir)
        return None
    try:
        import yaml
    except ImportError:
        print("  SKIP: PyYAML not installed, fixture lint not run")
        return None

    for locale, lm in sorted(all_models.items()):
        fixture_path = fixtures_dir / f"{locale}.yaml"
        if not fixture_path.is_file():
            continue
        try:
            data = yaml.safe_load(fixture_path.read_text())
        except yaml.YAMLError as e:
            print(f"  SKIP: [{locale}] fixture is not parseable YAML: {e}")
            continue
        if not isinstance(data, dict):
            print(f"  SKIP: [{locale}] fixture is not a YAML mapping")
            continue
        tests = data.get("tests")
        if not isinstance(tests, list):
            print(f"  SKIP: [{locale}] fixture 'tests' is not a list")
            continue
        # Depends only on the locale's samples, not on the fixture tests: hoist
        # it out of the per-test loop.
        lint_fragments: dict[str, list[list[str]]] = {}
        for intent_name in FIXTURE_LINT_INTENTS:
            intent = intent_by_name(lm, intent_name)
            if intent and intent.get("samples"):
                lint_fragments[intent_name] = [_sample_fragments(s) for s in intent["samples"]]
        for test in tests:
            # Malformed entries must not crash the validator (warning-level check).
            if not isinstance(test, dict):
                continue
            intent_name = test.get("expected_intent")
            if not isinstance(intent_name, str) or not intent_name:
                continue
            fragment_lists = lint_fragments.get(intent_name)
            if not fragment_lists:
                continue
            utterance = test.get("utterance")
            if not isinstance(utterance, str) or not utterance:
                continue
            text = _lint_normalize(utterance)
            if not any(_fragments_in_order(text, fragments) for fragments in fragment_lists):
                warnings.append(
                    f"  [{locale}] fixture utterance '{utterance}' matches no "
                    f"{intent_name} sample carrier (possible stale fixture)"
                )

    return warnings


def lint_fixture_invocation_names(all_models: dict[str, dict], fixtures_dir: Path = FIXTURES_DIR) -> list[str] | None:
    """WARNING lint: PRESENT fixture invocation_name overrides drifting from the models.

    Since JF-912 the fixture's invocation_name header is an optional
    per-fixture override: absent or empty falls back to the committed
    model's invocationName, which the simulate one-shot composer reads
    through conftest's loader, so a headerless fixture can never drift.
    What the lint still polices is the override: a PRESENT header that
    differs from the model means someone intentionally diverged (or the
    override went stale), and the composer would prefix composed one-shots
    with the wrong name. The drift class is real: JF-558 renamed the
    locales' invocation names on 2026-09-13 and the NLU fixture headers
    lagged a month (caught 2026-10-20, the JF-877 es/nl lane). The models
    carry invocationName as a machine-readable field, so the equality is
    exact, not heuristic. Custom per-user invocation names are runtime
    config and never appear in either place, so a mismatch is always drift.

    Two more shapes, added in the JF-912 review round 2: a present-but-
    NON-STRING header (a YAML int, bool or list) warns the same bug the
    fixture loader refuses at collection; and the smoke fixtures'
    open_utterance embeds the invocation name as authored free text no
    mechanism derives, so each open phrase must still CONTAIN the model
    name (exact substring) or the embedded name went stale.
    """
    warnings: list[str] = []
    if not fixtures_dir.is_dir():
        print("  SKIP: fixtures directory not found:", fixtures_dir)
        return None
    try:
        import yaml
    except ImportError:
        print("  SKIP: PyYAML not installed, fixture lint not run")
        return None

    def _check(fixture_path: Path, locale: str, model_name: str | None) -> None:
        if not fixture_path.is_file():
            return
        try:
            data = yaml.safe_load(fixture_path.read_text())
        except yaml.YAMLError:
            return
        if not isinstance(data, dict):
            return
        header = data.get("invocation_name")
        if header is not None and not isinstance(header, str):
            # A present-but-non-string header (a YAML int, bool or list) is
            # a fixture bug the loader refuses at collection; warn the same
            # shape so the committed-tree check sees it too (review round 2,
            # finding 1).
            warnings.append(
                f"  [{locale}] {fixture_path.name}: invocation_name header is "
                f"a {type(header).__name__}, not a string (the fixture loader "
                f"refuses this shape; use a string override or drop the "
                f"header to follow the model)"
            )
            return
        # Absent or empty is the SUPPORTED default since JF-912 (the composer
        # derives the name from the model): no header, nothing to police. The
        # former deletion warning (review round 3 F7) died with the
        # three-copy invariant this override model retires.
        if not isinstance(header, str) or not header:
            return
        if isinstance(model_name, str) and header != model_name:
            warnings.append(
                f"  [{locale}] {fixture_path.name}: invocation_name '{header}' "
                f"!= model invocationName '{model_name}' (stale override; the "
                f"simulate composer would prefix composed one-shots with the "
                f"wrong name; drop the header to follow the model)"
            )

    def _check_smoke_open(fixture_path: Path, locale: str, model_name: str | None) -> None:
        """The smoke open embeds the invocation name as authored free text
        (the JF-413 open phrases): no mechanism derives it, so a model
        rename leaves a stale embedded name silently. Exact substring
        containment against the model name, warn on absence (review round
        2, finding 2; the same guard shape as the header equality)."""
        if not isinstance(model_name, str) or not model_name:
            return
        if not fixture_path.is_file():
            return
        try:
            data = yaml.safe_load(fixture_path.read_text())
        except yaml.YAMLError:
            return
        if not isinstance(data, dict):
            return
        open_utterance = data.get("open_utterance")
        if not isinstance(open_utterance, str) or not open_utterance:
            return
        if model_name not in open_utterance:
            warnings.append(
                f"  [{locale}] {fixture_path.name}: open_utterance does not "
                f"contain the model invocationName '{model_name}' (stale "
                f"embedded name in the smoke open; the JF-558 rename class "
                f"survives there)"
            )

    for locale, lm in sorted(all_models.items()):
        model_name = lm.get("invocationName")
        if isinstance(model_name, str):
            # Mirror the loader's normalization (review round 2, finding 5):
            # the composer sends the STRIPPED name, so every equality and
            # containment below must compare against the stripped value.
            model_name = model_name.strip() or None
        # The NLU fixture.
        _check(fixtures_dir / f"{locale}.yaml", locale, model_name)
        # Every e2e-family fixture for the locale (e2e_, e2e_smoke_,
        # e2e_reliability_): any of them may override for the composer.
        for fixture_path in sorted(fixtures_dir.glob(f"e2e_*{locale}.yaml")):
            _check(fixture_path, locale, model_name)
        # The smoke family's open phrase (its own embedded copy of the name).
        _check_smoke_open(fixtures_dir / f"e2e_smoke_{locale}.yaml", locale, model_name)

    return warnings


WRAPPER_BATTERY_PATH = Path(__file__).resolve().parent / "nlu_wrapper_battery.py"


def lint_wrapper_battery_invocation(
    all_models: dict[str, dict], battery_path: Path = WRAPPER_BATTERY_PATH
) -> list[str] | None:
    """WARNING lint: the wrapper battery's embedded invocation names.

    The battery's simulate rows and evergreen controls are authored
    device-truth: their literal one-shot wrappers are NOT rewritten to read
    the model, so a model rename silently leaves a stale embedded name the
    same way the JF-558 fixture headers lagged. The guard is the same shape
    as the smoke open_utterance check: every simulate row and every
    evergreen control of a locale with a committed model must CONTAIN the
    model's invocationName (exact substring), warn on absence (JF-912
    review round 2, finding 3). profile rows carry no invocation prefix by
    design and are never checked; a locale with no committed model is
    skipped (the battery's own configuration error covers that shape).
    """
    warnings: list[str] = []
    if not battery_path.is_file():
        print("  SKIP: wrapper battery not found:", battery_path)
        return None
    try:
        import importlib.util

        spec = importlib.util.spec_from_file_location(
            "jf912_wrapper_battery_lint", battery_path
        )
        battery = importlib.util.module_from_spec(spec)
        assert spec.loader is not None
        spec.loader.exec_module(battery)
    except Exception as exc:  # noqa: BLE001 - warning-class: report, never fail
        warnings.append(
            f"  wrapper battery could not be imported ({exc}); invocation "
            f"containment not checked"
        )
        return warnings

    def _containment(locale: str, phrase: str, kind: str) -> None:
        model = all_models.get(locale) or {}
        model_name = model.get("invocationName")
        if isinstance(model_name, str):
            model_name = model_name.strip()
        if not model_name:
            return
        if model_name not in phrase:
            warnings.append(
                f"  [{locale}] wrapper battery {kind} does not contain the "
                f"model invocationName '{model_name}': '{phrase[:60]}' "
                f"(stale embedded name; authored device-truth, so this lint "
                f"is the guard)"
            )

    battery_map = getattr(battery, "BATTERY", {})
    if isinstance(battery_map, dict):
        for locale, rows in sorted(battery_map.items()):
            if not isinstance(rows, list):
                continue
            for row in rows:
                if not isinstance(row, tuple) or len(row) < 2:
                    continue
                mode, phrase = row[0], row[1]
                if mode != "simulate" or not isinstance(phrase, str):
                    continue
                _containment(locale, phrase, "simulate row")
    controls = getattr(battery, "EVERGREEN_CONTROLS", {})
    if isinstance(controls, dict):
        for locale, phrase in sorted(controls.items()):
            if isinstance(phrase, str):
                _containment(locale, phrase, "evergreen control")

    return warnings


def lint_browse_category_ids(all_models: dict[str, dict]) -> list[str]:
    """WARNING lint: BrowseCategory slot-value ids drifting from the shared key space.

    The ids are model metadata only (the handler resolves by canonical value
    NAME, never by id), so drift is not an error; but any future id-keyed
    lookup assumes one key space across locales: the English canonical three
    (artists/albums/songs) on the shared concepts, everywhere. Two failure
    shapes warn: a locale missing a shared id, and a locale other than it-IT
    carrying an id beyond the shared three. it-IT's extra concepts are out
    of scope on purpose (they may evolve). The rule is per-locale, not
    per-maintenance-mode: the templated set grows as JF-316 milestones land.
    """
    warnings: list[str] = []
    for locale, lm in sorted(all_models.items()):
        type_def = next(
            (t for t in lm.get("types", []) if isinstance(t, dict) and t.get("name") == "BrowseCategory"),
            None,
        )
        if type_def is None:
            # A missing BrowseCategory type is a cross-locale error elsewhere.
            continue
        ids = {
            v["id"]
            for v in type_def.get("values", [])
            if isinstance(v, dict) and v.get("id")
        }
        missing = BROWSE_CATEGORY_SHARED_IDS - ids
        if missing:
            warnings.append(
                f"  [{locale}] BrowseCategory is missing shared id(s) "
                f"{sorted(missing)} (JF-468 key-space convention)"
            )
        if locale != BROWSE_CATEGORY_TEMPLATE_LOCALE:
            extra = ids - BROWSE_CATEGORY_SHARED_IDS
            if extra:
                warnings.append(
                    f"  [{locale}] BrowseCategory carries id(s) {sorted(extra)} "
                    f"beyond the shared {sorted(BROWSE_CATEGORY_SHARED_IDS)} set"
                )
    return warnings


# JF-549: PlayEpisodeIntent one-shot carrier prefixes per locale.
# A locale is listed here only when its model ALREADY carries a one-shot carrier
# family; locales without one (pt-BR, nl-NL, ar-SA, hi-IN, ja-JP) are out of
# scope - JF-551 probed all of them 2026-10-04: their wrapper payloads select
# PlayEpisodeIntent on the existing bare/imperative families when the series IS
# in the user's catalog, and every remaining misroute (pt-BR's PlayNext/PlayVideo
# steals, the hi series-truncation, the nl season '?') is the catalog
# ER_SUCCESS_NO_MATCH confidence penalty that hits any NON-library series value
# (the JF-684 class; evidence and per-locale dispositions in the JF-551 notes),
# EXCEPT the ja 見たい steal, which is catalog-independent and tracked as
# JF-761. The es-* entries are the JF-551 SUBJUNCTIVE family: the es one-shot
# wrapper ("pide a {inv} que ...") presents the subjunctive, not the infinitive
# (the 2026-09-13 infinitive attempt was wrong morphology and reverted).
PLAY_EPISODE_ONESHOT_PREFIXES = {
    "it-IT": "Di ",
    "de-DE": "Zu ",
    "fr-FR": "De ",
    "fr-CA": "De ",
    "en-US": "to ",
    "en-GB": "to ",
    "en-AU": "to ",
    "en-CA": "to ",
    "en-IN": "to ",
    "es-ES": "reproduzca ",
    "es-MX": "reproduzca ",
    "es-US": "reproduzca ",
}


def _series_first(sample: str) -> bool:
    """Whether the sample places {series_name} before both number slots."""
    i = sample.find("{series_name}")
    if i < 0:
        return False
    return all(
        sample.find(t) > i
        for t in ("{season_number}", "{episode_number}")
        if t in sample
    )


def lint_play_episode_one_shot_order(all_models: dict[str, dict]) -> list[str]:
    """WARNING lint: PlayEpisodeIntent one-shot samples must exist in BOTH word orders.

    JF-549 (live 2026-09-12): the one-shot wrapper presents the infinitive with the
    series up front, and a locale whose one-shot samples exist only in the
    series-LAST order fills season/episode but drops series_name. Every locale that
    carries a one-shot carrier family at all must have a series-first one too.
    """
    warnings: list[str] = []
    for locale, lm in sorted(all_models.items()):
        intent = intent_by_name(lm, "PlayEpisodeIntent")
        if intent is None:
            continue  # a missing intent is a cross-locale error elsewhere
        prefix = PLAY_EPISODE_ONESHOT_PREFIXES.get(locale)
        if not prefix:
            continue
        one_shot = [s for s in intent.get("samples", []) if s.startswith(prefix)]
        if not any(_series_first(s) for s in one_shot):
            state = (
                f"has no one-shot samples at all (expected carriers starting with '{prefix}')"
                if not one_shot
                else "one-shot samples exist only in the series-LAST order"
            )
            warnings.append(
                f"  [{locale}] PlayEpisodeIntent {state}; the one-shot wrapper "
                f"presents the series FIRST and the slot is dropped (JF-549)"
            )
    return warnings


def lint_token_collisions(all_models: dict[str, dict]) -> list[str]:
    """WARNING lint (JF-954.2): token-ownership collisions not in the committed baseline.

    Runs the nlu_static token lint over every committed locale in committed
    mode (CARRIER_VS_VALUE and VALUE_IN_TWO_TYPES; CATALOG_VS_MODEL needs a
    catalog snapshot and is CLI-only here). The already-parsed ``all_models``
    dicts are threaded straight into the lint, so the model files are read
    once per run and no second parser touches disk. Findings whose identity
    string is in ``scripts/nlu_static/token_collision_baseline.json`` are
    known design and stay silent; a NEW collision warns. Locales without
    word spaces (ja-JP) print the shared SKIP line and produce nothing. An
    unreadable baseline file skips the whole phase with its own SKIP line,
    and a locale model this lint's parser rejects is reported as a warning
    line, never a crash: the phase is WARNING level and must keep the
    validator's exit code untouched. A warning means "this collision exists
    and is not baselined"; whether it actually misroutes an utterance is a
    live-routing question the static lint cannot answer.
    """
    from nlu_static import token_collisions  # noqa: PLC0415 (script-local import)

    warnings: list[str] = []
    try:
        baseline = token_collisions.load_baseline(token_collisions.default_baseline_path())
    except (OSError, ValueError) as err:
        # Without a readable baseline the filtering would be a guess; skip
        # the phase loudly instead of crashing the WARNING-level check.
        print(f"  SKIP Phase 11: baseline file unreadable ({err})")
        return None
    for locale in sorted(all_models):
        try:
            report = token_collisions.analyze_locale(locale, raw_model=all_models[locale])
        except Exception as err:  # noqa: BLE001 - a WARNING phase never crashes the validator
            # Phase 1's load is shallow; this lint's parser is strict and can
            # reject shapes (or sample types) Phase 1 accepted. A model the
            # lint cannot process is a warning line, not a validator crash.
            warnings.append(
                f"  [{locale}] token lint could not process the model "
                f"({type(err).__name__}): {err}"
            )
            continue
        if report.skip_reason is not None:
            print(f"  {report.skip_reason}")
            continue
        non_baselined, _ = token_collisions.split_baselined(report.findings, baseline)
        for finding in non_baselined:
            warnings.append(
                f"  [{locale}] non-baselined {finding.kind}: {finding.identity()} "
                f"({finding.detail})"
            )
    return warnings


def lint_fixture_vocab(all_models: dict[str, dict], fixtures_dir: Path = FIXTURES_DIR) -> list[str] | None:
    """WARNING lint (JF-954.3): fixture slot values versus slot type vocabulary.

    For every fixture row slot, checks that the pinned value (or, for
    any-value rows, at least one vocabulary entry) exists in the effective
    slot type the expected intent declares. This mechanizes anti-pattern #8
    of the project CLAUDE.md ("Missing Slot Type Values for Test Fixtures")
    and the Breaking Bad class: a pinned value on a CATALOG type that the
    committed seed owns but the live catalog (the user's library) does not.

    Committed mode only, per the JF-954.3 contract. The JF-954.3 partition
    applies: committed-mode rows that depend on the live catalog (ABSENT or
    NO_ENTRY_IN_UTTERANCE on a CATALOG type) are EXPECTED here, because the
    fixtures deliberately pin library-only values such as "adolescencia"
    that the committed seed lacks; they are counted in ONE summary line
    instead of warning per row (the full list stays available through the
    fixtures subcommand's JSON). The actionable findings stay individual
    warnings: ABSENT on a STATIC type, NO_ENTRY_IN_UTTERANCE on a STATIC
    type, and FIXTURE_SLOT_UNKNOWN. A warning means "this fixture cannot
    work against this vocabulary as committed"; whether Amazon's trainer
    would actually route the row is a live question the static check cannot
    answer. Returns the warning list, or None when the check did NOT run
    (fixtures directory absent, after printing its own SKIP line).
    """
    from nlu_static import fixture_vocab  # noqa: PLC0415 (script-local import)

    if not fixtures_dir.is_dir():
        print("  SKIP Phase 12: fixtures directory not found:", fixtures_dir)
        return None
    warnings: list[str] = []
    catalog_dependent = 0
    checked_locales = 0
    for locale in sorted(all_models):
        try:
            results, skip, unknown = fixture_vocab.analyze_locale(
                locale, raw_model=all_models[locale], fixtures_dir=fixtures_dir
            )
        except Exception as err:  # noqa: BLE001 - a WARNING phase never crashes the validator
            # The strict effective-model parser can reject shapes Phase 1's
            # shallow load accepted; report the locale, keep the phase alive.
            warnings.append(
                f"  [{locale}] fixture-vocab check could not process the model "
                f"({type(err).__name__}): {err}"
            )
            continue
        if skip is not None:
            print(f"  {skip}")
            continue
        checked_locales += 1
        if unknown:
            # classify_slot_type's contract: the callers report names its
            # pinned table misses, so the table gets maintained.
            warnings.append(
                f"  [{locale}] UNKNOWN_BUILTIN slot type(s) in fixtures treated as "
                f"NOT_APPLICABLE: {', '.join(unknown)} (classify table needs these)"
            )
        individual, locale_catalog_count = fixture_vocab.partition_validator_findings(results)
        catalog_dependent += locale_catalog_count
        for result in individual:
            warnings.append(f"  [{locale}] {fixture_vocab.format_warning(result)}")
    if catalog_dependent:
        print(
            f"  catalog-dependent committed-mode fixture rows: {catalog_dependent} "
            "(ABSENT or NO_ENTRY_IN_UTTERANCE on a CATALOG type; expected against "
            "library-only values the committed seed lacks); not warned individually, "
            "full list: python3 scripts/nlu_static/cli.py fixtures --format json"
        )
    if checked_locales == 0:
        # The directory exists but NO locale fixture matched (renamed files,
        # a partial checkout): the phase must not print its all-clear over
        # zero checked locales (review round); that is the None skip shape.
        print(
            "  SKIP Phase 12: fixtures directory holds no per-locale fixture "
            f"files under {fixtures_dir}; parity unchecked"
        )
        return None
    return warnings


def check_elicit_dialog_registration(
    sources: dict[str, str] | None = None,
) -> tuple[list[str], list[str]]:
    """ERROR check (JF-613 redesign): declaration against declaration.

    The OLD check hand-parsed four C# call shapes (inline arrays, constant-token
    arrays, wrappers, hoisted locals) - every new C# idiom was a fresh
    false-negative escape. The NEW contract: every elicit call site passes
    Util.ElicitSlots.For(<intent>) as its allSlotNames, and the ONE ElicitSlots
    table is compared against every locale's dialog.intents declaration. What
    this checks:

    1. CANONICAL SHAPE: any elicit builder call (BuildDialogElicitResponse /
       BuildElicitSlotResponse / ElicitSlotDirective) outside BaseHandler.cs
       whose span carries no ElicitSlots.For( is an error - the call site chose
       a shape the table cannot guarantee, the exact silent-escape class this
       redesign retires. BaseHandler.cs is exempt: it DEFINES the builders and
       delegates their params internally.
    2. TABLE PARITY: each table entry's slot set must equal every locale's
       dialog.intents entry (and the languageModel slots, via the dialog-vs-lm
       loop that stays). Drift in either direction fails here.
    3. TABLE COMPLETENESS: every intent an elicit call targets must have a
       table entry (a new elicit flow that forgets the table fails).
    4. REGISTRATION (JF-550): every elicited intent must appear in every
       locale's dialog.intents (anti-pattern #9, unchanged).

    ``sources`` injects {filename: content} for the pytest harness; the default
    reads the repo tree ONCE (the JF-612 double read is gone).
    """
    import glob as _glob
    import os as _os
    import re as _re

    repo_root = Path(__file__).resolve().parent.parent
    if sources is None:
        handler_files = [
            p
            for p in _glob.glob(
                str(repo_root / "Jellyfin.Plugin.AlexaSkill" / "Alexa" / "**" / "*.cs"),
                recursive=True,
            )
            if f"{_os.sep}bin{_os.sep}" not in p and f"{_os.sep}obj{_os.sep}" not in p
        ]
        sources = {p: Path(p).read_text(encoding="utf-8") for p in handler_files}

    errors: list[str] = []
    warnings: list[str] = []

    intent_names_src = sources.get(
        str(repo_root / "Jellyfin.Plugin.AlexaSkill" / "Alexa" / "IntentNames.cs"),
        (repo_root / "Jellyfin.Plugin.AlexaSkill" / "Alexa" / "IntentNames.cs").read_text(encoding="utf-8"),
    )
    intent_constants = dict(
        _re.findall(r'public const string (\w+) = "([\w.]+)"', intent_names_src)
    )
    slots_class = _re.search(r"public static class Slots.*?\{(.*?)\}", intent_names_src, _re.S)
    if slots_class is None:
        errors.append("  [code] IntentNames.Slots class not found; the ElicitSlots table cannot be fully parsed (JF-613)")
        slot_constants: dict[str, str] = {}
    else:
        slot_constants = dict(_re.findall(r'public const string (\w+) = "(\w+)"', slots_class.group(1)))

    # --- Parse the ONE ElicitSlots table (declaration source of truth) ---
    elicit_slots_key = next((k for k in sources if k.endswith("ElicitSlots.cs")), None)
    elicit_slots_src = sources[elicit_slots_key] if elicit_slots_key else ""
    table: dict[str, set[str]] = {}
    if not elicit_slots_src:
        errors.append("  [code] Util/ElicitSlots.cs not found; the elicit slot-set table is the parity source of truth (JF-613)")
    else:
        src_nc = _re.sub(r"//[^\n]*", " ", elicit_slots_src)
        for intent_tok, body in _re.findall(r"\[IntentNames\.(\w+)\]\s*=\s*new\[\]\s*\{([^}]*)\}", src_nc):
            slots: set[str] = set()
            for lit in _re.findall(r'"(\w+)"', body):
                slots.add(lit)
            for slot_tok in _re.findall(r"IntentNames\.Slots\.(\w+)", body):
                if slot_tok in slot_constants:
                    slots.add(slot_constants[slot_tok])
            raw_values = _re.findall(r'"(\w+)"|IntentNames\.Slots\.(\w+)', body)
            if len(raw_values) != len(slots):
                errors.append(
                    f"  [code] ElicitSlots row for {intent_constants.get(intent_tok, intent_tok)} has duplicate or unresolvable slot values; "
                    f"duplicates crash ElicitSlotDirective's ToDictionary at runtime, and unresolvable tokens mean IntentNames.Slots drifted"
                )
            resolved = intent_constants.get(intent_tok, intent_tok + "?")
            table[resolved] = slots
        if not table:
            errors.append("  [code] the ElicitSlots table parsed to zero entries; the initializer shape must stay '[IntentNames.X] = new[] { ... }'")

    # --- Elicited targets + canonical-shape scan (per file, comments stripped) ---
    targets: set[str] = set()
    # Non-greedy span to the first ');' can truncate when an ARGUMENT contains
    # ');' (a lambda body, a string literal); extend the span to the statement
    # end heuristically: the first ');' followed by end-of-line (the closing
    # paren of a statement sits at a line end in this codebase's style).
    builder_re = _re.compile(
        r"(BuildDialogElicitResponse|BuildElicitSlotResponse|ElicitSlotDirective)\((.*?)\);(?=\s*(?:$|[;)}]|return))",
        _re.S | _re.M,
    )
    for fname, raw in sources.items():
        src_nc = _re.sub(r"/\*.*?\*/", " ", raw, flags=_re.S)
        src_nc = _re.sub(r"//[^\n]*", " ", src_nc)
        # Path-based, not basename: a future same-named file elsewhere must not
        # silently lose canonical-shape enforcement.
        is_builder_home = str(Path(fname)).replace("\\", "/").endswith(
            ("Alexa/Handler/BaseHandler.cs", "Alexa/Directive/ElicitSlotDirective.cs")
        )
        for builder, span in builder_re.findall(src_nc):
            for token in _re.findall(r"IntentNames\.(\w+)", span):
                resolved = intent_constants.get(token)
                if resolved:
                    targets.add(resolved)
            if is_builder_home:
                continue
            if "ElicitSlots.For(" not in span:
                errors.append(
                    f"  [code] {Path(fname).name}: a {builder} call does not pass ElicitSlots.For(...) "
                    f"as allSlotNames (JF-613 canonical shape; hand-built slot arrays can drift silently)"
                )

    # --- Table completeness: every elicited target needs an entry ---
    for intent in sorted(targets):
        if intent not in table:
            errors.append(
                f"  [code] intent {intent} is elicited but has no ElicitSlots table entry; add it to Util/ElicitSlots.cs AND the 17 templates' dialog sections in the same change"
            )

    # --- Reverse completeness (JF-613 simplify round): a table entry no call
    # site elicits is dead weight that silently drifts. WARNING, not error:
    # removing the entry cascades into the 17 templates' dialog sections, a
    # model change judged out of proportion for harmless weight.
    for intent in sorted(set(table) - targets):
        warnings.append(
            f"  [code] ElicitSlots entry for {intent} is never elicited by any call site; remove it or wire the elicit (its parity is otherwise unchecked)"
        )

    # --- Table parity vs every locale's dialog section + registration ---
    # all_models carries languageModels only; the dialog section is its sibling
    # in the envelope, so re-read the raw files for this part.
    envelope: dict[str, dict] = {}
    for model_path in sorted(MODELS_DIR.glob("model_*.json")):
        with open(model_path, encoding="utf-8") as fh:
            envelope[model_path.name[6:-5]] = json.load(fh)

    for locale, doc in sorted(envelope.items()):
        lm = doc.get("interactionModel", doc).get("languageModel", doc.get("languageModel"))
        dialog = {i.get("name"): i for i in doc.get("interactionModel", doc).get("dialog", {}).get("intents", [])}
        lm_slots = {i["name"]: {s["name"] for s in (i.get("slots") or [])} for i in lm["intents"]}
        for intent in sorted(targets):
            entry = dialog.get(intent)
            if entry is None:
                errors.append(
                    f"  [{locale}] intent {intent} is elicited by handler code but missing from dialog.intents (Amazon silently drops the directive; anti-pattern #9)"
                )
                continue
            dlg_slots = {s.get("name") for s in (entry.get("slots") or [])}
            if intent in table and dlg_slots != table[intent]:
                errors.append(
                    f"  [{locale}] dialog entry for {intent} lists slots {sorted(dlg_slots)} but the ElicitSlots table declares {sorted(table[intent])} (declaration drift; keep the table and the 17 templates in lockstep)"
                )
            if intent in lm_slots and dlg_slots != lm_slots[intent]:
                errors.append(
                    f"  [{locale}] dialog entry for {intent} lists slots {sorted(dlg_slots)} but the languageModel intent declares {sorted(lm_slots[intent])} (MismatchedSlotType at build)"
                )
    return errors, warnings

def _first_divergence(expected: str, actual: str) -> str:
    """First differing line pair between two serialized models, for warnings."""
    exp_lines = expected.splitlines()
    act_lines = actual.splitlines()
    for i in range(max(len(exp_lines), len(act_lines))):
        e = exp_lines[i] if i < len(exp_lines) else "<EOF>"
        a = act_lines[i] if i < len(act_lines) else "<EOF>"
        if e != a:
            return f"line {i + 1}: template regenerates {e.strip()!r}, committed has {a.strip()!r}"
    return "no line difference (trailing newline?)"


def _jellyfin_artist_seed(model: dict) -> str | None:
    """Canonical JSON of the JellyfinArtist type values, for seed equality."""
    for t in model.get("languageModel", {}).get("types", []):
        if isinstance(t, dict) and t.get("name") == "JellyfinArtist":
            return json.dumps(t.get("values", []), ensure_ascii=False)
    return None


def check_template_regen_equality() -> list[str] | None:
    """WARNING check (JF-316): templated locales must regenerate their models.

    For every templates/<locale>.yaml, rebuild the model in memory with
    generate_interaction_model.build_model and the generator's own
    serialize_model (the shared writer: a future serialization change must
    move both sides together, never desync them), and compare against the
    committed model JSON text. A mismatch means the committed JSON drifted
    from the template (hand edit, or a template change without a regen);
    the template is the one writer, so the JSON is build output.

    Along the same walk: the JellyfinArtist static seed (JF-415) must be
    identical across the en-* family members (it-IT's 8-value block
    legitimately differs, so the comparison is en-family-scoped). This
    sub-check retires naturally when the generator owns the seed from a
    shared table.

    Returns the warning list, or None when the check did NOT run (no
    templates found, generate_interaction_model or PyYAML not importable),
    so the caller cannot mistake a skip for an all-clear.

    Warning-level by design: warnings never affect the exit code, so a
    transitional false positive cannot break the error-gated CI job (JF-556).
    Byte-level here (not
    structural) on purpose: key-order and formatting desync are exactly
    the hand-edit shapes this check exists to catch.
    """
    templates_dir = MODELS_DIR / "templates"
    template_files = sorted(templates_dir.glob("*.yaml")) if templates_dir.is_dir() else []
    if not template_files:
        return None

    try:
        import generate_interaction_model as generator
    except ImportError as e:
        print(f"  SKIP: cannot import generate_interaction_model ({e}); regen check not run")
        return None

    warnings: list[str] = []
    en_artist_seeds: dict[str, str] = {}  # en-* locale -> canonical seed JSON
    for template_path in template_files:
        locale = template_path.stem
        model_path = MODELS_DIR / f"model_{locale}.json"
        if not model_path.is_file():
            warnings.append(
                f"  [{locale}] has template {template_path.name} but no model_{locale}.json"
            )
            continue
        config, reason = _template_config(locale)
        if config is None:
            # template_files comes from a glob, so the file exists; a None
            # config is an unreadable, unparseable, or empty template; warn
            # with the loader's detail, never crash the phase
            warnings.append(
                f"  [{locale}] template {template_path.name} is {reason}"
            )
            continue
        try:
            model = generator.build_model(config, locale=locale)
            regenerated = generator.serialize_model(model)
        except Exception as e:
            # The generator's template guards (unknown key, bad {ref}, ...)
            # raise ValueError with an authoring message, but a structurally
            # malformed template (top-level list, section-as-list, None
            # config, ...) can raise anything; a warning-level check warns
            # instead of crashing the validator.
            warnings.append(
                f"  [{locale}] template {template_path.name} is invalid: "
                f"{type(e).__name__}: {e}"
            )
            continue
        if locale.startswith("en-"):
            seed = _jellyfin_artist_seed(model)
            if seed is not None:
                en_artist_seeds[locale] = seed
        committed = model_path.read_text()
        if regenerated != committed:
            warnings.append(
                f"  [{locale}] committed model_{locale}.json differs from "
                f"templates/{template_path.name} regeneration "
                f"({_first_divergence(regenerated, committed)}); regenerate with "
                f"`python3 scripts/generate_interaction_model.py {locale}`"
            )

    if len(set(en_artist_seeds.values())) > 1:
        reference = sorted(en_artist_seeds)[0]
        for locale in sorted(en_artist_seeds):
            if en_artist_seeds[locale] != en_artist_seeds[reference]:
                warnings.append(
                    f"  [{locale}] JellyfinArtist static seed differs from the "
                    f"en-* family (JF-415: keep the block identical across "
                    "en-US/GB/AU/CA/IN; CatalogSyncTask replaces the whole "
                    "type with the live artist catalog at deploy time)"
                )
    return warnings


VOICE_COMMANDS_PATH = Path(__file__).resolve().parent.parent / "VOICE_COMMANDS.md"


def _voice_commands_sections(
    md_text: str,
) -> tuple[dict[str, list[tuple[str, list[str]]]], list[tuple[str, str]]]:
    """Parse VOICE_COMMANDS.md into ({locale: [(row title, [samples])]}, malformed rows)."""
    sections: dict[str, list[tuple[str, list[str]]]] = {}
    malformed_rows: list[tuple[str, str]] = []
    current: str | None = None
    for line in md_text.splitlines():
        m = re.match(r'### <a id="[a-z-]+"></a>.*\(([a-zA-Z]{2}-[A-Za-z]{2})\)', line)
        if m:
            current = m.group(1)
            if current in sections:
                malformed_rows.append(
                    (current, "duplicate locale heading: earlier rows re-wiped")
                )
            sections[current] = []
            continue
        if line.startswith("|") and "`" in line:
            parts = [p.strip() for p in line.strip().strip("|").split("|")]
            malformed = len(parts) != 2 or not parts[0]
            if malformed:
                # A pipe inside a cell or an odd row shape: name it instead of
                # silently dropping the row from linting.
                target = current if current else "<before any locale heading>"
                malformed_rows.append((target, line.strip()[:60]))
                continue
            if current is None:
                malformed_rows.append(("<before any locale heading>", line.strip()[:60]))
                continue
            cell = parts[1]
            if cell.count("`") % 2:
                malformed_rows.append((current, "unpaired backticks: " + line.strip()[:50]))
                continue
            sections[current].append((parts[0], re.findall(r"`([^`]*)`", cell)))
    return sections, malformed_rows


def _row_intent_candidates(title: str) -> list[str]:
    pascal = "".join(w.capitalize() for w in title.split())
    return [pascal + "Intent", "AMAZON." + pascal + "Intent"]


def lint_voice_commands_rows(
    all_models: dict[str, dict], md_path: Path = VOICE_COMMANDS_PATH
) -> list[str] | None:
    """WARNING lint: VOICE_COMMANDS.md rows drifting from the models (JF-513.1 item 7).

    The utterance table's locale sections are EMITTED by
    scripts/generate_voice_reference.py (JF-548) and byte-checked by its --check,
    so this lint's live signal is the title-mapping shape (below): it maps a row
    title back to an intent INDEPENDENTLY of the generator's forward mapping, so
    it catches a generate_voice_reference.py title regression that byte-equality
    --check is blind to. Keep _row_intent_candidates the exact inverse of the
    generator's intent_display_title. The remaining shapes can only fire on a
    hand-edited table or a generator bug that --check misses, and stay as cheap
    tripwires. (The table went stale twice in its hand-maintained era: PR #15
    orphaned the English rows, JF-459 eleven more, JF-475 a phantom row.)
    - a row lists an utterance the model no longer carries (stale mirror);
    - a custom intent with samples has no row at all (coverage gap, the JF-494
      class);
    - a row title maps to no intent in the model (renamed intent or typo);
    - a row survives an intent whose samples list has emptied (retirement);
    - a row or heading shape the parser cannot attribute (pipes inside cells,
      unpaired backticks, rows before the first heading, duplicate headings).
    Deliberately NOT warned: partial rows (the table shows a capped, diverse
    selection per its own header; the complete lists live in the by-locale
    reference) and count mismatches.
    The row-title convention is PascalCase words plus "Intent" (the reverse of
    camelCase splitting), a second convention parallel to the generator's
    GROUPS labels; a title that stops mapping warns loudly rather than
    silently.

    Returns None when the markdown file is absent.
    """
    if not md_path.exists():
        return None
    md_text = md_path.read_text()
    sections, malformed_rows = _voice_commands_sections(md_text)
    warnings: list[str] = []
    for where, note in malformed_rows:
        warnings.append(f"  [{where}] unparseable VOICE_COMMANDS row: {note}")
    for locale in sorted(set(sections) - set(all_models)):
        warnings.append(
            f"  [{locale}] VOICE_COMMANDS.md section has no model file (phantom locale)"
        )
    for locale, lm in sorted(all_models.items()):
        by_name = {
            i.get("name"): i.get("samples", [])
            for i in lm["intents"]
            if i.get("name")
        }
        rows = sections.get(locale)
        if rows is None:
            warnings.append(
                f"  [{locale}] no VOICE_COMMANDS.md section (missing mirror section)"
            )
            continue
        for title, samples in rows:
            candidates = [c for c in _row_intent_candidates(title) if c in by_name]
            if not candidates:
                warnings.append(
                    f"  [{locale}] VOICE_COMMANDS row '{title}' maps to no model "
                    f"intent (renamed intent or typo'd title)"
                )
                continue
            name = candidates[0]
            model_samples = by_name[name]
            if samples and not model_samples:
                warnings.append(
                    f"  [{locale}] '{title}' row lists utterances but intent "
                    f"{name} carries no samples anymore (retired intent?)"
                )
                continue
            stale = [s for s in samples if s not in model_samples]
            if stale:
                warnings.append(
                    f"  [{locale}] '{title}' row lists utterances absent from the "
                    f"model: {stale[0]}"
                    + (f" (+{len(stale) - 1} more)" if len(stale) > 1 else "")
                )
        row_titles = [t for t, _ in rows]
        for name, model_samples in by_name.items():
            if name.startswith("AMAZON.") or not model_samples:
                continue
            if not any(name in _row_intent_candidates(t) for t in row_titles):
                warnings.append(
                    f"  [{locale}] intent {name} has {len(model_samples)} samples "
                    f"but no VOICE_COMMANDS row"
                )
    return warnings


# One-shot wrapper coverage (JF-614, the meta-bug check): the primary one-shot
# construction is "<invocation> <wrapper-marker> <noun> <name>" (it-IT "chiedi a
# mia collezione DI riprodurre il podcast X"). An intent whose sample family
# lacks a wrapper-marker twin NO_SELECTIONs at NLU with zero server-side logs
# (live 2026-09-21: three device beeps on PlayPodcastIntent, JF-551's episode
# sibling). Marker tokens per language prefix, matched case-insensitively inside
# a sample; triage gaps as JF-551-class extensions or accepted.

# Shared template parse (JF-996 simplify round; review round widened it):
# Phase 5 (regen equality), _decade_vocabulary, and _it_markers read the same
# templates/<locale>.yaml, so one validator run pays each yaml.safe_load once.
# Lives above _it_markers because WRAPPER_MARKERS calls it at import time,
# before the decade section below executes.
_TEMPLATE_CONFIG_CACHE: dict[str, tuple[dict | None, str | None]] = {}


def _template_config(locale: str) -> tuple[dict | None, str | None]:
    """(parsed templates/<locale>.yaml, failure reason), cached per locale.

    ONE parse site shared by Phase 5, _decade_vocabulary, and _it_markers.
    Returns the parsed document and None on success, or None and a reason
    ("unreadable: <errno text>", "unparseable YAML: <parser message with
    line info>", "no template file", "empty YAML document"); the PAIR is
    cached too, so a broken template costs one parse per run, not one per
    consumer, and every consumer quotes the same detail instead of guessing
    a blanket "not parseable".
    """
    if locale not in _TEMPLATE_CONFIG_CACHE:
        config: dict | None = None
        reason: str | None = None
        template_path = MODELS_DIR / "templates" / f"{locale}.yaml"
        if not template_path.is_file():
            reason = "no template file"
        else:
            try:
                config = yaml.safe_load(template_path.read_text())
            except OSError as e:
                config, reason = None, f"unreadable: {e}"
            except yaml.YAMLError as e:
                # one line: MarkedYAMLError carries its line/column in a
                # multi-line message
                config, reason = None, "unparseable YAML: " + " ".join(str(e).split())
            if config is None and reason is None:
                reason = "empty YAML document"
        _TEMPLATE_CONFIG_CACHE[locale] = (config, reason)
    return _TEMPLATE_CONFIG_CACHE[locale]


def _it_markers() -> list[str]:
    """JF-615: the it bare-infinitive markers DERIVED from the template's own
    vocabulary.infinitive list (entry minus the 'Di ' prefix, lowercased,
    trailing space - the convention the hand list used), so the marker set can
    never drift from the vocabulary again (the JF-549 F3 residual: the hand list
    once carried a dead verb with zero referent samples and missed a vocabulary
    verb in the same commit). The Di- stems stay hand-listed (deliberate
    truncations), plus the two live-probed exceptions the vocabulary cannot
    express: 'aggiungere ' (the trainer does NOT generalize aggiungi->
    aggiungere, live FallbackIntent 2026-09-22; the twin is load-bearing) and
    'leggere ' (JF-551's PlayBook family, not in the core verb vocabulary).
    Reads the template through _template_config (the shared cached parse),
    never its own yaml.safe_load."""
    di_stems = ["di riprodu", "di suona", "di metti", "di ascolta", "di pleia", "di fammi"]
    fallback = di_stems + ["riprodurre ", "suonare ", "mettere ", "ascoltare ",
                           "aggiungere ", "leggere "]
    config, reason = _template_config("it-IT")
    if config is None:
        print(f"  WARNING: could not derive it markers from template ({reason}); "
              "falling back to the hand list")
        return fallback
    derived: list[str] = []
    try:
        for entry in (config.get("vocabulary") or {}).get("infinitive") or []:
            bare = entry.strip()
            if bare.lower().startswith("di "):
                bare = bare[3:]
            marker = bare.lower().strip() + " "
            if marker.strip() and marker not in derived:
                derived.append(marker)
    except Exception as e:  # noqa: BLE001 - degrade loudly, never block the check
        print(f"  WARNING: could not derive it markers from template ({e}); "
              "falling back to the hand list")
        return fallback
    return di_stems + derived + ["aggiungere ", "leggere "]


WRAPPER_MARKERS: dict[str, list[str]] = {
    "it": _it_markers(),
    "en": ["to play", "to listen", "to hear", "to watch", "to stream", "to queue", "to give"],
    "de": ["abspielen", "wiedergeben", "hören", "anschauen"],
    # es: "reproduzca" joined JF-551 (the subjunctive is the real es wrapper
    # morphology behind "pide a X que ..."; the infinitive marker stays for
    # any locale that ever carries an infinitive twin).
    "es": ["reproducir", "reproduzca", "escuchar", "ver ", "poner"],
    "fr": ["écouter", "lire ", "regarder", "mettre"],
    "pt": ["tocar", "ouvir", "assistir", "colocar"],
    "nl": ["afspelen", "luisteren", "kijken"],
    "ar": ["تشغيل", "الاستماع"],
    "hi": ["चलाओ", "सुनो", "दिखाओ"],
    "ja": ["を再生して", "を聴いて", "を見せて"],
}

# JF-1005 (item 10's validator half): the shuffle/loop/repeat family intents the
# wrapper-twin warning now also examines. Their one-shot twins ride the
# loop-family verbs, not the play vocabulary, so each language needs its own
# marker set, grounded in the twins the current templates actually carry
# (fr-FR's JF-923.3b 'De/D' + infinitive' rows and it-IT's bare-infinitive
# tradition). Locales whose family intents are listed here but carry no
# marker-matching sample are the genuine pre-existing gaps the check now
# surfaces; ar is deliberately ABSENT (its loop-family wrapper morphology is
# not groundable from these tables, so the family check skips it instead of
# guessing markers that could false-flag).
WRAPPER_FAMILY_INTENTS = frozenset({
    "ShuffleAllOnIntent",
    "ShuffleAllOffIntent",
    "LoopAllOffIntent",
    "LoopSongOnIntent",
    "RepeatSingleOnIntent",
})

WRAPPER_FAMILY_MARKERS: dict[str, list[str]] = {
    # it: the Di/bare-infinitive tradition ("Di attivare il loop",
    # "disattivare ripetizione", "di ripeter la canzone").
    "it": ["attivare", "disattivare", "mescolare", "ripeter"],
    # fr: the JF-923.3b De/D' + infinitive rows ("de mettre le mode aléatoire",
    # "d'arrêter la répétition", "de répéter le titre").
    "fr": ["répéter", "mélanger", "activer", "désactiver", "arrêter",
           "boucler", "enlever", "remettre"],
    # de: bare-infinitive wrapper tails ("zufallswiedergabe aktivieren").
    "de": ["aktivieren", "einschalten", "ausschalten", "wiederholen"],
    # en: to + infinitive.
    "en": ["to loop", "to repeat", "to shuffle"],
    # es: the infinitive (subjunctive wrapper morphology rides 'reproduzca'
    # for play; the loop family's carried form is "Repetir la canción").
    "es": ["repetir"],
    # ja: te-form tails ("この曲をループして").
    "ja": ["をループして", "をリピートして"],
    # nl: infinitive ("blijf dit nummer herhalen").
    "nl": ["herhalen"],
    # pt: infinitive ("repetir esta música").
    "pt": ["repetir"],
    # hi: the imperative -ओ tail family the play markers already use.
    "hi": ["दोहराओ"],
}


def check_wrapper_coverage(all_models: dict[str, dict]) -> list[str]:
    """WARNING check: every playable or additive custom intent must carry a
    one-shot wrapper twin in every locale. See WRAPPER_MARKERS above for the
    failure being caught. The Add* family joined 2026-09-22 (review finding):
    the trainer does not generalize aggiungi->aggiungere (verb-level, not
    intent-level), so add intents need explicit infinitive twins exactly like
    play intents, and the marker check must actually examine them.

    JF-1005 (item 10's validator half): the shuffle/loop/repeat family
    (ShuffleAllOn/ShuffleAllOff/LoopAllOff/LoopSongOn/RepeatSingleOn) joined
    the scope. Their wrapper twins ride the loop-family verbs, NOT the play
    vocabulary (fr 'De répéter le titre', it 'Di attivare il loop'), so the
    check consults WRAPPER_MARKERS plus WRAPPER_FAMILY_MARKERS for them; a
    language without a groundable loop-family morphology (ar) skips the
    family intents rather than guessing markers."""
    warnings: list[str] = []
    wrapper_families = ("Play", "Add")
    for locale, lm in sorted(all_models.items()):
        prefix = locale.split("-")[0]
        markers = WRAPPER_MARKERS.get(prefix)
        if not markers:
            continue  # locale without a known wrapper construction
        family_markers = WRAPPER_FAMILY_MARKERS.get(prefix)
        # Hoisted once per locale: the union the family intents match against
        # (an identity when the locale has no groundable family morphology,
        # which the guard below skips anyway).
        family_markers_all = (markers + family_markers) if family_markers else markers
        for intent in lm.get("intents", []):
            name = intent.get("name", "")
            is_family = name in WRAPPER_FAMILY_INTENTS
            if not is_family and not name.startswith(wrapper_families):
                continue  # the wrapper is a play/add-shape construction
            if is_family and not family_markers:
                continue  # no groundable loop-family morphology for this language
            markers_for_intent = family_markers_all if is_family else markers
            samples = intent.get("samples", [])
            if not samples:
                continue  # zero-sample intents are another check's job
            lowered = [s.lower() for s in samples]
            if not any(m in s for m in markers_for_intent for s in lowered):
                warnings.append(
                    f"[{locale}] Intent '{name}' has no one-shot wrapper twin "
                    f"(no sample contains any of {markers_for_intent}); the '<invocation> <wrapper>' "
                    f"construction NO_SELECTIONs at NLU (the JF-551/PlayPodcast beep class)"
                )
    return warnings


def check_play_episode_season_without_episode(all_models: dict[str, dict]) -> list[str]:
    """ERROR check (JF-841 invariant, JF-814 gate-marker F4): no PlayEpisodeIntent
    sample may carry {season_number} without {episode_number} in ANY locale. The
    JF-814 handler gate elicits the season only when the EPISODE side is present
    (episodeParsed && !seasonParsed); a season-only sample family would deliver
    the symmetric shape, which still falls silently to the NextUp core, the exact
    wrong-item class JF-814 closes. Any locale gaining a season-only family must
    extend the handler gate in the SAME change; this check makes the invariant
    self-enforcing instead of memory-dependent."""
    errors: list[str] = []
    for locale, lm in sorted(all_models.items()):
        intent = intent_by_name(lm, "PlayEpisodeIntent")
        if intent is None:
            continue  # a missing intent is a cross-locale error elsewhere
        for sample in intent.get("samples", []):
            if "{season_number}" in sample and "{episode_number}" not in sample:
                errors.append(
                    f"[{locale}] PlayEpisodeIntent sample '{sample}' carries "
                    f"{{season_number}} without {{episode_number}}: a season-only ask "
                    f"still falls silently to the NextUp core (the JF-814 wrong-item "
                    f"class); extend the handler elicit gate in the same change (JF-841)"
                )
    return errors


# DecadeSuggestions drift guard (JF-996). PlayByDecadeIntentHandler's
# BuildDidNotCatchDecadeSpeech doc states the constructive tail names decades
# "phrased in the model's own slot vocabulary so the follow-up utterance
# resolves", and nothing enforced that contract: a template edit renaming or
# removing a decade silently dead-ends the spoken suggestion on device (the
# 2026-11-30 review caught the shape by hand; the pinned class is a sentence
# citing a decade its own Decade type does not own). The locale JSON is the
# SPEECH source and the template's Decade type is the MATCHING source (the
# grounded split, same as the mood precedent), so the guard checks
# CONSISTENCY, never derivation: it never generates the sentence from the
# template.
DECADE_SLOT_TYPE = "Decade"
DECADE_SUGGESTIONS_KEY = "DecadeSuggestions"
# Third copy of this path constant in the scripts tree (validate_locales.py:31,
# validate_question_responses.py:39); a future move of Alexa/Locale updates all three.
LOCALE_DIR = Path(__file__).resolve().parent.parent / "Jellyfin.Plugin.AlexaSkill" / "Alexa" / "Locale"

# Citation-list separators: a corpus-derived table, exactly the ones the 17
# committed DecadeSuggestions sentences use (de ","+oder, en ","+or, es/it
# ","+o, fr/pt ","+ou, nl ","+of, hi ","+या, ar أو, ja 、; scanned 2026-12-01;
# ";" "，" " e " " and " " und " " y " " en " " و " are NOT used and are not
# listed). Extend the table the same day a sentence starts using a new one,
# or its citation list stays one segment and the two-citation floor in
# _decade_citation_errors fails the healthy locale.
DECADE_LIST_SEPARATORS = (
    ",", "、", " o ", " or ", " oder ", " ou ", " of ", " या ", " أو ",
)
_DECADE_LIST_SEPARATOR_RE = re.compile("|".join(re.escape(s) for s in DECADE_LIST_SEPARATORS))
# Trailing sentence punctuation (ASCII, CJK, Devanagari danda) never belongs
# to a citation segment.
_DECADE_SEGMENT_TRIM = " .。;；!！?？।"
# Articles that occur INSIDE decade phrases (en/hi 'the sixties', de 'die
# 50er', es 'los sesenta', fr 'les cinquante'). They are the only vocabulary
# words generic enough to sit in a non-decade lead-in, so they alone are
# excluded from the cross-locale citation-word set; every other word a Decade
# type owns (jaren, anni, sixties, दशक, ...) marks a decade citation worth
# resolving. Word tokens are \w+ runs; Devanagari matras are not \w in
# Python's re, so a Hindi phrase can contribute split fragments alongside its
# matra-free marker word, which is the one the citation test relies on.
_DECADE_ARTICLES = {"the", "die", "los", "les"}
_DECADE_WORD_RE = re.compile(r"\w+")

# Boundary-anchored phrase matching (review round): a vocabulary phrase must
# sit on token boundaries to count, so "50s" no longer matches inside
# "2050s" and "soixante" no longer matches inside "soixante-neuf" (hyphen
# and apostrophe are continuation characters on BOTH sides). CJK characters
# are word characters that do NOT continue a phrase: Japanese writes without
# spaces, so "90年代" inside "90年代などを..." is still the nineties citation,
# and demanding a non-word neighbor there would break the healthy ja-JP
# sentence (verified over all 17 committed sentences).
_CJK_NEIGHBOR = "぀-ヿ㐀-䶿一-鿿豈-﫿"
_DECADE_PHRASE_RE_CACHE: dict[str, "re.Pattern[str]"] = {}


def _decade_phrase_pattern(phrase: str) -> "re.Pattern[str]":
    """The boundary-anchored, case-insensitive matcher for one phrase.

    ONE compile point: patterns are cached per phrase, so a vocabulary's
    matchers are built once and reused across every segment, every locale,
    and the hint table below.
    """
    pattern = _DECADE_PHRASE_RE_CACHE.get(phrase)
    if pattern is None:
        pattern = re.compile(
            r"(?:(?<=[" + _CJK_NEIGHBOR + r"])|(?<![\w'-]))"
            + re.escape(phrase)
            + r"(?:(?=[" + _CJK_NEIGHBOR + r"])|(?![\w'-]))",
            re.IGNORECASE,
        )
        _DECADE_PHRASE_RE_CACHE[phrase] = pattern
    return pattern

# Per-language decade words 20s-90s (review round): the citation-look arm's
# digit/phrase/word signals give "forties" and "quarante" nothing to fire on,
# because no shipped Decade type owns a 20s/30s/40s entry. Entries marked
# vocabulary-derived below were verified by extraction over templates/*.yaml
# (whole phrases or tokens of them); the rest are the language's standard
# decade words, whose provenance the JF-996 review report records per
# language. A locale whose language has no entry (ja: decade citations are
# numeral+年代 compounds the digit arm already covers; kanji-numeral shapes
# are a documented residual) simply has no hint arm.
_DECADE_WORD_HINTS: dict[str, frozenset[str]] = {
    # fifties..nineties vocabulary-derived (en synonyms); twenties is a token
    # of the 2020s "twenty twenties"; thirties/forties standard English.
    "en": frozenset({"twenties", "thirties", "forties", "fifties", "sixties",
                     "seventies", "eighties", "nineties"}),
    # cinquanta..novanta vocabulary-derived (it values); venti is a token of
    # the 2020s "anni venti"; trenta/quaranta standard Italian.
    "it": frozenset({"venti", "trenta", "quaranta", "cinquanta", "sessanta",
                     "settanta", "ottanta", "novanta"}),
    # cinquante..quatre-vingt-dix vocabulary-derived (fr values); vingt is a
    # token of "deux mille vingt"; trente/quarante standard French.
    "fr": frozenset({"vingt", "trente", "quarante", "cinquante", "soixante",
                     "soixante-dix", "quatre-vingts", "quatre-vingt-dix"}),
    # cincuenta..noventa vocabulary-derived (es values); veinte is a token of
    # "dos mil veinte"; treinta/cuarenta standard Spanish.
    "es": frozenset({"veinte", "treinta", "cuarenta", "cincuenta", "sesenta",
                     "setenta", "ochenta", "noventa"}),
    # sessenta..noventa vocabulary-derived (pt synonyms); vinte is a token of
    # "dois mil e vinte"; trinta/quarenta/cinquenta standard Portuguese (the
    # shipped 50s form is the nonstandard "cinquententa").
    "pt": frozenset({"vinte", "trinta", "quarenta", "cinquenta", "sessenta",
                     "setenta", "oitenta", "noventa"}),
    # fünfziger..neunziger and zwanziger vocabulary-derived (de synonyms,
    # zwanziger shipped on the 2020s); dreißiger/vierziger standard German.
    "de": frozenset({"zwanziger", "dreißiger", "vierziger", "fünfziger",
                     "sechziger", "siebziger", "achtziger", "neunziger"}),
    # vijftig..negentig vocabulary-derived (inside the "-er jaren" synonyms),
    # twintig inside the shipped "twintigers"; dertig/veertig standard Dutch.
    "nl": frozenset({"twintig", "dertig", "veertig", "vijftig", "zestig",
                     "zeventig", "tachtig", "negentig"}),
    # पचास..नब्बे vocabulary-derived (inside the "दशक" phrases); बीस a token
    # of "दो हज़ार बीस"; तीस/चालीस standard Hindi numerals.
    "hi": frozenset({"बीस", "तीस", "चालीस", "पचास", "साठ", "सत्तर", "अस्सी", "नब्बे"}),
    # الخمسينيات..التسعينيات and العشرينيات vocabulary-derived (ar values;
    # العشرينيات is shipped as the 2010s value, العشرينات as the 2020s);
    # الثلاثينيات/الأربعينيات standard Arabic decade pattern.
    "ar": frozenset({"العشرينيات", "الثلاثينيات", "الأربعينيات", "الخمسينيات",
                     "الستينيات", "السبعينيات", "الثمانينيات", "التسعينيات"}),
}


def _decade_vocabulary(locale: str) -> tuple[list[str], str | None, list[str]]:
    """(normalized phrases, failure reason, malformed-entry errors) of the
    locale's Decade slot type.

    Reads the TEMPLATE, the source of truth the committed model JSON
    regenerates from (Phase 5 keeps the two equal), so a vocabulary the
    generator has not yet serialized is still guarded. Entries go through
    the generator's own build_type_value (the ONE grammar owner for template
    type values); an entry that grammar rejects is skipped, never crashed
    on, preserving the phase's skip semantics. Phrases are values plus
    synonyms (a follow-up resolves through either), each normalized here:
    the ONE normalization point, so every consumer compares shape-only. The
    reason is None on success, else names the failure (missing template /
    unreadable or unparseable YAML, quoting the shared loader's detail /
    no Decade type); every one of those shapes is drift this guard reports,
    not skips. A non-list synonyms (build_type_value passes a scalar through
    verbatim) lands in malformed instead of being iterated character by
    character: the neutered shape once turned one broken entry into a wall
    of single-letter phrases that anchor-matched almost anything.
    """
    template_path = MODELS_DIR / "templates" / f"{locale}.yaml"
    if not template_path.is_file():
        return [], (
            f"no template {template_path.name}: the {DECADE_SLOT_TYPE} "
            "vocabulary cannot be read"
        ), []
    config, loader_reason = _template_config(locale)
    if config is None:
        return [], (
            f"templates/{locale}.yaml is {loader_reason}: the "
            f"{DECADE_SLOT_TYPE} vocabulary cannot be read"
        ), []
    type_def = config.get("types", {}) if isinstance(config, dict) else {}
    type_def = type_def.get(DECADE_SLOT_TYPE) if isinstance(type_def, dict) else None
    if not isinstance(type_def, dict):
        return [], (
            f"templates/{locale}.yaml declares no '{DECADE_SLOT_TYPE}' slot "
            "type, so no suggested decade can resolve"
        ), []
    phrases: list[str] = []
    malformed: list[str] = []
    for entry in type_def.get("values", []) or []:
        try:
            built = build_type_value(entry)
        except (TypeError, ValueError):
            continue  # the generator's grammar rejects it; skip, never crash the phase
        name_obj = built.get("name")
        if not isinstance(name_obj, dict):
            continue
        value = name_obj.get("value")
        if isinstance(value, str) and value.strip():
            phrases.append(_lint_normalize(value))
        synonyms = name_obj.get("synonyms")
        if synonyms is None:
            continue
        if not isinstance(synonyms, list):
            malformed.append(
                f"the '{DECADE_SLOT_TYPE}' entry '{value}' carries a malformed "
                f"synonyms ({type(synonyms).__name__}: {synonyms!r:.60}), not a "
                "list; those synonyms are dropped from the guard instead of "
                "being iterated as characters"
            )
            continue
        for synonym in synonyms:
            if isinstance(synonym, str) and synonym.strip():
                phrases.append(_lint_normalize(synonym))
    return phrases, None, malformed


def _decade_cross_locale_sets(
    vocabularies: dict[str, list[str]],
) -> tuple[list[str], set[str]]:
    """Phrases and citation words owned by ANY locale's Decade type.

    A citation that drifted out of its own locale's vocabulary usually still
    names a decade in some locale's phrasing, and the digit-free shapes (nl
    'jaren zestig') are only catchable at word level, so the citation-look
    test draws on the union, not the local vocabulary. Pure-digit tokens are
    dropped (the contains-a-digit test already covers them exactly).
    Vocabularies arrive pre-normalized (_decade_vocabulary is the ONE
    normalization point); both outputs feed boolean membership scans only,
    so no order is imposed on the phrase list.
    """
    cross_phrases = list(
        {p for phrases in vocabularies.values() for p in phrases if p}
    )
    cross_words = {
        token
        for phrases in vocabularies.values()
        for p in phrases
        for token in _DECADE_WORD_RE.findall(p)
        if len(token) >= 3 and token not in _DECADE_ARTICLES and not token.isdigit()
    }
    return cross_phrases, cross_words


def _decade_citation_errors(
    locale: str,
    sentence: str,
    phrases: list[str],
    cross_phrases: list[str],
    cross_words: set[str],
) -> list[str]:
    """The pure JF-996 decision function over one locale's speech sentence.

    Segments the sentence's citation list, then enforces both halves of the
    handler contract: (a) at least two segments must each contain a local
    vocabulary phrase on token boundaries (boundary-anchored, case
    insensitive, so "50s" inside "2050s" and "soixante" inside
    "soixante-neuf" do not count), else the sentence stopped suggesting;
    (b) no segment that LOOKS like a decade citation may resolve to nothing,
    else the spoken follow-up dead-ends on device. Citation-look draws on
    four signals: a digit, a phrase from any locale's Decade type, a decade
    word from any locale's type, or a decade word from the locale language's
    _DECADE_WORD_HINTS entry (the "forties"/"quarante" class no shipped
    vocabulary owns); a decade word outside those four sets is the check's
    documented residual bound. Kept free of I/O: phrases arrive
    pre-normalized, and the broken-case battery in
    tests/scripts/test_decade_guard.py drives this exact code the phase runs.
    """
    errors: list[str] = []
    segments = [
        stripped
        for stripped in (
            _lint_normalize(seg).strip(_DECADE_SEGMENT_TRIM)
            for seg in _DECADE_LIST_SEPARATOR_RE.split(sentence)
        )
        if stripped
    ]
    local_patterns = [_decade_phrase_pattern(p) for p in phrases if p]
    hint_patterns = [
        _decade_phrase_pattern(w)
        for w in _DECADE_WORD_HINTS.get(locale.split("-")[0], frozenset())
    ]
    resolvable = 0
    for segment in segments:
        if any(pat.search(segment) for pat in local_patterns):
            resolvable += 1
            continue
        looks_like_citation = (
            any(ch.isdigit() for ch in segment)
            or any(p in segment for p in cross_phrases)
            or any(re.search(rf"\b{re.escape(w)}\b", segment) for w in cross_words)
            or any(pat.search(segment) for pat in hint_patterns)
        )
        if looks_like_citation:
            hint = ", ".join(phrases[:6]) + ("..." if len(phrases) > 6 else "")
            errors.append(
                f"  [{locale}] {DECADE_SUGGESTIONS_KEY} cites '{segment}' but no "
                f"value or synonym of the {DECADE_SLOT_TYPE} slot type in "
                f"templates/{locale}.yaml contains it (vocabulary: {hint}); the "
                f"spoken follow-up cannot resolve (JF-996)"
            )
    if resolvable < 2:
        preview = "; ".join(repr(s) for s in segments[:4]) + ("..." if len(segments) > 4 else "")
        errors.append(
            f"  [{locale}] {DECADE_SUGGESTIONS_KEY} holds only {resolvable} citation "
            f"segment(s) that resolve in the {DECADE_SLOT_TYPE} slot type "
            f"(segments: {preview}); the sentence stopped suggesting resolvable "
            f"decades (JF-996)"
        )
    return errors


def check_decade_suggestions_drift(all_models: dict[str, dict]) -> list[str]:
    """ERROR check (JF-996): the DecadeSuggestions speech must cite decades its
    own Decade slot type can resolve.

    ``all_models`` supplies the locale set only; the speech comes from
    Alexa/Locale/<locale>.json and the matching vocabulary from
    templates/<locale>.yaml (see the constants block above for the grounded
    split). Missing inputs are errors, not skips: a locale losing its
    suggestion sentence, its Decade type, or its template is exactly the
    drift class this guard was filed for, and a skip would print an
    all-clear over unchecked parity.

    Accepted tension: the citation-look arm is heuristic (separator
    segmentation plus the cross-locale union), yet the check is ERROR-level,
    deviating from Phase 5's warning-by-design doctrine, because the warning
    channel is saturated (315 standing warnings, invisible in review) and
    the missed class is a silent on-device dead-end with no server-side
    signal. The contract covers digit-bearing citations, cross-locale
    phrases, cross-words, and the languages in _DECADE_WORD_HINTS; a decade
    word outside those four sets (e.g. a kanji-numeral ja citation) is the
    documented residual bound. The escape levers on a false positive are
    rewording the locale sentence or extending DECADE_LIST_SEPARATORS.
    """
    errors: list[str] = []
    vocabularies: dict[str, list[str]] = {}
    for locale in sorted(all_models):
        phrases, reason, malformed = _decade_vocabulary(locale)
        if reason is not None:
            errors.append(f"  [{locale}] {reason} (JF-996)")
            continue
        errors.extend(f"  [{locale}] {m} (JF-996)" for m in malformed)
        if not phrases:
            errors.append(
                f"  [{locale}] the '{DECADE_SLOT_TYPE}' slot type in "
                f"templates/{locale}.yaml carries no values or synonyms (JF-996)"
            )
            continue
        vocabularies[locale] = phrases

    cross_phrases, cross_words = _decade_cross_locale_sets(vocabularies)
    for locale in sorted(vocabularies):
        locale_path = LOCALE_DIR / f"{locale}.json"
        if not locale_path.is_file():
            errors.append(
                f"  [{locale}] no response-string file Alexa/Locale/{locale}.json (JF-996)"
            )
            continue
        try:
            strings = json.loads(locale_path.read_text())
        except (OSError, json.JSONDecodeError) as e:
            errors.append(
                f"  [{locale}] Alexa/Locale/{locale}.json is unreadable: {e} (JF-996)"
            )
            continue
        sentence = strings.get(DECADE_SUGGESTIONS_KEY) if isinstance(strings, dict) else None
        if not isinstance(sentence, str) or not sentence.strip():
            errors.append(
                f"  [{locale}] no '{DECADE_SUGGESTIONS_KEY}' string in "
                f"Alexa/Locale/{locale}.json: the decade did-not-catch speech lost "
                f"its constructive tail (JF-996)"
            )
            continue
        errors.extend(
            _decade_citation_errors(
                locale,
                sentence,
                vocabularies[locale],
                cross_phrases,
                cross_words,
            )
        )
    return errors


def print_phase_warnings(warnings: list[str], all_clear: str) -> None:
    """Print one phase's findings: WARN lines, or the all-clear line when
    empty. Purely a reporter: it never touches the sink (the caller owns
    extending all_warnings, and owns that extension's ordering for the
    summary block). A skipped check never reaches here (the skip contract
    lives on run_warning_phase, which this is the report half of).
    """
    if warnings:
        for w in warnings:
            print(f"  WARN: {w}")
    else:
        print(f"  {all_clear}")


def run_warning_phase(
    title: str,
    check: Callable[[], list[str] | None],
    all_clear: str,
    sink: list[str],
) -> None:
    """Run one warning phase: print the title, run the check, extend the
    sink, then report WARN lines or the all-clear.

    A None return is a SKIPPED check: the check printed its own SKIP line
    saying why, or is documented as a silent skip (every lint here that
    returns list | None states which in its docstring), so the phase
    prints nothing more and never an all-clear over unchecked parity. A
    check MAY print additional findings of its own alongside the SKIP
    (JF-852; the retired es-trio lint's coverage warnings did this);
    those are the check's output, still not extended into the sink.
    """
    print(f"\n{title}:")
    warnings = check()
    if warnings is None:
        return  # skipped: nothing more to print (skip kinds in the docstring)
    sink.extend(warnings)
    print_phase_warnings(warnings, all_clear)


def main() -> int:
    verbose = "--verbose" in sys.argv[1:]
    model_files = sorted(MODELS_DIR.glob("model_*.json"))
    if not model_files:
        print("FAIL: No model_*.json files found in", MODELS_DIR)
        return 1

    print(f"Validating {len(model_files)} interaction models...")
    all_errors: list[str] = []
    all_warnings: list[str] = []
    all_models: dict[str, dict] = {}

    # Phase 1: Per-locale validation
    for path in model_files:
        locale = path.stem.replace("model_", "")
        lm = load_model(path)
        if lm is None:
            all_errors.append(f"  [{locale}] Could not parse model file")
            continue

        errors, warnings = validate_single_model(locale, lm)
        all_errors.extend(errors)
        all_warnings.extend(warnings)
        all_models[locale] = lm
        if verbose:
            for w in warnings:
                print(f"  WARN: {w}")

        parts = []
        if errors:
            parts.append(f"{len(errors)} error(s)")
        if warnings:
            parts.append(f"{len(warnings)} warning(s)")
        status = ", ".join(parts) if parts else "OK"
        print(f"  [{locale}] {status}")

    # Phase 2: Cross-locale validation (only if all models parsed)
    if len(all_models) == len(model_files):
        run_warning_phase(
            "Cross-locale consistency",
            lambda: validate_cross_locale(all_models)
            + validate_slot_types_cross_locale(all_models),
            "All locales have consistent intents and slot types",
            all_warnings,
        )

    # Phase 3: NLU fixture carrier lint (heuristic warning check)
    if all_models:
        run_warning_phase(
            "NLU fixture carrier lint",
            lambda: lint_fixture_carriers(all_models),
            "All linted fixture utterances match a current sample carrier",
            all_warnings,
        )

    # Phase 3b: fixture invocation_name override parity (JF-877 drift check;
    # JF-912 narrowed it to the override case: absent headers are the
    # supported model-derived default, present headers must still match;
    # review round 2 added the non-string refusal shape and the smoke
    # open_utterance containment)
    if all_models:
        run_warning_phase(
            "Fixture invocation_name parity",
            lambda: lint_fixture_invocation_names(all_models),
            "Every PRESENT fixture invocation_name override matches its model's invocationName; every smoke open_utterance contains it",
            all_warnings,
        )

    # Phase 3c: wrapper battery invocation containment (JF-912 review round 2,
    # finding 3; the battery rows are authored device-truth, so the lint is
    # the guard, the rows are never rewritten)
    if all_models:
        run_warning_phase(
            "Wrapper battery invocation containment",
            lambda: lint_wrapper_battery_invocation(all_models),
            "Every wrapper battery simulate row and evergreen control contains its model's invocationName",
            all_warnings,
        )

    # Phase 4: BrowseCategory id-parity lint (JF-468 warning check)
    if all_models:
        run_warning_phase(
            "BrowseCategory id lint",
            lambda: lint_browse_category_ids(all_models),
            "All locales carry the shared English ids on the BrowseCategory concepts",
            all_warnings,
        )

    # Phase 5: template regen-equality check (JF-316 warning check)
    run_warning_phase(
        "Template regen equality",
        check_template_regen_equality,
        "Every templated locale regenerates its committed model byte-identically",
        all_warnings,
    )

    # Phase 6: VOICE_COMMANDS.md row-vs-model lint (JF-513.1 item 7 warning
    # check); the absent-md None is a SILENT skip (no SKIP line), unlike the
    # fixture lint
    if all_models:
        run_warning_phase(
            "VOICE_COMMANDS row lint",
            lambda: lint_voice_commands_rows(all_models),
            "Every row maps to a model intent and lists only live utterances",
            all_warnings,
        )

    # Phase 7: PlayEpisodeIntent one-shot word-order lint (JF-549 warning check)
    if all_models:
        run_warning_phase(
            "PlayEpisode one-shot order lint",
            lambda: lint_play_episode_one_shot_order(all_models),
            "Every one-shot carrier family carries both word orders (series-first and series-last)",
            all_warnings,
        )

    # Phase 9: one-shot wrapper coverage (JF-614 warning check)
    # Deliberately NOT on run_warning_phase: it is a silent title-less
    # extension (no phase header, no all-clear line; findings surface only in
    # the summary block) - the same divergence Phase 6 documents, kept inline
    # because adopting the helper would add console output the phase never had.
    if all_models:
        wrapper_warnings = check_wrapper_coverage(all_models)
        all_warnings.extend(wrapper_warnings)

    # Phase 10: PlayEpisode season-without-episode (JF-841 invariant, error check)
    if all_models:
        print("\nPlayEpisode season-only sample check:")
        season_only_errors = check_play_episode_season_without_episode(all_models)
        all_errors.extend(season_only_errors)
        if season_only_errors:
            for e in season_only_errors:
                print(f"  ERROR: {e}")
        else:
            print("  No sample carries {season_number} without {episode_number} in any locale")

    # Phase 8: elicit-target dialog registration (JF-550 error check)
    if all_models:
        print("\nElicit dialog registration:")
        reg_errors, reg_warnings = check_elicit_dialog_registration()
        all_errors.extend(reg_errors)
        # JF-612: surface the check's warnings (the pre-existing Shape B wrapper
        # drift note plus the hoisted-array unresolved notes) - they used to be
        # discarded with `_`, so the never-silence policy had no output path.
        all_warnings.extend(reg_warnings)
        # Review round: the all-clear must never print over unverified parity.
        # Errors keep priority: a co-occurring warning prints only in the
        # summary block, never at the phase level.
        if reg_errors:
            for e in reg_errors:
                print(f"  ERROR: {e}")
        else:
            print_phase_warnings(
                reg_warnings,
                "Every handler-elicited intent is dialog-registered with slot parity in all locales",
            )

    # Phase 11: token-ownership collisions (JF-954 warning check)
    if all_models:
        run_warning_phase(
            "Phase 11: token-ownership collisions (JF-954 warning check)",
            lambda: lint_token_collisions(all_models),
            "No non-baselined token-ownership collisions",
            all_warnings,
        )

    # Phase 12: fixture slot values versus slot type vocabulary (JF-954 warning check)
    if all_models:
        run_warning_phase(
            "Phase 12: fixture slot values versus slot type vocabulary (JF-954 warning check)",
            lambda: lint_fixture_vocab(all_models),
            "Every fixture slot value exists in its effective slot type vocabulary",
            all_warnings,
        )

    # Phase 13: DecadeSuggestions drift guard (JF-996 error check); the
    # validate-models CI job is blocking on errors, which is this guard's
    # whole point
    if all_models:
        print("\nDecadeSuggestions drift guard:")
        decade_errors = check_decade_suggestions_drift(all_models)
        all_errors.extend(decade_errors)
        if decade_errors:
            for e in decade_errors:
                print(f"  ERROR: {e}")
        else:
            print(
                "  Every locale's DecadeSuggestions citations resolve in its "
                f"{DECADE_SLOT_TYPE} slot type"
            )

    # Summary
    print(f"\n{'='*60}")
    if all_warnings:
        print(f"WARN: {len(all_warnings)} warning(s) (non-blocking):")
        shown = all_warnings if verbose else all_warnings[:20]
        for w in shown:
            print(w)
        if not verbose and len(all_warnings) > 20:
            print(f"  ... and {len(all_warnings) - 20} more warnings")

    if all_errors:
        print(f"FAIL: {len(all_errors)} error(s) found:")
        for e in all_errors:
            print(e)
        return 1

    print("PASS: All interaction models are structurally valid")
    if all_warnings:
        hint = "" if verbose else "; run with --verbose to see all"
        print(f"  ({len(all_warnings)} warnings{hint})")
    return 0


if __name__ == "__main__":
    sys.exit(main())
