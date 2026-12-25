"""Unit tests for SmapiClient.parse_profile_nlu_result's considered capture
(JF-968): fixture-based, no SMAPI, no live Jellyfin. The suite parser must
return the full consideredIntents hypotheses through the ONE extractor
(smapi_client.considered_hypotheses at module level; smapi_ops re-exports
it on its existing import), not grow a second parser.

Placed here (not tests/integration/) because that directory's conftest has
an autouse jellyfin_client fixture every test must satisfy; these tests are
pure-parse and must run without any live service.
"""
import _paths
_paths.bootstrap()

import pytest
from smapi_client import (
    MalformedResponseError,
    SmapiClient,
    SmapiError,
    selected_hypothesis,
)


def _fixture_response():
    """Live probe shape (2026-11-25): top-level selectedIntent +
    consideredIntents + sessionEnded; full Intent objects, no score."""
    return {
        "selectedIntent": {
            "name": "PlaySongIntent",
            "slots": {"song": {"name": "song", "value": "la canzone x"}},
        },
        "consideredIntents": [
            {"name": "PlayAlbumIntent",
             "slots": {"album": {"value": "x",
                                 "resolutions": {"resolutionsPerAuthority": [
                                     {"authority": "amzn1.er-authority..Album",
                                      "status": {"code": "ER_SUCCESS_MATCH"},
                                      "values": [{"value": {"name": "Album X",
                                                            "id": "A1"}}]}]}}}},
            {"name": "FallbackIntent"},
        ],
        "sessionEnded": False,
    }


def test_parse_success_returns_considered_hypotheses():
    result = SmapiClient.parse_profile_nlu_result(_fixture_response())
    assert result["intent"] == "PlaySongIntent"
    # the selected hypothesis (PlaySongIntent, absent from the considered
    # list) rides at the tail per the JF-1022 capture fix.
    assert result["considered"] == [
        {"intent": "PlayAlbumIntent",
         "slots": {"album": "x"},
         "er": {"album": [{"authority": "amzn1.er-authority..Album",
                           "code": "ER_SUCCESS_MATCH", "canonical": "Album X"}]}},
        {"intent": "FallbackIntent", "slots": {}, "er": {}},
        {"intent": "PlaySongIntent", "slots": {"song": "la canzone x"}, "er": {}},
    ]


def test_parse_no_selection_raises_with_considered_names():
    response = {"selectedIntent": None,
                "consideredIntents": [{"name": "IntentForDifferentSkill"},
                                      {"name": "FallbackIntent"}]}
    with pytest.raises(SmapiError, match="No selectedIntent; considered"):
        SmapiClient.parse_profile_nlu_result(response)


def test_parse_no_selection_no_considered():
    with pytest.raises(SmapiError,
                       match="No selectedIntent or consideredIntents"):
        SmapiClient.parse_profile_nlu_result({"selectedIntent": None})


def test_parse_confident_selection_empty_considered():
    """Confident selections often carry an EMPTY consideredIntents; the
    considered key must still be present, and the empty case must not be
    confused with the no-selection error branch. JF-1022: the SELECTED
    hypothesis is appended (the only place the ER records live), so the
    capture is no longer empty for this shape."""
    response = {"selectedIntent": {"name": "FindSongIntent", "slots": {}},
                "consideredIntents": []}
    result = SmapiClient.parse_profile_nlu_result(response)
    assert result["intent"] == "FindSongIntent"
    assert result["considered"] == [{"intent": "FindSongIntent",
                                     "slots": {}, "er": {}}]


def test_parse_confident_selection_not_duplicated_when_considered_names_it():
    """The append is only for the MISSING selected intent: a considered list
    that already names it stays exactly as received (the JF-968 multi-entry
    shape is never padded with a copy)."""
    authority = {"authority": "amzn1.er-authority..Album",
                 "status": {"code": "ER_SUCCESS_MATCH"},
                 "values": [{"value": {"name": "Album X", "id": "A1"}}]}
    slot = {"value": "x", "resolutions": {"resolutionsPerAuthority": [authority]}}
    response = {"selectedIntent": {"name": "PlayAlbumIntent",
                                   "slots": {"album": slot}},
                "consideredIntents": [{"name": "PlayAlbumIntent",
                                       "slots": {"album": slot}}]}
    result = SmapiClient.parse_profile_nlu_result(response)
    assert result["considered"] == [
        {"intent": "PlayAlbumIntent", "slots": {"album": "x"},
         "er": {"album": [{"authority": "amzn1.er-authority..Album",
                           "code": "ER_SUCCESS_MATCH", "canonical": "Album X"}]}},
    ]


# --- JF-936: null-shape hardening (one malformed response, one row) ---

def test_parse_null_selected_intent_slots_degrades_to_empty():
    """A selectedIntent with "slots": null keeps its intent with empty slots
    instead of crashing the caller's battery."""
    result = SmapiClient.parse_profile_nlu_result(
        {"selectedIntent": {"name": "PlaySongIntent", "slots": None}})
    assert result["intent"] == "PlaySongIntent"
    assert result["slots"] == {}


def test_parse_non_dict_selected_intent_is_malformed_error():
    """A truthy NON-dict selectedIntent raised AttributeError (aborting the
    lab battery); it now raises the DISTINCT MalformedResponseError (not a
    SmapiError: the battery runner overloads that as NO_SELECTION, and an
    unmarked degrade would read as an NLU-selection regression in triage)
    so the runner maps it to a marked ERROR row."""
    with pytest.raises(MalformedResponseError, match="not a dict: str"):
        SmapiClient.parse_profile_nlu_result(
            {"selectedIntent": "PlaySongIntent",
             "consideredIntents": [{"name": "FallbackIntent"}]})


def test_parse_nlu_result_null_slots_degrades_to_empty():
    """The simulate parser's None.items() pin: a considered intent whose
    slots key is null kept its name but raised AttributeError, which escaped
    the (KeyError, IndexError, TypeError) catch as a raw traceback."""
    response = {"result": {"alexaExecutionInfo": {
        "consideredIntents": [{"name": "PlaySongIntent", "slots": None}]}}}
    result = SmapiClient.parse_nlu_result(response)
    assert result["intent"] == "PlaySongIntent"
    assert result["slots"] == {}


def test_parse_nlu_result_non_dict_intent_converts_to_smapi_error():
    """AttributeError joined the unexpected-structure catch: a non-dict
    considered intent now refuses as SmapiError instead of tracing."""
    response = {"result": {"alexaExecutionInfo": {"consideredIntents": ["junk"]}}}
    with pytest.raises(SmapiError, match="Unexpected SMAPI response structure"):
        SmapiClient.parse_nlu_result(response)


# --- JF-1022: the SELECTED hypothesis (the canary's second ER source) ---

def _confident_selection_response():
    """The live-proven 2026-12-25 shape (the JF-1022 canary
    characterization): a confident selection whose ER records live ONLY in
    the selected intent's slots, consideredIntents empty."""
    authority = {"authority": "amzn1.er-authority..AlbumName",
                 "status": {"code": "ER_SUCCESS_MATCH"},
                 "values": [{"value": {"name": "Abandoned Shopping Trolley Hotline",
                                       "id": "jellyfin_album_x"}}]}
    slot = {"value": "abandoned shopping trolley hotline",
            "resolutions": {"resolutionsPerAuthority": [authority]}}
    return {"selectedIntent": {"name": "PlayAlbumIntent",
                               "slots": {"album": slot}},
            "consideredIntents": []}


def test_selected_hypothesis_shapes_the_confident_selection():
    """One considered-hypotheses-shaped entry for the selected intent, so a
    consumer walking hypotheses can append it verbatim (the canary does)."""
    entry = selected_hypothesis(_confident_selection_response())
    assert entry == {
        "intent": "PlayAlbumIntent",
        "slots": {"album": "abandoned shopping trolley hotline"},
        "er": {"album": [{"authority": "amzn1.er-authority..AlbumName",
                          "code": "ER_SUCCESS_MATCH",
                          "canonical": "Abandoned Shopping Trolley Hotline"}]},
    }


def test_selected_hypothesis_none_on_no_selection():
    """A no-selection response (the JF-684 dead-catalog signature) has no
    selected source: None, never a fabricated entry."""
    assert selected_hypothesis({"selectedIntent": None}) is None
    assert selected_hypothesis({}) is None
    assert selected_hypothesis({"selectedIntent": {}}) is None


def test_selected_hypothesis_none_on_malformed_non_dict():
    """A truthy non-dict selectedIntent degrades to None here (this
    extractor never raises); parse_profile_nlu_result stays the layer that
    names that shape a MalformedResponseError."""
    assert selected_hypothesis({"selectedIntent": "PlayAlbumIntent"}) is None


def test_selected_hypothesis_guards_malformed_slots():
    """Null slots, a non-dict slot entry, and a slot without resolutions
    all degrade to empty fields instead of raising (the _entry_hypothesis
    guard, shared with the considered walk)."""
    entry = selected_hypothesis({
        "selectedIntent": {"name": "PlayAlbumIntent", "slots": {
            "album": "junk-not-a-dict",
            "musician": {"value": "x"},
        }}})
    assert entry == {"intent": "PlayAlbumIntent",
                     "slots": {"album": None, "musician": "x"},
                     "er": {}}
    entry = selected_hypothesis(
        {"selectedIntent": {"name": "PlayAlbumIntent", "slots": None}})
    assert entry == {"intent": "PlayAlbumIntent", "slots": {}, "er": {}}
