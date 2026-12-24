import yaml
import pytest

import battery
from battery import WorkingsetRefused, load_battery

FIXTURE_TESTS = [
    {"utterance": "Wiederholung aus", "expected_intent": "LoopAllOffIntent", "expected_slots": {}},
    {"utterance": "Lied wiederholen", "expected_intent": "RepeatSingleOnIntent|AMAZON.RepeatIntent", "expected_slots": {}},
]


def _doc(locale="de-DE", tests=()):
    return {"locale": locale, "invocation_name": "meine sammlung", "tests": list(tests)}


def _write(tmp_path, name, doc):
    p = tmp_path / name
    p.write_text(yaml.safe_dump(doc, allow_unicode=True), encoding="utf-8")
    return p


def test_fixture_load_excludes_e2e_family(tmp_path):
    _write(tmp_path, "de-DE.yaml", _doc(tests=FIXTURE_TESTS))
    _write(tmp_path, "e2e_smoke_de-DE.yaml", _doc(tests=[{"utterance": "e2e only row", "expected_intent": "SomeIntent"}]))
    rows = load_battery("de-DE", tmp_path, None, None)
    assert [r.utterance for r in rows] == ["Wiederholung aus", "Lied wiederholen"]
    assert all(r.source == "fixture" for r in rows)


def test_workingset_missing_file_refused(tmp_path):
    """A provided-but-missing workingset refuses (never silently contributes
    zero rows); the CLI-facing '--workingset ...: no such file' text is the
    same message the old cli-side existence check emitted."""
    with pytest.raises(WorkingsetRefused, match="no such file"):
        load_battery("de-DE", tmp_path, tmp_path / "nope.yaml", None)


def test_workingset_locale_mismatch_refused(tmp_path):
    """Moved from test_cli_run (the refusal now lives here, where the workingset
    is parsed once): a workingset declaring another locale must refuse with the
    CLI-facing message text, never silently feed foreign rows to profile-nlu."""
    ws = _write(tmp_path, "ws.yaml", _doc(locale="it-IT",
                                          tests=[{"utterance": "riproduci"}]))
    with pytest.raises(WorkingsetRefused, match="it-IT.*de-DE"):
        load_battery("de-DE", tmp_path, ws, None)


def test_workingset_unparseable_yaml_refused(tmp_path):
    ws = tmp_path / "ws.yaml"
    ws.write_text("tests: [unclosed", encoding="utf-8")
    with pytest.raises(WorkingsetRefused, match="not parseable YAML"):
        load_battery("de-DE", tmp_path, ws, None)


def test_workingset_non_utf8_refuses(tmp_path):
    """JF-956 follow-up: the workingset wrap covered only yaml.YAMLError, so a
    non-UTF-8 workingset file raised raw UnicodeDecodeError while the fixture
    path already refused the byte-identical corruption; both wraps now cover
    decode failures with the same 'not valid UTF-8' message shape."""
    ws = tmp_path / "ws.yaml"
    ws.write_bytes(b"\xff\x00binary not utf-8")
    with pytest.raises(WorkingsetRefused, match="not valid UTF-8"):
        load_battery("de-DE", tmp_path / "absent-fixtures", ws, None)


def test_workingset_non_mapping_top_level_refused(tmp_path):
    ws = _write(tmp_path, "ws.yaml", ["not", "a", "mapping"])
    with pytest.raises(WorkingsetRefused, match="expected a mapping"):
        load_battery("de-DE", tmp_path, ws, None)


def test_fixture_row_with_typo_key_refuses(tmp_path):
    """JF-935: a fixture row keyed 'utterrence' used to raise KeyError, which
    escaped the CLI's except (RunRefused, LabConfigError) as a raw traceback.
    The refusal names the file and the 1-based row index, and lists the row's
    keys so the typo is visible."""
    _write(tmp_path, "de-DE.yaml", _doc(tests=[
        {"utterance": "ok row", "expected_intent": "A"},
        {"utterrence": "typo row", "expected_intent": "B"}]))
    with pytest.raises(WorkingsetRefused) as exc_info:
        load_battery("de-DE", tmp_path, None, None)
    msg = str(exc_info.value)
    assert "row #2" in msg and "de-DE.yaml" in msg
    assert "no utterance" in msg and "'utterrence'" in msg


def test_fixture_row_bare_list_item_refuses(tmp_path):
    """JF-935: '- some utterance' (a bare string row) used to raise TypeError
    on case.get; it refuses with the file and row index instead."""
    _write(tmp_path, "de-DE.yaml", _doc(tests=["some utterance"]))
    with pytest.raises(WorkingsetRefused, match=r"row #1.*expected a mapping"):
        load_battery("de-DE", tmp_path, None, None)


def test_workingset_row_with_typo_key_refuses(tmp_path):
    """JF-935: the same typo'd-key shape in a workingset row refused the same
    way (KeyError before the fix), naming the workingset file and row index."""
    ws = _write(tmp_path, "ws.yaml", _doc(tests=[{"utterrence": "spiele musik"}]))
    with pytest.raises(WorkingsetRefused) as exc_info:
        load_battery("de-DE", tmp_path, ws, None)
    msg = str(exc_info.value)
    assert "workingset" in msg and "ws.yaml" in msg and "row #1" in msg
    assert "no utterance" in msg


def test_workingset_row_bare_list_item_refuses(tmp_path):
    ws = _write(tmp_path, "ws.yaml", _doc(tests=["spiele musik"]))
    with pytest.raises(WorkingsetRefused, match=r"row #1.*expected a mapping"):
        load_battery("de-DE", tmp_path, ws, None)


def test_null_utterance_still_reaches_cli_refusal(tmp_path):
    """JF-935 scope guard: an utterance key PRESENT with a None value is not
    battery's refusal; it must keep flowing to the CLI's None/empty check
    unchanged (test_cli_run.test_run_refuses_null_utterance_row owns it)."""
    ws = _write(tmp_path, "ws.yaml", _doc(tests=[{"utterance": None}]))
    rows = load_battery("de-DE", tmp_path, ws, None)
    assert len(rows) == 1 and rows[0].utterance is None


def test_null_utterance_bypasses_filter_k(tmp_path):
    """JF-935 review fix: with -k set the bare membership test TypeError'd on
    a None-utterance row before the CLI's refusal could see it; non-string
    utterances now bypass the filter so the row still reaches that refusal."""
    ws = _write(tmp_path, "ws.yaml", _doc(tests=[
        {"utterance": "spiele musik", "expected_intent": "A"},
        {"utterance": None}]))
    rows = load_battery("de-DE", tmp_path, ws, "kein-treffer")
    assert [r.utterance for r in rows] == [None]
    # a matching filter keeps BOTH rows: strings filter, the None row is kept
    # for the CLI's refusal instead of being silently dropped or crashing
    rows = load_battery("de-DE", tmp_path, ws, "spiele")
    assert [r.utterance for r in rows] == ["spiele musik", None]


def test_workingset_loads_fixture_format(tmp_path):
    fixtures = tmp_path / "fixtures"
    fixtures.mkdir()
    ws = _write(tmp_path, "workingset.yaml", _doc(tests=[
        {"utterance": "spiele das album magellan", "expected_intent": "PlayAlbumIntent"}]))
    rows = load_battery("de-DE", fixtures, ws, None)
    assert [(r.utterance, r.source, r.expected_intent) for r in rows] == [
        ("spiele das album magellan", "workingset", "PlayAlbumIntent")]


def test_missing_expected_intent_is_none(tmp_path):
    fixtures = tmp_path / "fixtures"
    fixtures.mkdir()
    ws = _write(tmp_path, "ws.yaml", _doc(tests=[{"utterance": "spiele die streithörnchen"}]))
    rows = load_battery("de-DE", fixtures, ws, None)
    assert len(rows) == 1
    assert rows[0].expected_intent is None


def test_pipe_alternatives_preserved_verbatim(tmp_path):
    ws = _write(tmp_path, "ws.yaml", _doc(tests=FIXTURE_TESTS))
    rows = load_battery("de-DE", tmp_path, ws, None)
    assert rows[1].expected_intent == "RepeatSingleOnIntent|AMAZON.RepeatIntent"


def test_filter_k_applies_to_both_sources(tmp_path):
    fixtures = tmp_path / "fixtures"
    fixtures.mkdir()
    _write(fixtures, "de-DE.yaml", _doc(tests=[
        {"utterance": "filter alpha one", "expected_intent": "A"},
        {"utterance": "other two", "expected_intent": "B"}]))
    ws = _write(tmp_path, "ws.yaml", _doc(tests=[
        {"utterance": "filter alpha three", "expected_intent": "C"},
        {"utterance": "other four"}]))
    rows = load_battery("de-DE", fixtures, ws, "alpha")
    assert {(r.utterance, r.source) for r in rows} == {
        ("filter alpha one", "fixture"), ("filter alpha three", "workingset")}
    assert load_battery("de-DE", fixtures, ws, "zzz-no-match") == []


def test_duplicate_utterance_across_sources_distinct(tmp_path):
    fixtures = tmp_path / "fixtures"
    fixtures.mkdir()
    _write(fixtures, "de-DE.yaml", _doc(tests=[{"utterance": "spiele musik von die streithörnchen", "expected_intent": "FixtureIntent"}]))
    ws = _write(tmp_path, "ws.yaml", _doc(tests=[{"utterance": "spiele musik von die streithörnchen", "expected_intent": "WorkingsetIntent"}]))
    rows = load_battery("de-DE", fixtures, ws, None)
    assert len(rows) == 2
    by_source = {r.source: r for r in rows}
    assert by_source["fixture"].expected_intent == "FixtureIntent"
    assert by_source["workingset"].expected_intent == "WorkingsetIntent"


# --- review round (2026-11-24): fixture top level and expected_intent shape ----------------


def test_fixture_non_dict_top_level_refuses_not_silently_skips(tmp_path):
    fixtures = tmp_path / "fixtures"
    fixtures.mkdir()
    (fixtures / "de-DE.yaml").write_text("- some utterance\n- another\n", encoding="utf-8")
    with pytest.raises(battery.WorkingsetRefused, match="top level"):
        battery.load_battery("de-DE", fixtures, None, None)


def test_fixture_empty_file_parsing_to_none_refuses(tmp_path):
    fixtures = tmp_path / "fixtures"
    fixtures.mkdir()
    (fixtures / "de-DE.yaml").write_text("", encoding="utf-8")
    with pytest.raises(battery.WorkingsetRefused, match="top level"):
        battery.load_battery("de-DE", fixtures, None, None)


def test_non_string_expected_intent_refuses_with_row_context(tmp_path):
    ws = tmp_path / "ws.yaml"
    ws.write_text(
        "locale: de-DE\n"
        "invocation_name: x\n"
        "tests:\n"
        "  - utterance: spiele musik\n"
        "    expected_intent: [PlaySongIntent, PlayAlbumIntent]\n",
        encoding="utf-8",
    )
    with pytest.raises(battery.WorkingsetRefused, match="expected_intent"):
        battery.load_battery("de-DE", tmp_path / "absent-fixtures", ws, None)


# --- JF-956: fixture-read parse and decode refusals (the workingset twin's wrap) -----------


def test_fixture_malformed_yaml_refuses(tmp_path):
    """JF-956: malformed fixture YAML text raised yaml.YAMLError raw from the
    fixture loop while the workingset twin refused the byte-identical
    corruption; the fixture read now wraps its read the same way."""
    fixtures = tmp_path / "fixtures"
    fixtures.mkdir()
    (fixtures / "de-DE.yaml").write_text("tests: [unclosed", encoding="utf-8")
    with pytest.raises(WorkingsetRefused, match="not parseable YAML"):
        battery.load_battery("de-DE", fixtures, None, None)


def test_fixture_non_utf8_refuses(tmp_path):
    """JF-956: a non-UTF-8 fixture file raised UnicodeDecodeError from the
    strict utf-8 read before yaml ever parsed; it refuses cleanly instead."""
    fixtures = tmp_path / "fixtures"
    fixtures.mkdir()
    (fixtures / "de-DE.yaml").write_bytes(b"\xff\x00binary not utf-8")
    with pytest.raises(WorkingsetRefused, match="not valid UTF-8"):
        battery.load_battery("de-DE", fixtures, None, None)


# --- JF-1010: skip_reason rows ---

def test_skip_reason_row_loaded_with_reason(tmp_path):
    """A skip_reason row loads with the reason carried through (the judgment
    layer, not the loader, decides what to do with it)."""
    _write(tmp_path, "de-DE.yaml", _doc(tests=[
        {"utterance": "pleia matrix", "expected_intent": "FallbackIntent",
         "skip_reason": "documented NO_SELECTION (JF-585)"},
        {"utterance": "normal row", "expected_intent": "A"}]))
    rows = load_battery("de-DE", tmp_path, None, None)
    assert rows[0].skip_reason == "documented NO_SELECTION (JF-585)"
    assert rows[1].skip_reason is None


def test_workingset_skip_reason_row_loaded_with_reason(tmp_path):
    ws = _write(tmp_path, "ws.yaml", _doc(tests=[
        {"utterance": "pleia matrix", "skip_reason": "tracked non-passing state"}]))
    rows = load_battery("de-DE", tmp_path, ws, None)
    assert rows[0].skip_reason == "tracked non-passing state"


@pytest.mark.parametrize("bad", ["   ", 5])
def test_invalid_skip_reason_refuses(tmp_path, bad):
    """The pytest battery path asserts skip_reason is a non-empty string
    (tests/integration/test_nlu.py); the lab loader refuses the same shapes
    at preflight instead of judging a row the pytest suite would skip."""
    _write(tmp_path, "de-DE.yaml", _doc(tests=[
        {"utterance": "pleia matrix", "expected_intent": "FallbackIntent",
         "skip_reason": bad}]))
    with pytest.raises(WorkingsetRefused, match="skip_reason must be a non-empty string"):
        load_battery("de-DE", tmp_path, None, None)


@pytest.mark.parametrize("absent", [None, ""])
def test_falsy_skip_reason_behaves_as_absent(tmp_path, absent):
    """A None or empty skip_reason is falsy exactly like the pytest guard
    (`if skip_reason:`): the row is an ordinary judged row, not a refusal."""
    _write(tmp_path, "de-DE.yaml", _doc(tests=[
        {"utterance": "pleia matrix", "expected_intent": "FallbackIntent",
         "skip_reason": absent}]))
    rows = load_battery("de-DE", tmp_path, None, None)
    assert rows[0].skip_reason is None
