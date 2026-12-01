# Research Report: Does Alexa deliver the spoken transcript (or NLU hypotheses) to a custom skill on unmatched utterances?

**Date**: 2026-12-02
**Depth**: standard (official docs first, community/changelog corroboration)
**Confidence**: HIGH on points 1 and 2, MEDIUM on point 3 (a bounded negative claim)

## Executive Summary

A custom skill CANNOT today perform runtime interpretation of a phrase that matched no sample. The IntentRequest schema carries no raw-text field, AMAZON.FallbackIntent arrives with only the intent name (no transcript, no slots), and no newer mechanism exposes unmatched utterances or NLU alternatives to the skill endpoint. The JF-995 platform wall is CONFIRMED against current official docs: the free-text emulation must live in the two reachable arms already designed (greedy-slot intuition in-handler, plus the offline RVH mining loop).

## Findings

### 1. The IntentRequest JSON schema has no utterance field (HIGH)

The current official schema (developer.amazon.com, request-types-reference, IntentRequest properties) lists exactly: `requestId`, `timestamp`, `dialogState` (when a dialog model exists), `locale`, and the `intent` object. The intent object carries `name`, `confirmationStatus`, and `slots`. Verbatim: the slot `value` is "a string that represents the value the user spoke for the slot", meaning the user's words reach the skill ONLY when a slot captured them. There is no property for the raw utterance, no hypothesis list, and no considered-intent data on the request payload.

### 2. AMAZON.FallbackIntent carries no transcript (HIGH)

The built-in intent reference (standard-built-in-intents) states: "Provides a fallback for user utterances that do not match any of your skill's intents. Your AMAZON.FallbackIntent handler can give the user more details on what your skill does and how they can interact with it." The documented handler contract is GENERIC guidance (reorient the customer); the announcement post (ASK blog, 2018, still the reference shape) describes redirecting "to utterances that are mapped to an intent or provide additional information", with no mechanism named for knowing what was said. The FallbackIntent request is an IntentRequest whose intent has no slots by construction: the words never leave the NLU layer. This matches the codebase-grounded fact (our FallbackIntentHandler receives only the intent name).

### 3. No newer mechanism exposes unmatched utterances to skills (MEDIUM)

- Considered-intent data exists only in the TEST tooling (the simulator's probe output and the Utterance Profiler), never on the live request payload; the schema above is the live contract.
- The Alexa Voice History is a CUSTOMER-side surface (the app's activity review and the household's RVH export route), not a skill-accessible API.
- SMAPI metrics aggregate intent and invocation statistics; no raw-utterance report for a skill's vendor surfaced in the current docs or changelog searches.
- The negative claim is bounded by what the searches could cover: the changelog search surface was noisy, so a niche announcement could have been missed; confidence MEDIUM rather than HIGH. Nothing in the current official schema or built-in docs hints at any such feature.

## Consequence for JF-995

The runtime wall is confirmed current: the program commits to the two reachable arms as designed. (a) Greedy-slot intuition: the in-handler recovery chains over words that a WRONG template captured, extended data-driven by the JF-994 miss logging. (b) The offline coverage loop: mining the voice history for phrases that matched nothing (FallbackIntent with skillName empty) or were stolen, clustering recurring shapes, and turning them into model rows through the nlu-debug-protocol gates. The RVH dependency stays maintainer-side tooling only per the maintainer constraint.

## Sources

1. developer.amazon.com/en-US/docs/alexa/custom-skills/request-types-reference.html (IntentRequest and Intent object property tables; slot value semantics) - scraped 2026-12-02
2. developer.amazon.com/en-US/docs/alexa/custom-skills/standard-built-in-intents.html (AMAZON.FallbackIntent row, all-locale tables; the fallback section) - scraped 2026-12-02
3. developer.amazon.com/en-US/docs/alexa/custom-skills/request-and-response-json-reference.html (context/session envelope; the request types list) - scraped 2026-12-02
4. developer.amazon.com/en-US/blogs/alexa/alexa-skills-kit/2018/07/use-the-new-fallback-intent-to-respond-gracefully-to-unexpected-customer-requests (the FallbackIntent announcement; the reorient-to-mapped-utterances contract) - scraped 2026-12-02
