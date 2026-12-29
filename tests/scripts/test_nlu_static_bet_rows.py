"""JF-1030: the bet-row reason helper (matcher.bet_reason).

Every test builds its own synthetic effective model (the same shape
build_effective_model emits); no network, no SMAPI, no committed files.
The helper must name the expected intents, the catalog-backed types with
their in/out-of-vocabulary verdict, and the rivals a literal sample does
match.
"""

import sys
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
SCRIPTS_DIR = REPO / "scripts"
if str(SCRIPTS_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPTS_DIR))

from nlu_static import matcher  # noqa: E402
from nlu_static.effective_model import (  # noqa: E402
    EffectiveModel,
    IntentSpec,
    SlotSpec,
    SlotTypeVocab,
)


def _model() -> EffectiveModel:
    types = {
        "SeriesName": SlotTypeVocab(
            name="SeriesName", kind="CATALOG",
            entries=(("Breaking Bad", ()), ("Murderbot", ("mordbot",))),
        ),
        "JellyfinArtist": SlotTypeVocab(
            name="JellyfinArtist", kind="CATALOG",
            entries=(("Queen", ()),),
        ),
    }
    intents = [
        IntentSpec(
            name="PlayEpisodeIntent",
            samples=("metti la stagione {season_number} episodio {episode_number} di {series_name}",),
            slots=(SlotSpec("series_name", "SeriesName"),
                   SlotSpec("season_number", "AMAZON.NUMBER"),
                   SlotSpec("episode_number", "AMAZON.NUMBER")),
        ),
        IntentSpec(
            name="PlaySongIntent",
            samples=("metti {song}",),
            slots=(SlotSpec("song", "AMAZON.MusicRecording"),
                   SlotSpec("musician", "JellyfinArtist")),
        ),
    ]
    return EffectiveModel(locale="it-IT", intents=tuple(intents),
                          types=tuple(types[n] for n in sorted(types)),
                          source="committed", snapshot_types=(), notes=())


def test_bet_reason_names_out_of_vocabulary_type_and_rival():
    model = _model()
    text = matcher.bet_reason(
        "metti la stagione 1 episodio 3 di murderbot",
        "PlayEpisodeIntent", model)
    assert "no literal sample of PlayEpisodeIntent" in text
    # the synonym counts as in-vocabulary coverage
    assert "SeriesName" in text and "Murderbot" in text.replace("murderbot", "Murderbot")
    assert "rivals a literal sample matches:" in text
    # the rival rival list carries the bare-carrier rival the bet row loses to
    assert "PlaySongIntent 'metti {song}'" in text


def test_bet_reason_reports_out_of_vocabulary_when_no_value_occurs():
    model = _model()
    text = matcher.bet_reason("metti la stagione 1 episodio 3 di foo bar",
                              "PlayEpisodeIntent", model)
    assert "out-of-vocabulary" in text


def test_bet_reason_ignores_builtin_slot_types():
    model = _model()
    text = matcher.bet_reason("metti la stagione 1 episodio 3 di murderbot",
                              "PlayEpisodeIntent", model)
    # NUMERIC builtins are never catalog-backed: no line for them
    assert "AMAZON.NUMBER" not in text


def test_bet_reason_dedupes_shared_types_and_names_none_rival():
    model = _model()
    text = matcher.bet_reason("qualcosa di queen", "PlaySongIntent", model)
    assert text.count("JellyfinArtist") == 1
    assert "rivals a literal sample matches: none" in text
