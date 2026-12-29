"""The real-utterance matcher and the fixture-row classification (JF-954.4).

``match_intents`` asks "for which intents does at least one sample have a
reading that covers this real utterance"; ``classify_fixture_row`` turns
that answer into the UNCONTESTED / CONTESTED / NO_SAMPLE_MATCH triage
classes the JF-954.6 report consumes. Both are pure functions of their
inputs; matching uses the UTTERANCE mode rule table of
``patterns.matches``, where NUMERIC and STRUCTURED deliberately
over-approximate, so a hit means "a reading exists", not "Amazon will
choose it".
"""

from __future__ import annotations

from nlu_static import patterns
from nlu_static.effective_model import EffectiveModel, is_catalog_type
from nlu_static.normalize import contains_contiguous, tokenize


class PreparedMatcher:
    """A model compiled once for many utterance matches (the CLI batch path).

    ``match_intents`` and ``classify_fixture_row`` accept one so a
    classify-fixtures run compiles the model a single time instead of
    once per row; passing None recompiles per call.
    """

    __slots__ = ("compiled", "entry_tokens")

    def __init__(self, effective_model: EffectiveModel) -> None:
        self.compiled, _unclassified = patterns.compile_model_patterns(effective_model)
        self.entry_tokens = patterns.closed_entry_tokens(effective_model)


def _match_utterance_tokens(witness: tuple, prepared: PreparedMatcher) -> dict[str, dict]:
    """The per-intent best hits over one tokenized utterance."""
    best: dict[str, dict] = {}
    for c in prepared.compiled:
        if not patterns.matches(c, witness, prepared.entry_tokens, mode=patterns.UtteranceMode):
            continue
        current = best.get(c.intent)
        if current is None or c.specificity > current["specificity"]:
            best[c.intent] = {
                "intent": c.intent,
                "sample": c.sample,
                "specificity": c.specificity,
            }
    return best


def match_intents(
    utterance: str,
    effective_model: EffectiveModel,
    prepared: PreparedMatcher | None = None,
) -> list[dict]:
    """Match a real utterance against every sample pattern of the model.

    Returns one hit per intent that has at least one matching sample: the
    sample with the highest specificity (the number of literal tokens in
    the sample; ties keep the model's sample order), each hit carrying
    ``intent``, ``sample`` and ``specificity``. The list is sorted by
    specificity descending, then intent name.
    """
    tokens = tokenize(utterance)
    if not tokens:
        return []
    # witness items for a real utterance: plain literal tokens
    witness = tuple(("lit", token) for token in tokens)
    if prepared is None:
        prepared = PreparedMatcher(effective_model)
    best = _match_utterance_tokens(witness, prepared)
    return sorted(best.values(), key=lambda hit: (-hit["specificity"], hit["intent"]))


def classify_fixture_row(
    row: dict,
    effective_model: EffectiveModel,
    prepared: PreparedMatcher | None = None,
) -> dict:
    """Classify one fixture row against the effective model.

    ``row`` carries ``utterance`` and ``expected_intent`` (an ``A|B``
    alternative list is accepted, as the fixture format defines). One of:

    - UNCONTESTED: only expected intents match;
    - CONTESTED: an expected intent matches and at least one other intent
      matches too; ``rivals`` lists the others and
      ``rival_at_least_as_specific`` is true when the best rival is at
      least as specific as the best expected hit;
    - NO_SAMPLE_MATCH: no expected intent has a matching sample; the row
      relies on trainer generalization or on vocabulary absent from the
      effective model; ``rivals`` lists everything that does match.
    """
    utterance = row.get("utterance", "")
    expected_raw = row.get("expected_intent", "")
    expected = {
        name.strip() for name in str(expected_raw).split("|") if name.strip()
    }
    hits = match_intents(utterance, effective_model, prepared)
    expected_hits = [hit for hit in hits if hit["intent"] in expected]
    rivals = [hit for hit in hits if hit["intent"] not in expected]
    if not expected_hits:
        classification = "NO_SAMPLE_MATCH"
        at_least_as_specific = False
    elif rivals:
        classification = "CONTESTED"
        best_expected = max(hit["specificity"] for hit in expected_hits)
        at_least_as_specific = any(
            hit["specificity"] >= best_expected for hit in rivals
        )
    else:
        classification = "UNCONTESTED"
        at_least_as_specific = False
    return {
        "classification": classification,
        "rivals": [dict(hit) for hit in rivals],
        "rival_at_least_as_specific": at_least_as_specific,
    }


def _contiguous(utterance_tokens: tuple[str, ...], entry_tokens: tuple[str, ...]) -> bool:
    """The shared contiguous-run test (normalize.contains_contiguous); kept
    as a one-line alias so bet_reason reads in token-tuple terms."""
    return contains_contiguous(utterance_tokens, entry_tokens)


def bet_reason(
    utterance: str,
    expected_intent: str,
    effective_model: EffectiveModel,
    prepared: PreparedMatcher | None = None,
) -> str:
    """The JF-1030 bet-row reason for one NO_SAMPLE_MATCH fixture row.

    Names (a) the expected intents the row relies on the trainer to select
    without a literal sample, (b) for every catalog-backed slot type those
    intents declare, whether any committed value of the type occurs in the
    utterance (in-vocabulary value) or none does (out-of-vocabulary: the
    trainer must generalize over a value the model has never seen), and
    (c) the rival intents a literal sample DOES match, which the bet row
    loses to whenever generalization fails. Pure text analysis; the caller
    (the lab compare's flip annotation) prints it verbatim.

    ``prepared`` is the same optional compiled matcher
    ``classify_fixture_row`` takes: a caller that classified first passes
    it so the model compiles once, not per row.

    Only meaningful for a row classified NO_SAMPLE_MATCH; the caller
    decides that with ``classify_fixture_row`` first.
    """
    expected = {
        name.strip() for name in str(expected_intent).split("|") if name.strip()
    }
    utterance_tokens = tuple(tokenize(utterance))
    intents = [i for i in effective_model.intents if i.name in expected]
    catalog_lines: list[str] = []
    seen_types: set[str] = set()
    for intent in intents:
        for slot in intent.slots:
            if not is_catalog_type(slot.type) or slot.type in seen_types:
                continue
            seen_types.add(slot.type)
            vocab = effective_model.type_vocab(slot.type)
            entries = vocab.entries if vocab is not None else []
            matched = [
                canonical
                for canonical, synonyms in entries
                if _contiguous(utterance_tokens, tuple(tokenize(canonical)))
                or any(
                    _contiguous(utterance_tokens, tuple(tokenize(syn)))
                    for syn in synonyms
                )
            ]
            if matched:
                # Longest first (a multi-token title hit is the informative
                # one; a generic single-noun seed value like SongTitle's
                # 'canzone' is technically in-vocabulary but says little).
                matched.sort(key=lambda value: (-len(tokenize(value)), value))
                shown = ", ".join(repr(v) for v in matched[:3])
                catalog_lines.append(
                    f"{slot.type}: committed value(s) occurring in the utterance: {shown}"
                )
            else:
                catalog_lines.append(
                    f"{slot.type}: NO committed value occurs in the utterance "
                    "(out-of-vocabulary)"
                )
    hits = match_intents(utterance, effective_model, prepared)
    rival_text = ", ".join(f"{h['intent']} {h['sample']!r}" for h in hits)
    parts = [
        "no literal sample of " + " or ".join(sorted(expected)),
    ]
    parts.extend(catalog_lines)
    parts.append("rivals a literal sample matches: " + (rival_text or "none"))
    return "; ".join(parts)
