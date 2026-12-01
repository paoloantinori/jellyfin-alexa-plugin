"""JF-996: the pytest harness for the Phase 13 DecadeSuggestions drift guard.

The broken-case battery that used to live in the validator's hidden
--selftest-decade-guard mode runs here instead: _decade_citation_errors is
the pure decision core, so every case is fixture-driven over synthetic
vocabularies (transcribed from the real Decade types' shape, already
normalized the way _decade_vocabulary emits them). No repo mutation, no
file I/O; the real tree stays covered by the validator's own Phase 13,
which the validate-models CI job blocks on.
"""
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))

from validate_interaction_models import (  # noqa: E402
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
