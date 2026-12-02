"""JF-995 v1.1 (JF-1003): the pytest harness for the RVH mining loop.

Every case drives scripts/rvh_mine.py's pure core over synthetic fixture
rows written to pytest's tmp_path, covering the input shapes (the hassio
RVH pull JSONL/JSON-list, the NATIVE RVH v2 nested dump, and the
manual-paste one-utterance-per-line text/CSV), the intent-based routing
classifier (matched-nothing vs other-skill vs steal, plus --skill-scope),
the wake-word noise filter, the wake-head stripping, the dedup
clustering, the report rendering, and the unknown-shape skip.
No repo file is ever read or mutated; the real-tree end-to-end probe is
the maintainer's manual run documented in the script header.
"""
import datetime
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))

import rvh_mine  # noqa: E402


def _rvh_row(transcription, intent=None, skill="Jellyfin", timestamp="2026-12-01T10:00:00", locale="it-IT", device="Echo Show"):
    return {
        "timestamp": timestamp,
        "transcription": transcription,
        "device": device,
        "skillName": skill,
        "intentName": intent,
        "locale": locale,
    }


def _native_rvh_row(transcript, intent="Unknown", creation_ts=1793689897591, skill_name=""):
    """One row in the native RVH v2 dump shape (the hassio pull, JF-1003
    fix 3): transcript nested at conversionDetails.ASR_REPLACEMENT_TEXT,
    routing fields at the top level, skillName always empty."""
    return {
        "conversionDetails": {
            "ASR_REPLACEMENT_TEXT": [
                {
                    "recordItemType": "ASR_REPLACEMENT_TEXT",
                    "timestamp": 1793689897582,
                    "transcriptText": transcript,
                }
            ],
            "PROFILE": [{"recordItemType": "PROFILE", "transcriptText": None}],
        },
        "recordKey": "A33H6P984TROI9#1793689897591#A3VRME03NAXFUB#G0014D0594661KW2",
        "deviceType": "A3VRME03NAXFUB",
        "creationTimestamp": creation_ts,
        "utteranceType": "ROUTINES_OR_TAP_TO_ALEXA",
        "domain": "Echo.SDK",
        "intent": intent,
        "skillName": skill_name,
    }


def _profile_only_row():
    """A native RVH row whose only conversionDetails entry is PROFILE: no
    transcript anywhere, silently skipped as no-transcript."""
    return {
        "conversionDetails": {"PROFILE": [{"recordItemType": "PROFILE", "transcriptText": None}]},
        "recordKey": "A33H6P984TROI9#x",
        "deviceType": "A3VRME03NAXFUB",
        "creationTimestamp": 1793689897591,
        "intent": "Unknown",
        "skillName": "",
    }


def _write_jsonl(tmp_path, name, rows):
    path = tmp_path / name
    path.write_text("\n".join(json.dumps(r) for r in rows) + "\n", encoding="utf-8")
    return str(path)


def _make_row(text, timestamp=None, intent=None, skill=None, locale=None):
    return rvh_mine.Row(
        text=text, timestamp=timestamp, intent=intent, skill=skill, device=None, locale=locale, source="synthetic"
    )


# --- shape detection and field mapping ---


def test_jsonl_shape_maps_rvh_fields(tmp_path):
    path = _write_jsonl(
        tmp_path,
        "rvh.jsonl",
        [
            _rvh_row("metti la musica jazz", intent="AMAZON.FallbackIntent", skill=""),
            _rvh_row("suona i pink floyd", intent="AMAZON.PauseIntent"),
        ],
    )
    rows, shape, warning = rvh_mine.parse_file(path)
    assert warning is None
    assert shape == "jsonl"
    assert len(rows) == 2
    assert rows[0].text == "metti la musica jazz"
    assert rows[0].intent == "AMAZON.FallbackIntent"
    assert rows[0].skill == ""
    assert rows[0].locale == "it-IT"
    assert rows[1].skill == "Jellyfin"


def test_json_list_shape(tmp_path):
    path = tmp_path / "dump.json"
    path.write_text(json.dumps([_rvh_row("chiedi a mia collezione di suonare i beatles", skill="")]), encoding="utf-8")
    rows, shape, warning = rvh_mine.parse_file(str(path))
    assert warning is None
    assert shape == "json-list"
    assert len(rows) == 1
    assert rows[0].text.startswith("chiedi a mia collezione")


def test_text_shape_one_utterance_per_line(tmp_path):
    path = tmp_path / "pasted.txt"
    path.write_text("suona i pink floyd\nmetti un film divertente\n", encoding="utf-8")
    rows, shape, warning = rvh_mine.parse_file(str(path))
    assert warning is None
    assert shape == "text-csv"
    assert [r.text for r in rows] == ["suona i pink floyd", "metti un film divertente"]
    assert rows[0].intent is None and rows[0].skill is None

def test_headered_csv_maps_the_text_column(tmp_path):
    # The headered-CSV shape: a header naming the text column (plus decoy
    # columns) and one data row; the transcription must come from the mapped
    # column only. Regression pin: the csv module import went missing and this
    # branch was never executed by the suite until the JF-999-era review
    # diagnostics caught it.
    dump = tmp_path / "dump.csv"
    dump.write_text(
        "timestamp,utterance,device\n"
        '2026-12-01,suona la musica pippoxyz,flex\n',
        encoding="utf-8",
    )
    rows, shape, warning = rvh_mine.parse_file(str(dump))
    assert warning is None
    assert shape == "text-csv"
    assert [r.text for r in rows] == ["suona la musica pippoxyz"]


def test_text_shape_skips_header_line(tmp_path):
    path = tmp_path / "pasted.csv"
    path.write_text("timestamp,transcription\n2026-12-01,suona i beatles\n", encoding="utf-8")
    rows, shape, _ = rvh_mine.parse_file(str(path))
    assert shape == "text-csv"
    assert [r.text for r in rows] == ["suona i beatles"]


def test_unknown_shape_skips_with_warning(tmp_path):
    path = tmp_path / "weird.json"
    path.write_text(json.dumps({"rows": [{"no_text_field": 1}]}), encoding="utf-8")
    rows, shape, warning = rvh_mine.parse_file(str(path))
    assert shape == "unknown"
    assert rows == []
    assert warning is not None and "no known text field" in warning


def test_jsonl_without_text_field_is_not_degraded_to_text(tmp_path):
    # A JSONL dump whose objects carry no known text alias must be
    # reported unknown, never have its JSON rows read as utterances.
    path = tmp_path / "weird.jsonl"
    path.write_text(json.dumps({"no_text_field": 1}) + "\n" + json.dumps({"other": 2}) + "\n", encoding="utf-8")
    rows, shape, warning = rvh_mine.parse_file(str(path))
    assert shape == "unknown" and rows == [] and warning is not None


def test_empty_file_is_unknown(tmp_path):
    path = tmp_path / "empty.txt"
    path.write_text("   \n", encoding="utf-8")
    rows, shape, warning = rvh_mine.parse_file(str(path))
    assert shape == "unknown" and rows == [] and warning is not None


# --- filtering ---


def test_fallback_intent_row_is_interesting():
    row = _make_row("metti la musica jazz", intent="AMAZON.FallbackIntent")
    assert rvh_mine.row_is_interesting(row, include_all=False)
    assert rvh_mine.cluster_class(row) == "fallback"


def test_empty_skill_never_reached_a_skill():
    row = _make_row("suona i beatles", intent=None, skill="")
    assert rvh_mine.row_is_interesting(row, include_all=False)
    assert rvh_mine.cluster_class(row) == "fallback"


def test_successful_intent_row_is_filtered_out():
    row = _make_row("suona i beatles", intent="PlaySongIntent", skill="Jellyfin")
    assert not rvh_mine.row_is_interesting(row, include_all=False)
    assert rvh_mine.row_is_interesting(row, include_all=True)


def test_steal_class_requires_content_shape():
    transport_only = _make_row("la musica", intent="AMAZON.PauseIntent", skill="Jellyfin")
    content_shaped = _make_row("ferma la musica dei pink floyd", intent="AMAZON.PauseIntent", skill="Jellyfin")
    assert not rvh_mine.row_is_interesting(transport_only, include_all=False)
    assert rvh_mine.row_is_interesting(content_shaped, include_all=False)
    assert rvh_mine.cluster_class(content_shaped) == "steal"


def test_stop_intent_is_in_the_steal_set():
    row = _make_row("ferma tutto questo album qui", intent="AMAZON.StopIntent", skill="Jellyfin")
    assert rvh_mine.row_is_interesting(row, include_all=False)


# --- normalization and head stripping ---


def test_normalize_strips_punctuation_and_case():
    assert rvh_mine.normalize_text("Suona, i Pink Floyd!") == "suona i pink floyd"


def test_head_stripping_removes_invocation_heads():
    patterns = rvh_mine.DEFAULT_HEAD_PATTERNS
    tokens, stripped = rvh_mine.strip_head("chiedi a mia collezione di suonare i beatles".split(), patterns)
    assert stripped
    assert tokens == ["di", "suonare", "i", "beatles"]
    tokens, stripped = rvh_mine.strip_head("ask jellyfin to play the beatles".split(), [r"\bask\b"])
    assert stripped
    assert tokens == ["jellyfin", "to", "play", "the", "beatles"]


def test_head_stripping_leaves_plain_phrases_alone():
    tokens, stripped = rvh_mine.strip_head("suona i pink floyd".split(), rvh_mine.DEFAULT_HEAD_PATTERNS)
    assert not stripped
    assert tokens == ["suona", "i", "pink", "floyd"]


def test_custom_head_pattern(tmp_path):
    row = _make_row("per favore suona i beatles", intent="AMAZON.FallbackIntent")
    clusters = rvh_mine.build_clusters([row, row], [r"per\s+favore"])
    assert clusters[0].head_stripped


# --- clustering ---


def test_exact_duplicates_cluster():
    rows = [_make_row("Suona i Pink Floyd!"), _make_row("suona i pink floyd"), _make_row("altro contenuto")]
    clusters = rvh_mine.build_clusters(rows, rvh_mine.DEFAULT_HEAD_PATTERNS)
    assert len(clusters) == 2
    assert clusters[0].count == 2
    assert clusters[0].representative == "suona i pink floyd"


def test_near_duplicates_merge_on_first_two_tokens_and_length_bucket():
    rows = [
        _make_row("metti la musica jazz"),
        _make_row("metti la musica blues"),
        _make_row("completamente diverso contenuto qui"),
    ]
    clusters = rvh_mine.build_clusters(rows, rvh_mine.DEFAULT_HEAD_PATTERNS)
    assert len(clusters) == 2
    merged = next(c for c in clusters if c.count == 2)
    # A merged cluster is presented by its shared head shape.
    assert merged.representative == "metti la ..."
    assert len(merged.variants) == 2


def test_clusters_sorted_by_count_desc():
    rows = [
        _make_row("frequente frase qui"),
        _make_row("frequente frase qui"),
        _make_row("frequente frase qui"),
        _make_row("rara"),
    ]
    clusters = rvh_mine.build_clusters(rows, rvh_mine.DEFAULT_HEAD_PATTERNS)
    assert [c.count for c in clusters] == [3, 1]


def test_action_labels_conservative():
    recurring = _make_row("metti la musica jazz", intent="AMAZON.FallbackIntent")
    singleton = _make_row("una cosa strana sola", intent="AMAZON.FallbackIntent")
    clusters = rvh_mine.build_clusters([recurring] * 3 + [singleton], rvh_mine.DEFAULT_HEAD_PATTERNS)
    by_rep = {c.representative: c for c in clusters}
    assert by_rep["metti la musica jazz"].action(min_cluster=2) == "new-sample candidate"
    assert by_rep["una cosa strana sola"].action(min_cluster=2) == "noise"


def test_head_present_recurring_cluster_is_carrier_candidate():
    row = _make_row("chiedi a mia collezione suona i beatles", intent="AMAZON.FallbackIntent", skill="")
    clusters = rvh_mine.build_clusters([row] * 2, rvh_mine.DEFAULT_HEAD_PATTERNS)
    assert clusters[0].head_stripped
    assert clusters[0].action(min_cluster=2) == "new-carrier candidate"


# --- report rendering and CLI ---


def test_report_renders_summary_tables(tmp_path):
    rows = [
        _rvh_row("metti la musica jazz", intent="AMAZON.FallbackIntent", skill="", timestamp="2026-11-28T08:00:00"),
        _rvh_row("metti la musica jazz", intent="AMAZON.FallbackIntent", skill="", timestamp="2026-11-30T09:00:00"),
        _rvh_row("ferma la musica dei pink floyd", intent="AMAZON.PauseIntent", timestamp="2026-12-01T10:00:00"),
    ]
    path = _write_jsonl(tmp_path, "rvh.jsonl", rows)
    parsed, shape, _ = rvh_mine.parse_file(path)
    interesting = [r for r in parsed if rvh_mine.row_is_interesting(r, include_all=False)]
    per_locale = {"it": rvh_mine.build_clusters(interesting, rvh_mine.DEFAULT_HEAD_PATTERNS)}
    report = rvh_mine.render_report(
        per_locale, [(path, shape, len(parsed), "")], [], min_cluster=2, include_all=False
    )
    assert "| interesting rows | 3 |" in report
    assert "| matched-nothing rows | 2 |" in report
    assert "| steal-suspect rows | 1 |" in report
    assert "## Locale: it" in report
    assert "proposed action: new-sample candidate" in report
    assert "2026-11-28T08:00:00 .. 2026-11-30T09:00:00" in report
    assert "heuristic v1" in report


def test_main_writes_report_and_exit_zero(tmp_path):
    path = _write_jsonl(tmp_path, "rvh.jsonl", [_rvh_row("suona i beatles", skill="")])
    report = tmp_path / "out.md"
    code = rvh_mine.main(["--input", path, "--report", str(report)])
    assert code == rvh_mine.EXIT_OK
    text = report.read_text(encoding="utf-8")
    assert "JF-995 v1 RVH mining report" in text
    assert "suona i beatles" in text


def test_main_exit_two_when_no_input_readable(tmp_path):
    code = rvh_mine.main(["--input", str(tmp_path / "missing.json")])
    assert code == rvh_mine.EXIT_NO_INPUT


def test_main_skips_unknown_shape_but_survives(tmp_path, capsys):
    good = _write_jsonl(tmp_path, "good.jsonl", [_rvh_row("suona i beatles", skill="")])
    bad = tmp_path / "bad.json"
    bad.write_text(json.dumps({"unrecognized": [{"no_text_field": 1}]}), encoding="utf-8")
    report = tmp_path / "out.md"
    code = rvh_mine.main(["--input", good, "--input", str(bad), "--report", str(report)])
    assert code == rvh_mine.EXIT_OK
    text = report.read_text(encoding="utf-8")
    assert "skipped" in text
    assert "| unknown |" in text


def test_main_locale_filter_buckets(tmp_path):
    rows = [
        _rvh_row("suona i beatles", skill="", locale="it-IT"),
        _rvh_row("play the beatles", skill="", locale="en-US"),
    ]
    path = _write_jsonl(tmp_path, "rvh.jsonl", rows)
    report = tmp_path / "out.md"
    code = rvh_mine.main(["--input", path, "--report", str(report), "--locale", "it"])
    assert code == rvh_mine.EXIT_OK
    text = report.read_text(encoding="utf-8")
    assert "## Locale: it" in text
    assert "## Locale: en" not in text
    assert "suona i beatles" in text
    assert "play the beatles" not in text


def test_main_include_all(tmp_path):
    rows = [
        _rvh_row("suona i beatles", intent="PlaySongIntent", timestamp="2026-12-01T08:00:00"),
        _rvh_row("metti la musica jazz", intent="AMAZON.FallbackIntent", skill=""),
    ]
    path = _write_jsonl(tmp_path, "rvh.jsonl", rows)
    report = tmp_path / "out.md"
    code = rvh_mine.main(["--input", path, "--report", str(report), "--all", "--min-cluster", "1"])
    assert code == rvh_mine.EXIT_OK
    text = report.read_text(encoding="utf-8")
    assert "suona i beatles" in text and "metti la musica jazz" in text
    assert "classes: fallback" in text and "classes: other" in text


# --- JF-995 review-fix round ---


def test_short_fallback_rows_are_interesting():
    # The unmatched tail is the tool's target: a 1-2-token fallback row
    # (head stripped off "chiedi a mia collezione pink floyd") must not
    # be dropped by the content-token floor.
    two = _make_row("pink floyd", intent="AMAZON.FallbackIntent", skill="")
    one = _make_row("beatles", intent="AMAZON.FallbackIntent", skill="")
    assert rvh_mine.row_is_interesting(two, include_all=False)
    assert rvh_mine.row_is_interesting(one, include_all=False)
    assert rvh_mine.cluster_class(two) == "fallback"


def test_short_transport_rows_stay_filtered_out():
    row = _make_row("la musica", intent="AMAZON.PauseIntent", skill="Jellyfin")
    assert not rvh_mine.row_is_interesting(row, include_all=False)


def test_head_stripping_is_start_anchored():
    # An interior token that resembles a head word must survive: the old
    # re.sub removed the FIRST match anywhere in the string.
    tokens, stripped = rvh_mine.strip_head(
        "metti ask la musica jazz".split(), rvh_mine.DEFAULT_HEAD_PATTERNS
    )
    assert not stripped
    assert tokens == ["metti", "ask", "la", "musica", "jazz"]


def test_head_stripping_still_strips_chained_heads():
    tokens, stripped = rvh_mine.strip_head(
        "chiedi a mia collezione pink floyd".split(), rvh_mine.DEFAULT_HEAD_PATTERNS
    )
    assert stripped
    assert tokens == ["pink", "floyd"]


def test_head_pattern_leading_anchor_is_stripped_not_doubled():
    # A user-supplied pattern that already anchors at ^ keeps working:
    # the tool strips the leading ^ before applying its own start anchor.
    tokens, stripped = rvh_mine.strip_head("per favore suona i beatles".split(), [r"^per\s+favore"])
    assert stripped
    assert tokens == ["suona", "i", "beatles"]


def test_decorated_header_falls_through_to_utterances(tmp_path):
    # An alias SUBSTRING in the header makes looks_like_header fire, but
    # no cell maps EXACTLY to a text column; the dump must survive as
    # plain per-line utterances (header excluded), not be lost as unknown.
    dump = tmp_path / "dump.csv"
    dump.write_text(
        "timestamp,transcriptions,device\n"
        "2026-12-01,chiedi a mia collezione suona i beatles,flex\n",
        encoding="utf-8",
    )
    rows, shape, warning = rvh_mine.parse_file(str(dump))
    assert warning is None
    assert shape == "text-csv"
    texts = [r.text for r in rows]
    assert texts == ["2026-12-01,chiedi a mia collezione suona i beatles,flex"]
    assert "timestamp,transcriptions,device" not in texts


def test_jsonl_truncated_line_is_counted_in_warning(tmp_path):
    # A JSONL cut mid-object must lose that line LOUDLY: the parse
    # succeeds for the intact lines and the warning names the skip count.
    path = tmp_path / "cut.jsonl"
    good = json.dumps(_rvh_row("suona i beatles", skill=""))
    bad = json.dumps(_rvh_row("metti la musica jazz", skill=""))[:20]
    path.write_text(good + "\n" + bad + "\n", encoding="utf-8")
    rows, shape, warning = rvh_mine.parse_file(str(path))
    assert shape == "jsonl"
    assert len(rows) == 1
    assert warning is not None and "1 unparseable line" in warning and "possible truncation" in warning


def test_jsonl_warning_reaches_the_report(tmp_path):
    path = tmp_path / "cut.jsonl"
    good = json.dumps(_rvh_row("suona i beatles", skill=""))
    path.write_text(good + "\n" + '{"timestamp": "2026-1', encoding="utf-8")
    report = tmp_path / "out.md"
    code = rvh_mine.main(["--input", str(path), "--report", str(report)])
    assert code == rvh_mine.EXIT_OK
    text = report.read_text(encoding="utf-8")
    assert "unparseable line" in text


def test_summary_counts_rows_per_class_not_cluster_class_presence():
    # A mixed cluster (one fallback row + one PlaySong row merging on the
    # near-duplicate key) must not double-count: matched-nothing = 1.
    rows = [
        _make_row("metti la musica jazz", intent="AMAZON.FallbackIntent", skill=""),
        _make_row("metti la musica blues", intent="PlaySongIntent", skill="Jellyfin"),
    ]
    clusters = rvh_mine.build_clusters(rows, rvh_mine.DEFAULT_HEAD_PATTERNS)
    per_locale = {"it": clusters}
    report = rvh_mine.render_report(per_locale, [], [], min_cluster=2, include_all=True)
    assert "| interesting rows | 2 |" in report
    assert "| matched-nothing rows | 1 |" in report
    assert "| steal-suspect rows | 0 |" in report
    assert "classes: fallback, other" in report


# --- JF-1003 v1.1: wake-word noise filter ---


def test_wake_word_detection_requires_the_word_alone():
    assert rvh_mine.is_wake_word_only("alexa")
    assert rvh_mine.is_wake_word_only("Alexa,")
    assert rvh_mine.is_wake_word_only("  ECHO ")
    assert rvh_mine.is_wake_word_only("computer")
    assert rvh_mine.is_wake_word_only("Amazon.")
    assert not rvh_mine.is_wake_word_only("alexa suona i beatles")
    assert not rvh_mine.is_wake_word_only("computer jazz")
    assert not rvh_mine.is_wake_word_only("ecosistema")


def test_wake_word_only_rows_counted_not_clustered(tmp_path):
    # The real-dump shape: 232 bare "alexa" + 8 "echo" rows drowned the
    # v1 report as one giant fallback cluster. They must surface ONLY as
    # the summary count plus a Warnings note.
    path = _write_jsonl(
        tmp_path,
        "rvh.jsonl",
        [
            _rvh_row("alexa", intent="Unknown", skill=""),
            _rvh_row("Alexa", intent="Unknown", skill=""),
            _rvh_row("Echo", intent=None, skill=""),
            _rvh_row("suona i pink floyd", intent="AMAZON.FallbackIntent", skill=""),
        ],
    )
    report = tmp_path / "out.md"
    code = rvh_mine.main(["--input", path, "--report", str(report)])
    assert code == rvh_mine.EXIT_OK
    text = report.read_text(encoding="utf-8")
    assert "| wake-word-only rows | 3 |" in text
    assert "3 wake-word-only rows excluded as noise" in text
    assert "| interesting rows | 1 |" in text
    assert "suona i pink floyd" in text
    assert "### alexa" not in text.lower()


def test_wake_word_rows_stay_excluded_with_all(tmp_path):
    # --all admits other-skill rows but never the wake-word noise.
    path = _write_jsonl(tmp_path, "rvh.jsonl", [_rvh_row("alexa", intent="Unknown", skill="")])
    report = tmp_path / "out.md"
    code = rvh_mine.main(["--input", path, "--report", str(report), "--all"])
    assert code == rvh_mine.EXIT_OK
    text = report.read_text(encoding="utf-8")
    assert "| wake-word-only rows | 1 |" in text
    assert "1 wake-word-only row excluded as noise" in text
    assert "| interesting rows | 0 |" in text
    assert "| clusters | 0 |" in text


# --- JF-1003 v1.1: intent-based routing classifier ---


def test_null_absent_or_unknown_intent_is_matched_nothing():
    # skillName is ALWAYS empty in RVH v2 dumps and no longer part of the
    # contract: intent alone decides. Absent/empty/Unknown intents (and
    # the intent-less text-shape rows) are the matched-nothing class.
    # JF-1003 review: a NON-EMPTY skillName is routing evidence (the row
    # reached a skill), so null intent + skill set is NOT matched-nothing.
    routed_fine = _make_row("suona i beatles", intent=None, skill="Jellyfin")
    assert not rvh_mine.is_matched_nothing(routed_fine)
    assert not rvh_mine.row_is_interesting(routed_fine, include_all=False)
    unknown = _make_row("suona i beatles", intent="Unknown", skill="")
    empty = _make_row("suona i beatles", intent="", skill="")
    null_no_skill = _make_row("suona i beatles", intent=None, skill="")
    for row in (unknown, empty, null_no_skill):
        assert rvh_mine.is_matched_nothing(row)
        assert rvh_mine.classify(row) == "fallback"
        assert rvh_mine.row_is_interesting(row, include_all=False)
        assert rvh_mine.cluster_class(row) == "fallback"


def test_fallback_intent_delivery_still_matched_nothing():
    row = _make_row("metti la musica jazz", intent="AMAZON.FallbackIntent", skill="")
    assert rvh_mine.is_matched_nothing(row)
    assert rvh_mine.classify(row) == "fallback"


def test_other_non_null_intent_is_other_skill_traffic():
    # Live-dump evidence: CaldaiaIntent/LavatriceIntent rows with
    # skillName="" DID reach another household skill.
    row = _make_row("doccia femmine", intent="CaldaiaIntent", skill="")
    assert rvh_mine.classify(row) == "other-skill"
    assert not rvh_mine.row_is_interesting(row, include_all=False)
    assert rvh_mine.row_is_interesting(row, include_all=True)
    assert rvh_mine.cluster_class(row) == "other"


def test_empty_skill_name_no_longer_means_matched_nothing():
    # The v1 doctrine (empty skillName = never reached a skill) is dead.
    row = _make_row("doccia femmine", intent="CaldaiaIntent", skill="")
    assert not rvh_mine.is_matched_nothing(row)


def test_steal_class_survives_the_intent_classifier():
    row = _make_row("ferma la musica dei pink floyd", intent="AMAZON.PauseIntent", skill="")
    assert rvh_mine.classify(row) == "steal"
    assert rvh_mine.row_is_interesting(row, include_all=False)
    assert rvh_mine.cluster_class(row) == "steal"


def test_steal_membership_is_case_insensitive_like_the_scope_check():
    # Review finding: an "amazon.pauseintent" spelling used to degrade to
    # other-skill and silently drop the steal suspect from the report.
    row = _make_row("ferma la musica dei pink floyd", intent="amazon.pauseintent", skill="")
    assert rvh_mine.classify(row) == "steal"
    assert rvh_mine.row_is_interesting(row, include_all=False)


def test_other_skill_rows_counted_and_excluded_by_default(tmp_path):
    path = _write_jsonl(
        tmp_path,
        "rvh.jsonl",
        [
            _rvh_row("doccia femmine", intent="CaldaiaIntent", skill=""),
            _rvh_row("quanto manca alla lavatrice", intent="LavatriceIntent", skill=""),
            _rvh_row("suona i pink floyd", intent="AMAZON.FallbackIntent", skill=""),
        ],
    )
    report = tmp_path / "out.md"
    code = rvh_mine.main(["--input", path, "--report", str(report)])
    assert code == rvh_mine.EXIT_OK
    text = report.read_text(encoding="utf-8")
    assert "| other-skill rows (excluded, pass --all to include) | 2 |" in text
    assert "| interesting rows | 1 |" in text
    assert "doccia femmine" not in text
    assert "lavatrice" not in text
    assert "suona i pink floyd" in text


def test_all_includes_other_skill_rows(tmp_path):
    path = _write_jsonl(tmp_path, "rvh.jsonl", [_rvh_row("doccia femmine", intent="CaldaiaIntent", skill="")])
    report = tmp_path / "out.md"
    code = rvh_mine.main(["--input", path, "--report", str(report), "--all", "--min-cluster", "1"])
    assert code == rvh_mine.EXIT_OK
    text = report.read_text(encoding="utf-8")
    assert "| other-skill rows (included via --all) | 1 |" in text
    assert "doccia femmine" in text
    assert "classes: other" in text


def test_skill_scope_marks_intents_as_in_scope(tmp_path):
    # Without a scope the intent is other-skill traffic; naming it with
    # --skill-scope (case-insensitive) keeps the row as in-scope traffic
    # that enters the report only under --all, like v1 successful traffic.
    path = _write_jsonl(tmp_path, "rvh.jsonl", [_rvh_row("suona i beatles", intent="PlaySongIntent", skill="")])
    report = tmp_path / "plain.md"
    assert rvh_mine.main(["--input", path, "--report", str(report)]) == rvh_mine.EXIT_OK
    text = report.read_text(encoding="utf-8")
    assert "| other-skill rows (excluded, pass --all to include) | 1 |" in text
    assert "suona i beatles" not in text

    report = tmp_path / "scoped.md"
    code = rvh_mine.main(
        ["--input", path, "--report", str(report), "--skill-scope", "playsongintent"]
    )
    assert code == rvh_mine.EXIT_OK
    text = report.read_text(encoding="utf-8")
    assert "| other-skill rows (excluded, pass --all to include) | 0 |" in text
    assert "| interesting rows | 0 |" in text

    report = tmp_path / "scoped_all.md"
    code = rvh_mine.main(
        ["--input", path, "--report", str(report), "--all", "--min-cluster", "1", "--skill-scope", "PlaySongIntent"]
    )
    assert code == rvh_mine.EXIT_OK
    text = report.read_text(encoding="utf-8")
    assert "suona i beatles" in text
    assert "classes: other" in text


# --- JF-1003 v1.1: native RVH v2 shape and ISO timestamps ---


def test_native_rvh_shape_parses(tmp_path):
    path = _write_jsonl(
        tmp_path, "rvh.jsonl", [_native_rvh_row("Chiedi a amico gastone doccia femmine", intent="CaldaiaIntent")]
    )
    result = rvh_mine.parse_dump(path)
    assert result.shape == "jsonl"
    assert result.native
    assert result.no_transcript == 0
    assert len(result.rows) == 1
    row = result.rows[0]
    assert row.native
    assert row.text == "Chiedi a amico gastone doccia femmine"
    assert row.intent == "CaldaiaIntent"
    assert row.skill == ""
    # creationTimestamp (epoch ms) is normalized to local-time ISO at
    # ingestion: the stored value is ISO, never raw epoch.
    assert row.timestamp == datetime.datetime.fromtimestamp(1793689897591 / 1000).isoformat(
        sep=" ", timespec="seconds"
    )
    assert row.device == "A3VRME03NAXFUB"


def test_native_transcript_takes_first_non_null(tmp_path):
    obj = _native_rvh_row("placeholder")
    obj["conversionDetails"]["ASR_REPLACEMENT_TEXT"] = [
        {"transcriptText": ""},
        {"transcriptText": None},
        {"transcriptText": "alexa metti jazz"},
        {"transcriptText": "later replacement"},
    ]
    path = _write_jsonl(tmp_path, "rvh.jsonl", [obj])
    result = rvh_mine.parse_dump(path)
    assert result.rows[0].text == "alexa metti jazz"


def test_profile_only_row_is_silent_no_transcript(tmp_path):
    path = _write_jsonl(tmp_path, "rvh.jsonl", [_profile_only_row()])
    result = rvh_mine.parse_dump(path)
    assert result.shape == "jsonl"
    assert result.rows == []
    assert result.no_transcript == 1
    assert result.native
    report = tmp_path / "out.md"
    code = rvh_mine.main(["--input", path, "--report", str(report)])
    assert code == rvh_mine.EXIT_OK
    text = report.read_text(encoding="utf-8")
    assert "| no-transcript rows (all files, pre-locale-filter) | 1 |" in text
    assert "skipped (" not in text


def test_customer_transcript_only_rows_are_no_transcript(tmp_path):
    # The mining loop consumes only ASR_REPLACEMENT_TEXT rows; a
    # CUSTOMER_TRANSCRIPT record (general speech) yields no row and
    # counts as no-transcript, never as other-skill traffic.
    obj = {
        "conversionDetails": {"CUSTOMER_TRANSCRIPT": [{"transcriptText": "accendi la luce"}]},
        "creationTimestamp": 1793689897591,
        "intent": "TurnOnApplianceIntent",
        "skillName": "",
        "deviceType": "A3VRME03NAXFUB",
    }
    path = _write_jsonl(tmp_path, "rvh.jsonl", [obj])
    result = rvh_mine.parse_dump(path)
    assert result.rows == []
    assert result.no_transcript == 1


def test_top_level_text_alias_wins_over_nested(tmp_path):
    obj = _native_rvh_row("nested text")
    obj["transcription"] = "flat text"
    path = _write_jsonl(tmp_path, "rvh.jsonl", [obj])
    result = rvh_mine.parse_dump(path)
    assert result.rows[0].text == "flat text"
    assert not result.rows[0].native
    assert not result.native


def test_native_dump_end_to_end_report(tmp_path):
    rows = [
        _native_rvh_row("suona i pink floyd", intent="AMAZON.FallbackIntent", creation_ts=1793689800000),
        _native_rvh_row("suona i pink floyd", intent="AMAZON.FallbackIntent", creation_ts=1793775600000),
        _profile_only_row(),
    ]
    path = _write_jsonl(tmp_path, "rvh.jsonl", rows)
    report = tmp_path / "out.md"
    code = rvh_mine.main(["--input", path, "--report", str(report)])
    assert code == rvh_mine.EXIT_OK
    text = report.read_text(encoding="utf-8")
    assert "native RVH v2" in text
    assert "| no-transcript rows (all files, pre-locale-filter) | 1 |" in text
    assert "| interesting rows | 2 |" in text
    expected_lo = datetime.datetime.fromtimestamp(1793689800000 / 1000).isoformat(sep=" ", timespec="seconds")
    expected_hi = datetime.datetime.fromtimestamp(1793775600000 / 1000).isoformat(sep=" ", timespec="seconds")
    assert f"- date range: {expected_lo} .. {expected_hi}" in text
    assert "1793689800000" not in text
    assert "1793775600000" not in text
    assert "local time" in text


def test_epoch_millis_normalize_to_local_iso():
    expected = datetime.datetime.fromtimestamp(1793689897591 / 1000).isoformat(sep=" ", timespec="seconds")
    assert rvh_mine.normalize_timestamp("1793689897591") == expected
    assert rvh_mine.normalize_timestamp("2026-11-28T08:00:00") == "2026-11-28T08:00:00"
    assert rvh_mine.normalize_timestamp("") == ""
    assert rvh_mine.normalize_timestamp(None) is None
    assert rvh_mine.normalize_timestamp("123") == "123"


def test_mixed_epoch_and_iso_dates_sort_correctly(tmp_path):
    # Ingestion normalization makes cluster date sorting total across
    # mixed dump kinds: a raw epoch string would always sort before any
    # ISO date ('1' < '2') and report a swapped range. One flattened ISO
    # row plus one native RVH epoch-ms row (a LATER instant), clustered
    # together: the range must run ISO-first.
    rows = [
        _rvh_row("suona i pink floyd", intent="AMAZON.FallbackIntent", skill="", timestamp="2026-11-20T10:00:00"),
        _native_rvh_row("suona i pink floyd", intent="AMAZON.FallbackIntent", creation_ts=1796367600000),
    ]
    path = _write_jsonl(tmp_path, "rvh.jsonl", rows)
    result = rvh_mine.parse_dump(path)
    clusters = rvh_mine.build_clusters(result.rows, rvh_mine.DEFAULT_HEAD_PATTERNS)
    expected = datetime.datetime.fromtimestamp(1796367600000 / 1000).isoformat(sep=" ", timespec="seconds")
    assert clusters[0].date_range() == f"2026-11-20T10:00:00 .. {expected}"


def test_same_day_mixed_kind_dates_do_not_reverse(tmp_path):
    # Review finding: normalized epoch values use a space separator while
    # pass-through ISO keeps "T", and on the SAME calendar day " " sorts
    # before "T", so a raw sort reversed the range. The canonicalized
    # sort key must order the later instant last regardless of kind.
    later = datetime.datetime(2026, 12, 4, 23, 30)
    rows = [
        _rvh_row("suona i pink floyd", intent="AMAZON.FallbackIntent", skill="", timestamp="2026-12-04T01:00:00"),
        _native_rvh_row(
            "suona i pink floyd", intent="AMAZON.FallbackIntent", creation_ts=int(later.timestamp() * 1000)
        ),
    ]
    path = _write_jsonl(tmp_path, "rvh.jsonl", rows)
    result = rvh_mine.parse_dump(path)
    clusters = rvh_mine.build_clusters(result.rows, rvh_mine.DEFAULT_HEAD_PATTERNS)
    expected = later.isoformat(sep=" ", timespec="seconds")
    assert clusters[0].date_range() == f"2026-12-04T01:00:00 .. {expected}"


def test_non_object_json_line_counts_as_skipped(tmp_path):
    # Review finding: a line that parses as valid JSON but is not an
    # object used to vanish from every count; it must reach the
    # truncation warning like any other lost line.
    path = tmp_path / "mixed.jsonl"
    good = json.dumps(_rvh_row("suona i beatles", skill=""))
    path.write_text(good + "\n[1,2]\n", encoding="utf-8")
    result = rvh_mine.parse_dump(str(path))
    assert result.shape == "jsonl"
    assert len(result.rows) == 1
    assert result.warning is not None and "1 unparseable line" in result.warning


def test_non_object_json_list_entry_counts_as_skipped(tmp_path):
    # Review finding, json-list sibling: the fix round first patched only
    # the JSONL branch; a non-object entry in a JSON-list dump must warn
    # the same way instead of silently vanishing.
    path = tmp_path / "dump.json"
    payload = "[" + json.dumps(_rvh_row("suona i beatles", skill="")) + ', "garbage-entry"]'
    path.write_text(payload, encoding="utf-8")
    result = rvh_mine.parse_dump(str(path))
    assert result.shape == "json-list"
    assert len(result.rows) == 1
    assert result.warning is not None and "1 non-object entry" in result.warning


def test_locale_run_counts_only_the_locale_population(tmp_path):
    # Every row-level summary count describes the same post-locale
    # population: noise and other-skill rows from OTHER locales must not
    # leak into a --locale run's counts.
    path = _write_jsonl(
        tmp_path,
        "rvh.jsonl",
        [
            _rvh_row("alexa", intent="Unknown", skill="", locale="en-US"),
            _rvh_row("doccia femmine", intent="CaldaiaIntent", skill="", locale="en-US"),
            _rvh_row("suona i pink floyd", intent="AMAZON.FallbackIntent", skill="", locale="it-IT"),
        ],
    )
    report = tmp_path / "out.md"
    code = rvh_mine.main(["--input", path, "--report", str(report), "--locale", "it"])
    assert code == rvh_mine.EXIT_OK
    text = report.read_text(encoding="utf-8")
    assert "| wake-word-only rows | 0 |" in text
    assert "| other-skill rows (excluded, pass --all to include) | 0 |" in text
    assert "| interesting rows | 1 |" in text
