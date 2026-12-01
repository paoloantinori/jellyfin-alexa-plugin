"""JF-996: the pytest harness for the Phase 13 DecadeSuggestions drift guard.

The broken-case battery that used to live in the validator's hidden
--selftest-decade-guard mode runs here instead: _decade_citation_errors is
the pure decision core, so every case is fixture-driven over synthetic
vocabularies (transcribed from the real Decade types' shape, already
normalized the way _decade_vocabulary emits them). The review-round cases
below additionally drive the real tree read-only: the boundary-anchor and
hint-table acceptance probes load the real Decade vocabularies through
_decade_vocabulary, the healthy-sentence sweep reads the committed
locale JSONs, and the loader cases use pytest's tmp_path plus monkeypatch
so no repo file is ever mutated; the real tree stays covered end-to-end by
the validator's own Phase 13, which the validate-models CI job blocks on.
"""
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))

import validate_interaction_models as vim  # noqa: E402
from validate_interaction_models import (  # noqa: E402
    LOCALE_DIR,
    WRAPPER_MARKERS,
    _decade_citation_errors,
    _decade_cross_locale_sets,
)

# Synthetic vocabularies: values plus synonyms, lowercase, exactly the shape
# _decade_vocabulary emits (it is the one normalization point).
EN_VOCAB = ["the sixties", "the seventies", "the nineties"]
NL_VOCAB = ["de jaren 60", "de jaren 70", "de jaren 90"]
CROSS_PHRASES, CROSS_WORDS = _decade_cross_locale_sets(
    {"en-US": EN_VOCAB, "nl-NL": NL_VOCAB}
)


def _errors(locale: str, sentence: str, phrases: list[str]) -> list[str]:
    return _decade_citation_errors(
        locale, sentence, phrases, CROSS_PHRASES, CROSS_WORDS
    )


def test_healthy_sentence_resolves_clean():
    """The committed en-US sentence shape over its own vocabulary: no errors."""
    sentence = "You can also ask for the sixties, the seventies, or the nineties."
    assert _errors("en-US", sentence, EN_VOCAB) == []


def test_spelled_out_miss_dead_ends():
    """The nl-NL review class: a spelled-out decade the vocabulary does not
    own ('jaren zestig') looks like a citation via the cross-locale word
    'jaren' yet resolves to nothing, the silent on-device dead-end."""
    sentence = "Je kunt ook de jaren zestig, de jaren 70 of de jaren 90 vragen."
    errs = _errors("nl-NL", sentence, NL_VOCAB)
    assert any("cannot resolve" in e and "zestig" in e for e in errs), errs


def test_digit_miss_dead_ends():
    """A digit-shaped decade the vocabulary does not own ('the 40s') fails
    the same way; the still-resolvable sixties/nineties keep the sentence
    above the two-citation floor so only the dead-end error fires."""
    sentence = "You can also ask for the 40s, the sixties, or the nineties."
    errs = _errors("en-US", sentence, EN_VOCAB)
    assert any("cannot resolve" in e and "40" in e for e in errs), errs
    assert not any("stopped suggesting" in e for e in errs), errs


def test_stopped_suggesting():
    """A sentence that no longer names resolvable decades fails the
    two-citation floor."""
    sentence = "You can also ask for other decades."
    errs = _errors("en-US", sentence, EN_VOCAB)
    assert any("stopped suggesting" in e for e in errs), errs


# --- Review round: acceptance probes over the REAL vocabularies -------------
# The four cases above drive synthetic vocabularies; the drift escapes the
# review found live only reproduce against the real templates/*.yaml Decade
# types, so these load them through _decade_vocabulary (read-only, cached).

REAL_LOCALES = [
    "ar-SA", "de-DE", "en-AU", "en-CA", "en-GB", "en-IN", "en-US", "es-ES",
    "es-MX", "es-US", "fr-FR", "hi-IN", "it-IT", "ja-JP", "nl-NL", "pt-BR",
]
REAL_VOCABS: dict[str, list[str]] = {}
for _loc in REAL_LOCALES:
    _phrases, _reason, _malformed = vim._decade_vocabulary(_loc)
    assert _reason is None and not _malformed, (_loc, _reason, _malformed)
    REAL_VOCABS[_loc] = _phrases
REAL_CROSS_PHRASES, REAL_CROSS_WORDS = _decade_cross_locale_sets(REAL_VOCABS)


def _real_errors(locale: str, sentence: str) -> list[str]:
    return _decade_citation_errors(
        locale, sentence, REAL_VOCABS[locale], REAL_CROSS_PHRASES, REAL_CROSS_WORDS
    )


def test_anchor_rejects_embedded_digit_run():
    """FIX 1: 'the 2050s' must not count as resolvable on the real en-US
    vocabulary ('50s' embedded in '2050s' is not a token-boundary match);
    the dead-end error fires on the digit arm instead."""
    sentence = "You can also ask for the 2050s, the sixties, or the nineties."
    errs = _real_errors("en-US", sentence)
    assert any("cannot resolve" in e and "2050s" in e for e in errs), errs
    assert not any("stopped suggesting" in e for e in errs), errs


def test_anchor_rejects_hyphen_continuation():
    """FIX 1: 'les années soixante-neuf' must not count as resolvable on the
    real fr-FR vocabulary ('soixante' embedded in 'soixante-neuf' is a
    hyphen continuation, not a boundary); the dead-end error still fires via
    the cross-locale word 'soixante'."""
    sentence = (
        "Vous pouvez aussi demander les années soixante-neuf, "
        "les années soixante ou les années quatre-vingt-dix."
    )
    errs = _real_errors("fr-FR", sentence)
    assert any("cannot resolve" in e and "soixante-neuf" in e for e in errs), errs
    assert not any("stopped suggesting" in e for e in errs), errs


def test_hint_table_catches_unknown_decade_word_en():
    """FIX 2: 'the forties' carries no digit, no cross-locale phrase, and no
    cross-word (no shipped Decade type owns a 20s/30s/40s entry); the
    per-language hint table is the only signal and must make it an ERROR."""
    sentence = "You can also ask for the forties, the sixties, or the nineties."
    errs = _real_errors("en-US", sentence)
    assert any("cannot resolve" in e and "forties" in e for e in errs), errs


def test_hint_table_catches_unknown_decade_word_fr():
    """FIX 2: 'les années quarante' on the real fr-FR vocabulary must ERROR
    through the hint table's 'quarante'."""
    sentence = (
        "Vous pouvez aussi demander les années quarante, "
        "les années soixante ou les années quatre-vingt-dix."
    )
    errs = _real_errors("fr-FR", sentence)
    assert any("cannot resolve" in e and "quarante" in e for e in errs), errs


def test_real_sentences_still_pass_under_anchor():
    """FIX 1 regression bound: every committed DecadeSuggestions sentence
    resolves clean under boundary-anchored matching, ja-JP's spaceless
    '90年代など...' tail included (the CJK neighbor rule)."""
    for locale in REAL_LOCALES:
        sentence = json.loads((LOCALE_DIR / f"{locale}.json").read_text(
            encoding="utf-8"))["DecadeSuggestions"]
        assert _real_errors(locale, sentence) == [], locale


# --- Review round FIX 3: scalar synonyms are reported, never iterated -------


def test_scalar_synonyms_reported_not_neutered(monkeypatch):
    """A scalar synonyms passes through build_type_value verbatim; the
    guard must report it as a malformed entry instead of iterating its
    characters, which once manufactured single-letter phrases that
    anchor-matched almost anything (the neutered all-clear)."""
    synthetic = {
        "types": {
            "Decade": {
                "values": [
                    {"id": "60s", "value": "jaren 60", "synonyms": "zestiger jaren"},
                    {"id": "70s", "value": "jaren 70", "synonyms": ["zeventiger jaren"]},
                ]
            }
        }
    }
    monkeypatch.setitem(vim._TEMPLATE_CONFIG_CACHE, "nl-NL", (synthetic, None))
    phrases, reason, malformed = vim._decade_vocabulary("nl-NL")
    assert reason is None, reason
    assert phrases == ["jaren 60", "jaren 70", "zeventiger jaren"], phrases
    assert len(malformed) == 1, malformed
    assert "malformed synonyms" in malformed[0] and "str" in malformed[0]
    assert "zestiger jaren" in malformed[0]


# --- Review round FIX 4: the loader's reason carries the failure detail ------


def test_template_config_unparseable_reason_has_line_detail(tmp_path, monkeypatch):
    templates = tmp_path / "templates"
    templates.mkdir()
    (templates / "zz-ZZ.yaml").write_text("types:\n  Decade: [oops\n", encoding="utf-8")
    monkeypatch.setattr(vim, "MODELS_DIR", tmp_path)
    config, reason = vim._template_config("zz-ZZ")
    assert config is None
    assert reason is not None and reason.startswith("unparseable YAML:"), reason
    assert "line" in reason, reason  # the parser's position detail survives


def test_template_config_missing_and_empty_reasons(tmp_path, monkeypatch):
    monkeypatch.setattr(vim, "MODELS_DIR", tmp_path)
    assert vim._template_config("xx-XX") == (None, "no template file")
    templates = tmp_path / "templates"
    templates.mkdir()
    (templates / "yy-YY.yaml").write_text("", encoding="utf-8")
    assert vim._template_config("yy-YY") == (None, "empty YAML document")


def test_decade_vocabulary_reuses_loader_reason(tmp_path, monkeypatch):
    templates = tmp_path / "templates"
    templates.mkdir()
    (templates / "nl-NL.yaml").write_text("types: [oops\n", encoding="utf-8")
    # evict the warm real-template cache entry so the loader repopulates it
    # against the patched MODELS_DIR (monkeypatch restores it on teardown)
    monkeypatch.delitem(vim._TEMPLATE_CONFIG_CACHE, "nl-NL", raising=False)
    monkeypatch.setattr(vim, "MODELS_DIR", tmp_path)
    phrases, reason, malformed = vim._decade_vocabulary("nl-NL")
    assert phrases == [] and malformed == []
    assert reason is not None and "unparseable YAML:" in reason, reason
    assert "vocabulary cannot be read" in reason, reason


# --- Review round FIX 5: _it_markers rides the shared cached parse ----------


def test_it_markers_derived_through_shared_loader():
    """The real it-IT template's infinitive vocabulary reaches the marker
    list through _template_config: 'pleiare ' is derived from the
    vocabulary's 'Di pleiare' and appears in NO fallback list, so its
    presence proves the derivation ran (and ran through the loader)."""
    markers = WRAPPER_MARKERS["it"]
    assert "di riprodu" in markers
    assert "pleiare " in markers, markers
    assert "riprodurre " in markers and "aggiungere " in markers


def test_it_markers_loud_degrade_on_broken_template(monkeypatch, capsys):
    """A template the loader cannot parse keeps the loud-degrade shape: the
    WARNING quotes the loader's reason and the hand fallback list answers."""
    monkeypatch.setitem(vim._TEMPLATE_CONFIG_CACHE, "it-IT", (None, "unparseable YAML: boom"))
    markers = vim._it_markers()
    out = capsys.readouterr().out
    assert "WARNING: could not derive it markers" in out, out
    assert "unparseable YAML: boom" in out, out
    assert "riprodurre " in markers and "aggiungere " in markers, markers
    assert "pleiare " not in markers  # derived-only verbs are gone in the fallback
