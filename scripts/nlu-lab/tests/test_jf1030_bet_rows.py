"""JF-1030: the catalog-snapshot injection (models.inject_catalog_snapshot),
the run-file block (run.catalog_snapshot round-trip), the compare bet-row
annotation (_annotate_flips) and the --live + --snapshot refusal. Fully
offline: no lab.json, no network, no deploy."""
import json
from pathlib import Path

import pytest

import _paths
_paths.bootstrap()

import cli
import models
from nlu_static.effective_model import (
    EffectiveModel,
    IntentSpec,
    SlotSpec,
    SlotTypeVocab,
    build_effective_model,
)
from runs import RowResult, RowStatus, RunRecord, RowDiff, load_run, save_run

SNAPSHOT = {
    "schema": 1,
    "locales": {
        "*": {
            "SeriesName": [{"value": "Murderbot"}],
            "JellyfinArtist": [{"value": "John Lennon", "synonyms": ["john"]}],
            "NotACatalogType": [{"value": "x"}],
        }
    },
}


def _model() -> dict:
    return {
        "languageModel": {
            "invocationName": "jellyfin nlu laboratorio",
            "intents": [
                {"name": "PlayEpisodeIntent",
                 "samples": ["metti la stagione {season_number} episodio {episode_number} di {series_name}"],
                 "slots": [
                     {"name": "series_name", "type": "SeriesName"},
                     {"name": "season_number", "type": "AMAZON.NUMBER"},
                 ]},
            ],
            "types": [
                {"name": "SeriesName", "values": [{"name": {"value": "Breaking Bad"}}]},
                {"name": "NotACatalogType", "values": [{"name": {"value": "seed"}}]},
            ],
        }
    }


def _snapshot_file(tmp_path) -> Path:
    path = tmp_path / "snapshot.json"
    path.write_text(json.dumps(SNAPSHOT), encoding="utf-8")
    return path


# --- inject_catalog_snapshot ---

def test_injection_replaces_declared_catalog_types_and_records_the_limit(tmp_path):
    model = _model()
    info = models.inject_catalog_snapshot(model, str(_snapshot_file(tmp_path)), "it-IT")[1]
    lm = model["languageModel"]
    series = next(t for t in lm["types"] if t["name"] == "SeriesName")
    assert [v["name"]["value"] for v in series["values"]] == ["Murderbot"]
    # the seed is REPLACED, not merged
    assert len(series["values"]) == 1
    # a non-catalog type named by the snapshot is ignored, never applied
    other = next(t for t in lm["types"] if t["name"] == "NotACatalogType")
    assert [v["name"]["value"] for v in other["values"]] == ["seed"]
    assert info["ignored_types"] == ["JellyfinArtist", "NotACatalogType"]
    assert info["types"] == {"SeriesName": 1}
    assert info["mode"] == "static-values"
    assert "does not close it" in info["limit"]


def test_injection_carries_synonyms(tmp_path):
    model = _model()
    # this model does not declare JellyfinArtist: the snapshot's entry for it
    # must be ignored, not add a type to the model
    models.inject_catalog_snapshot(model, str(_snapshot_file(tmp_path)), "it-IT")
    lm = model["languageModel"]
    assert "JellyfinArtist" not in [t["name"] for t in lm["types"]]
    snap = json.loads((_snapshot_file(tmp_path)).read_text())
    snap["locales"]["*"]["SeriesName"] = [
        {"value": "Murderbot", "synonyms": ["mordbot"]}]
    (tmp_path / "snap2.json").write_text(json.dumps(snap), encoding="utf-8")
    models.inject_catalog_snapshot(model, str(tmp_path / "snap2.json"), "it-IT")
    series = next(t for t in lm["types"] if t["name"] == "SeriesName")
    assert series["values"][0]["name"]["synonyms"] == ["mordbot"]


def test_injection_without_locale_entry_keeps_committed_values(tmp_path):
    model = _model()
    path = tmp_path / "empty.json"
    path.write_text(json.dumps({"schema": 1, "locales": {"es-ES": {}}}), encoding="utf-8")
    _, info = models.inject_catalog_snapshot(model, str(path), "it-IT")
    series = next(t for t in model["languageModel"]["types"]
                  if t["name"] == "SeriesName")
    assert [v["name"]["value"] for v in series["values"]] == ["Breaking Bad"]
    assert "no entry for locale it-IT" in info["note"]


def test_injection_refuses_an_invalid_snapshot(tmp_path):
    model = _model()
    path = tmp_path / "bad.json"
    path.write_text("{}", encoding="utf-8")  # no schema key
    with pytest.raises(ValueError):
        models.inject_catalog_snapshot(model, str(path), "it-IT")


def test_injection_refuses_a_type_entry_without_a_name(tmp_path):
    model = _model()
    model["languageModel"]["types"].append({"values": []})
    with pytest.raises(ValueError, match="without a string 'name'"):
        models.inject_catalog_snapshot(model, str(_snapshot_file(tmp_path)), "it-IT")


def test_injection_refuses_values_over_the_alexa_limit(tmp_path):
    model = _model()
    snap = json.loads(_snapshot_file(tmp_path).read_text())
    snap["locales"]["*"]["SeriesName"] = [{"value": "x" * 141}]
    path = tmp_path / "long.json"
    path.write_text(json.dumps(snap), encoding="utf-8")
    with pytest.raises(ValueError, match="140-char"):
        models.inject_catalog_snapshot(model, str(path), "it-IT")


def test_injection_refuses_an_all_blank_replacement(tmp_path):
    model = _model()
    snap = json.loads(_snapshot_file(tmp_path).read_text())
    snap["locales"]["*"]["SeriesName"] = [{"value": ""}]
    path = tmp_path / "blank.json"
    path.write_text(json.dumps(snap), encoding="utf-8")
    with pytest.raises(ValueError, match="0 usable"):
        models.inject_catalog_snapshot(model, str(path), "it-IT")
    # the committed seed survived the refusal
    series = next(t for t in model["languageModel"]["types"]
                  if t["name"] == "SeriesName")
    assert [v["name"]["value"] for v in series["values"]] == ["Breaking Bad"]


# --- run file round-trip ---

def _run(tmp_path: Path) -> RunRecord:
    return RunRecord(
        id="20261229-000000-test", timestamp="2026-12-29T00:00:00",
        locale="it-IT", label="test", model_source="template:it-IT",
        model_sha256="a" * 64, skill_id="amzn1.ask.skill.x", status="ok",
        catalog_snapshot={"mode": "static-values", "path": "/tmp/s.json",
                          "types": {"SeriesName": 1}, "limit": "static values"},
        results=[RowResult(utterance="u", source="fixture", status=RowStatus.OK,
                           expected_intent=None, selected_intent=None,
                           slots={}, considered_intents=[], raw={},
                           considered_hypotheses=[])])


def test_catalog_snapshot_block_survives_save_and_load(tmp_path):
    run = _run(tmp_path)
    path = save_run(tmp_path, run)
    loaded = load_run(path)
    assert loaded.catalog_snapshot["mode"] == "static-values"
    assert loaded.catalog_snapshot["types"] == {"SeriesName": 1}


def test_older_run_file_without_the_block_loads_as_none(tmp_path):
    run = _run(tmp_path)
    path = save_run(tmp_path, run)
    data = json.loads(path.read_text())
    del data["catalog_snapshot"]
    path.write_text(json.dumps(data))
    assert load_run(path).catalog_snapshot is None


# --- --live + --snapshot refusal ---

def test_run_refuses_live_and_snapshot_together(tmp_path):
    argv = ["run", "--live", "--locale", "it-IT", "--template",
            "--snapshot", str(_snapshot_file(tmp_path)), "--label", "x"]
    args = cli.build_parser().parse_args(argv)
    assert cli.cmd_run(args, lab_dir=tmp_path) == 1


# --- compare bet-row annotation ---

def _synthetic_effective_model(locale: str):
    types = {
        "SeriesName": SlotTypeVocab(name="SeriesName", kind="CATALOG",
                                    entries=(("Breaking Bad", ()),)),
    }
    intents = [
        IntentSpec(name="PlayEpisodeIntent",
                   samples=("guarda {series_name}",),
                   slots=(SlotSpec("series_name", "SeriesName"),)),
        IntentSpec(name="PlaySongIntent", samples=("metti {song}",),
                   slots=(SlotSpec("song", "AMAZON.MusicRecording"),)),
    ]
    return EffectiveModel(locale=locale, intents=tuple(intents),
                          types=tuple(types[n] for n in sorted(types)),
                          source="committed", snapshot_types=(), notes=())


def _run_with_rows(locale: str) -> RunRecord:
    return RunRecord(
        id="20261229-000100-new", timestamp="2026-12-29T00:01:00",
        locale=locale, label="new", model_source="template",
        model_sha256="b" * 64, skill_id="amzn1.ask.skill.x", status="ok",
        results=[
            RowResult(utterance="guarda murderbot", source="fixture",
                      status=RowStatus.OK, expected_intent="PlayEpisodeIntent",
                      selected_intent="PlaySongIntent", slots={},
                      considered_intents=[], raw={}, considered_hypotheses=[]),
            RowResult(utterance="guarda breaking bad", source="fixture",
                      status=RowStatus.OK, expected_intent="PlayEpisodeIntent",
                      selected_intent="PlaySongIntent", slots={},
                      considered_intents=[], raw={}, considered_hypotheses=[]),
        ])


def test_compare_annotates_flips_and_flags_bet_rows(monkeypatch):
    run_new = _run_with_rows("it-IT")
    monkeypatch.setattr(
        "nlu_static.effective_model.build_effective_model",
        lambda locale, **kwargs: _synthetic_effective_model(locale))
    diffs = [
        RowDiff(utterance="guarda murderbot", source="fixture", kind="red"),
        RowDiff(utterance="guarda breaking bad", source="fixture", kind="red"),
        RowDiff(utterance="same row", source="fixture", kind="same"),
    ]
    cli._annotate_flips(diffs, run_new)
    bet = diffs[0]
    literal = diffs[1]
    assert bet.static_class == "NO_SAMPLE_MATCH"
    assert bet.bet_reason and "SeriesName" in bet.bet_reason
    assert literal.static_class == "UNCONTESTED"
    assert literal.bet_reason is None
    assert diffs[2].static_class is None


def test_compare_annotation_degrades_without_a_locale_model(monkeypatch, capsys):
    run_new = _run_with_rows("xx-XX")
    monkeypatch.setattr(
        "nlu_static.effective_model.build_effective_model",
        lambda locale, **kwargs: (_ for _ in ()).throw(FileNotFoundError(locale)))
    diffs = [RowDiff(utterance="guarda murderbot", source="fixture", kind="red")]
    cli._annotate_flips(diffs, run_new)
    assert diffs[0].static_class is None
    assert "classification unavailable" in capsys.readouterr().err


def test_compare_annotation_skips_spaceless_locales_with_the_skip_line(capsys):
    run_new = _run_with_rows("ja-JP")
    diffs = [RowDiff(utterance="ドラマを再生して", source="fixture", kind="red")]
    cli._annotate_flips(diffs, run_new)
    assert diffs[0].static_class is None
    assert "SKIP ja-JP" in capsys.readouterr().err
