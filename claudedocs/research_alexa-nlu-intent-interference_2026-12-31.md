# Research Report: Alexa NLU Intent Interference After Adding an Intent

**Date**: 2026-12-31
**Depth**: max
**Confidence**: MEDIUM for documented platform behavior; LOW for the specific mechanism behind the observed routing shift

## Executive Summary

No Amazon document, forum thread, or Amazon Science post describes the observed failure: a new intent with two real-word Italian samples and no slots shifts routing of unrelated victim intents, and the shift appears only when catalog-backed slot types are wired. No official source found that explains it. The closest documented model is that Alexa generalizes from sample utterances rather than matching them literally, so samples and slot values across intents compete for the same utterance space [4][16]. Amazon also states that its underlying Alexa language models change over time and that utterances not explicitly covered by samples can stop working [10]. That is the only official statement found that routing can drift without a skill change, and it does not tie drift to a specific build.

Points that matter most for the project:

- The documented FallbackIntent sensitivity setting (RECOMMENDED, LOW, MEDIUM, HIGH) is listed as available only for English and German [1][2]. Italian is not listed, so this knob may not exist for it-IT. Stack Overflow advice to set HIGH predates or ignores that restriction [16].
- Limits are 250 intents per skill, 350 slot types plus intents combined, 1.5 MB model size, and 140 characters per slot value or synonym [3]. The ~80-intent model is well under the intent cap; the size limit is unmeasured for this model.
- The NLU Evaluation Tool is listed as "no longer supported" and the Utterance Conflict Detection REST API was removed on May 17, 2023 [6]. The October 2025 best-practices page still tells developers to find utterance conflicts in the developer console [4], so the console check is the remaining documented conflict tool.
- The Utterance Profiler is the documented test instrument. It does not call the skill endpoint, and it does not test slot validation or the Dialog.ElicitSlot, Dialog.ConfirmSlot, and Dialog.ConfirmIntent directives [7]. Profiler results therefore reflect model routing only, which is what the observed shift concerns.
- Build determinism: no official source found.
- Catalog-backed slot types affecting intent selection: no official source found. The official schema documents only the CatalogValueSupplier fields [14]. Official material says slot values feed training and that too many values can reduce accuracy [8][9], which supports, but does not prove, the catalog-side hypothesis.

## Findings

### Q1. How adding an intent affects routing of other intents; capacity; samples per intent; FallbackIntent; catalog-backed slot types

**F1.1. Alexa generalizes from samples, so samples are hints, not literal patterns. (Confidence: HIGH that Amazon says this; LOW on the internal mechanism.)**
Amazon's best-practices page says recognition is not limited to the sample utterances and that "Alexa also attempts to generalize based on the samples you provide to interpret spoken phrases that differ in minor ways from the samples specified" [4]. Its certification guidance says the samples "give Alexa hints" [5]. A community answer on Stack Overflow reports that extra samples in one intent captured an unrelated phrase, and explains this as the model matching "similar utterances" [16]. A 2017 Voiceflow article, a community source and not an Amazon document, reports that whether a phrase matches depends on the word itself and on word count across all samples and slot sample words, and it calls the exact mechanism opaque [17]. The Voiceflow article is anecdotal, dated October 22, 2017, and predates the current model generation.

**F1.2. Shared words and duplicate samples across intents cause interference, and Amazon's guidance says to avoid them. (Confidence: MEDIUM.)**
Certification guidance names "duplicate sample utterances across custom intents" as a failure cause, with the same sample in two intents giving unpredictable routing [5]. The January 2020 Alexa blog says overlapping samples in different intents "can cause confusion regarding where to send that request," and that the same slot values appearing in two slots used the same way cause the same confusion. It recommends unique carrier phrases around slots [10]. Applied to the observed case: the two new Italian samples may share carrier words or word shapes with victim samples. That is an INFERRED explanation, not a confirmed one, and it does not explain why nonsense words do not reproduce the shift, since nonsense words would share fewer carriers.

**F1.3. Adding training content can reduce accuracy ("overtraining"). (Confidence: MEDIUM.)**
The October 2019 Alexa blog says "overtraining your NLU model with too many sample utterances and slot values can reduce accuracy" [8]. The same post presents the NLU Evaluation Tool as the way to find which utterances need to be added, so the warning is about adding content without testing it. This is the only official statement found that more training content can hurt other routing. It supports the catalog hypothesis only indirectly.

**F1.4. Underlying Alexa language models change, which can break uncovered utterances without any skill change. (Confidence: MEDIUM.)**
The January 2020 Alexa blog says: "changes to Alexa's language models later on may cause these utterances to stop working, unless they are explicitly covered in the skill's sample utterances" [10]. This is the closest official support for drift independent of the skill's own content. The blog does not describe build-to-build randomness, retraining cadence, or whether a rebuild of unchanged content changes routing. The shift observed in the project could therefore have an external cause, but no document establishes that.

**F1.5. Model capacity and per-locale size limits. (Confidence: HIGH for the published numbers; no capacity-vs-accuracy guidance found.)**
Official limits, from the interaction model page (last updated October 7, 2025): model size 1.5 MB; 250 intents per skill; 350 slot types and intents combined; 140 characters per slot value and per synonym [3]. No per-locale accuracy threshold, sample-count ceiling, or slot-value ceiling appears in the fetched official pages. The best-practices page says slot-value totals "depend on the overall size of your interaction model" and advises keeping the most likely values if the list must shrink [4]. The project's model is ~80 intents, well under the intent cap. Its size against the 1.5 MB limit was not measured in this run.

**F1.6. Samples per intent. (Confidence: MEDIUM for direction; no numeric target found.)**
Amazon says to include "as many variations of the phrases as you expect users to speak" and that "it is better to provide too many samples than to provide too few" [4]. The 2020 blog says to balance sample counts across intents, because an intent with many samples "may handle more than its fair share of user utterances" [10]. No numeric per-intent recommendation was found. The new intent's two samples are far below the blog's balance guidance, but the blog's concern is the opposite direction (a large intent absorbing others), which does not match the observed failure, where victims lose utterances.

**F1.7. FallbackIntent: out-of-domain model and sensitivity. (Confidence: HIGH on the documented text; MEDIUM on applicability to it-IT.)**
Amazon's built-in intents page, last updated December 22, 2026, says AMAZON.FallbackIntent "uses an out-of-domain model generated based on your interaction model" [1]. The sensitivity setting is `interactionModel.languageModel.modelConfiguration.fallbackIntentSensitivity.level`, with values RECOMMENDED (default, Amazon chooses), LOW, MEDIUM, and HIGH. Higher sensitivity captures more unsupported utterances [1]. The same page says: "For large number of utterances that route incorrectly, consider adjusting AMAZON.FallbackIntent sensitivity instead" [1]. The sensitivity setting "is available in the following locales: English (All), German (DE)" [1]. A November 2023 page says the same: "available for en-XX and de-DE" [2]. Italian is not listed in either. Inference: the sensitivity knob may be rejected or ignored for it-IT. This was not tested in this run.

The fallback extension mechanism does not help the observed case in its current form. Adding utterances to FallbackIntent routes those utterances to fallback, and the page says this "does not impact the statistical model it uses" [2]. The movie utterance already lands on fallback, so extending fallback would make a victim fall back more often, not less.

**F1.8. Catalog-backed slot types and intent selection. (Confidence: LOW; no official source found.)**
The official schema defines `types[].valueSupplier` with type `CatalogValueSupplier` and a `valueCatalog` object carrying `catalogId` and `version` [14]. The reference-based catalog blog describes scheduled updates that "update your live skill automatically" and rebuild the slot [13]. None of these pages says whether catalog values affect intent selection, and no official page was found that does. The December 2026 pages fetched (FallbackIntent, deprecated features) do not mention catalogs. The 2019 dynamic-entities post says slot values are training data: "If you leave your static language model empty, then there isn't much for Alexa to train against and you'll hear more error instances where nothing quite matches," and advises a "variety of slot values" with varied word lengths and only "one single word intent" [9]. That is official evidence that slot values enter training and that their word-length mix matters. Combined with F1.3, it makes a catalog-side effect plausible. The specific effect the project observes is therefore INFERRED, not documented.

**Forum and community sources.** The Stack Overflow thread [16] is the only forum thread found with direct relevance; a reddit search returned nothing usable. The Voiceflow article [17] is an older community analysis.

### Q2. Documented techniques for robust routing of specific utterances

**F2.1. Use the Utterance Profiler as the measurement instrument. (Confidence: HIGH.)**
The profiler lists the selected intent and "other considered intents," does not call an endpoint, and does not support slot validation or the Dialog.ElicitSlot, ConfirmSlot, and ConfirmIntent directives [7]. It is the supported way to see model routing before deployment [7][8].

**F2.2. Add samples to the victim intents, in their own carrier form. (Confidence: MEDIUM.)**
The certification guidance shows failures fixed by adding the exact phrasing that failed, for example adding "continue" and "do not continue" to the matching intent when a yes answer fell through [5]. The 2020 blog advises that if a skill's prompts or documented phrases must work, "make sure ... is covered in your sample utterances or slot values so that it will work consistently" [10]. The fix is to add the failing victim phrases as victim samples, then re-run the profiler.

**F2.3. Remove shared carriers and duplicate samples between the new intent and the victims. (Confidence: MEDIUM.)**
Supported by [5] and [10] (F1.2). Test it by editing the new intent's two samples to use a carrier unique to that intent, then re-profile the victim set.

**F2.4. Run the console's utterance conflict check for it-IT. (Confidence: MEDIUM that the console feature exists; LOW on its current scope.)**
The best-practices page says to "use the developer console to find these utterance conflicts" and links the conflict page, which now redirects to the testing page [4][6]. The REST API is removed [6]. The 2019 post says conflict detection "is automatically run on each model build" [8]; that claim is from 2019 and was not confirmed for the current console.

**F2.5. Vary the word lengths of slot values, and keep the static model populated. (Confidence: MEDIUM.)**
From the dynamic-entities post: vary value lengths (one, two, three words); keep the static language model populated so Alexa has something to train against; define a variety of values [9]. The best-practices page says to distribute values proportionally across word counts [4].

**F2.6. Trim low-value catalog values and samples. (Confidence: MEDIUM.)**
From F1.3 [8]. Test by removing a fraction of catalog values, rebuilding, and re-profiling the victim set.

**F2.7. FallbackIntent sensitivity. (Confidence: LOW for it-IT.)**
Documented for en and de only [1][2]. If the field is accepted for it-IT, it is the documented lever for "out-of-domain requests routed to custom intents." It cannot repair a victim that is routed to fallback, because the movie case already reaches fallback [1].

**F2.8. Intent History to map live misroutes. (Confidence: MEDIUM.)**
The 2019 post describes the Intent History page's unresolved and resolved utterance tabs, and says an utterance that fell to fallback can be mapped to a custom intent from that page [8]. This needs live traffic and does not address the profiler-measured shift.

**F2.9. Not verified in this run.** Entity resolution and synonyms (the entity-resolution page fetched as a 454-byte stub), AMAZON.SearchQuery trade-offs, dialog management, and intent confirmation were not verified with a fetched official page. No claim about them is made here.

### Q3. Limits, and splitting into multiple skills

**F3.1. Hard limits. (Confidence: HIGH.)** 250 intents; 350 slot types plus intents; 1.5 MB model; 140 characters per slot value and synonym [3].

**F3.2. Splitting into multiple skills. (Confidence: LOW; no official guidance found.)** Searches returned no Amazon guidance on splitting a large interaction model across skills versus fewer generic intents. The only relevant official guidance is to balance samples across intents [10] and to keep slot and intent carriers distinct [10].

### Q4. Determinism of the NLU build

**F4.1. No official source found.** No Amazon page states whether a rebuild of identical content yields the same routing or build eTag. The only official signals are that Alexa's underlying models change over time [10] and that catalog versions can be rebuilt and redeployed automatically [13]. Whether a rebuild of unchanged content is deterministic is therefore an open question. It can be answered empirically: rebuild unchanged content, compare the build status, and run the same fixed utterance set through the profiler.

## Actionable Techniques, Ranked by Evidence Strength

Ranking reflects how strongly the source supports the technique, not expected payoff. For the victim-intent problem, try them in this order.

1. **Add the failing victim utterances as samples on the victim intents, in their own carrier form, and re-profile.** Sources: [4], [5], [10]. Evidence: MEDIUM-HIGH, the strongest official guidance for this symptom. Expect it to fix the named utterances; it does not explain why the shift occurs.
2. **Make the new intent's samples lexically distinct from victims (no shared carriers or duplicate samples).** Sources: [5], [10]. Evidence: MEDIUM. Tests the lexical-interference hypothesis directly; the project's nonsense-word result is consistent with it.
3. **Run the console conflict check for it-IT and resolve every hit.** Sources: [4], [6], [8]. Evidence: MEDIUM for the console feature; LOW for its current scope.
4. **Vary and balance the word lengths of catalog-backed slot values, and check the catalog's effect with an A/B profiler run (catalog wired versus unwired, everything else equal).** Sources: [9], [10], [8]. Evidence: MEDIUM for the principle; the catalog effect itself is INFERRED.
5. **Trim low-value catalog values and samples, then re-profile.** Sources: [8], [4]. Evidence: MEDIUM. Risk: removing values can lower recall for real catalog content.
6. **Test whether the determinism question has a build-level answer: rebuild unchanged content and compare profiler routing.** Sources: none official; [10] raises the possibility. Evidence: LOW, but cheap and it decides whether the shift is content-caused at all.
7. **Test FallbackIntent sensitivity on it-IT only if the setting is accepted by the model.** Sources: [1], [2]. Evidence: LOW for it-IT, because it is documented for en and de only. Does not fix victims that already route to fallback.
8. **Do not extend FallbackIntent with the failing utterances.** Sources: [1], [2]. Evidence: HIGH that this does not help; the movie utterance already reaches fallback, so extension would reinforce the wrong route.
9. **Splitting into multiple skills.** No official guidance found. Not recommended on the basis of this research.

## Confidence Assessment

**Confident (documented, cited):**
- Published limits: 250 intents; 350 slot types plus intents; 1.5 MB; 140 characters per slot value and synonym [3].
- FallbackIntent sensitivity exists, defaults to RECOMMENDED, and is documented for English and German only [1][2].
- Adding samples to FallbackIntent does not change its statistical model [2].
- The NLU Evaluation Tool is no longer supported, and the Utterance Conflict Detection REST API was removed May 17, 2023 [6].
- The Utterance Profiler does not call the endpoint and does not test slot validation or the Dialog directives [7].
- Alexa generalizes from samples and does not restrict recognition to them [4].

**Uncertain (documented in part, or inferred):**
- Whether catalog-backed slot values affect intent selection: INFERRED from [9] and [8]; no official statement.
- Whether the observed shift comes from lexical overlap: consistent with [5] and [10]; not tested.
- Whether a model rebuild is deterministic: unknown; no official source.
- Whether FallbackIntent sensitivity works for it-IT: unknown; documented for en and de only.
- Whether the console conflict check covers the current model: the 2019 blog's "automatically run on each build" claim is not confirmed for the current console [8].
- Model size against the 1.5 MB limit for this project: not measured.

**Could not verify:**
- Any official statement on splitting large models into multiple skills.
- Any official statement on determinism of builds or eTags.
- Any official statement on catalog-backed slot types and intent selection.
- Any official statement on re:Invent talks or Amazon Science papers on intent interference. An Amazon Science PDF cited by a search result returned HTTP 404 and was not used. The Amazon Science ASRU post [15] is the only Amazon Science source read; it concerns bootstrapping new intents from scarce data, not interference.
- Entity resolution, AMAZON.SearchQuery trade-offs, and dialog management (not fetched).

**Contradictions, flagged explicitly:**
1. **FallbackIntent sensitivity availability.** A 2021 Stack Overflow answer advises setting HIGH without a locale caveat [16]. The official pages (November 2023 and December 2026) limit the setting to English and German [1][2]. The official pages are preferred. Italian availability is unresolved.
2. **Testing tools status.** The October 2019 post presents the NLU Evaluation Tool and Utterance Conflict Detection as generally available tools [8]. The deprecated-features page says the NLU Evaluation Tool is no longer supported and the conflict REST API was removed in 2023 [6]. The October 2025 best-practices page still points to a console conflict check [4]. The console path's current scope is not confirmed.
3. **Automatic conflict checking.** The 2019 post says conflict detection runs "automatically on each model build" [8]. No current source confirms this.

**Dates of sources.** Each source is dated in the Sources list below; several official pages carry "last updated" dates (2023 to 2026), and some blog posts and the certification page are undated in the fetched copy and are marked so.

## Sources

Every URL below was fetched during this run with `crw scrape`, `crw search` (for discovery only), or WebFetch where noted.

1. [Standard built-in intents, Alexa Skills Kit (en-US)](https://developer.amazon.com/en-US/docs/alexa/custom-skills/standard-built-in-intents.html). Last updated December 22, 2026. FallbackIntent out-of-domain model, sensitivity levels, default RECOMMENDED, locale availability (English and German), extend-fallback guidance.
2. [Tips for Using Built-in Intents for Your Skill (en-IN)](https://developer.amazon.com/en-IN/docs/alexa/interaction-model-design/tips-for-using-built-in-intents-for-your-skill.html). Last updated November 28, 2023. Built-in intent exact-match rule; fallback extension does not impact the statistical model; sensitivity available for en-XX and de-DE; custom intents prioritized over built-ins; overlap avoidance.
3. [Create the Interaction Model for Your Skill (en-US)](https://developer.amazon.com/en-US/docs/alexa/custom-skills/create-the-interaction-model-for-your-skill.html). Last updated October 7, 2025. Interaction model limits (1.5 MB, 250 intents, 350 slot types plus intents, 140 characters).
4. [Best Practices for Sample Utterances and Custom Slot Type Values (en-US)](https://developer.amazon.com/en-US/docs/alexa/custom-skills/best-practices-for-sample-utterances-and-custom-slot-type-values.html). Last updated October 7, 2025. Generalization beyond samples, sample quantity guidance, slot value distribution, console conflict check.
5. [Troubleshooting Common Certification Failures (en-US)](https://developer.amazon.com/en-US/docs/alexa/custom-skills/troubleshooting-common-certification-failures.html). Undated in fetched copy. Duplicate samples across custom intents; sample quantity; built-in extension conflicts.
6. [Deprecated Features (en-US)](https://developer.amazon.com/en-US/docs/alexa/ask-overviews/deprecated-features.html). Last updated December 22, 2026. NLU Evaluation Tool no longer supported; Utterance Conflict Detection REST API removed May 17, 2023.
7. [Test Utterances and Improve Your Interaction Model (en-US)](https://developer.amazon.com/en-US/docs/alexa/custom-skills/test-utterances-and-improve-your-interaction-model.html). Last updated October 30, 2025. Utterance Profiler behavior and limits.
8. [Build, Test, and Tune Your Skills with Three New Tools, Alexa Blog](https://developer.amazon.com/en-US/blogs/alexa/post/a5b37f34-83c8-4274-b576-073a21dfdb7a/build-test-and-tune-your-skills-with-three-new-tools). Dated October 9, 2019. NLU Evaluation Tool and conflict detection (historical), overtraining warning, intent history mapping.
9. [Build a Strong Language Model to Get the Most Out of Dynamic Entities, Alexa Blog](https://developer.amazon.com/en-US/blogs/alexa/post/6e4350d9-cbae-4279-8c64-813a9e4522af/build-a-strong-language-model-to-get-the-most-out-of-dynamic-entities). Dated June 11, 2019. Static model population, slot value variety and word lengths, one-word intent caution.
10. [Improving Natural Language Understanding Accuracy of Your Alexa Skills, Alexa Blog](https://developer.amazon.com/en-IN/blogs/alexa/alexa-skills-kit/2020/01/improving-nlu-accuracy-of-alexa-skills). Dated January 16, 2020. Model changes can break uncovered utterances; balance samples across intents; avoid overlapping samples; relevant slot values.
11. [Use the Intent Confidence Dashboard to Improve Skill Accuracy, Alexa Blog](https://developer.amazon.com/en-US/blogs/alexa/alexa-skills-kit/2020/04/use-the-intent-confidence-dashboard-to-improve-skill-accuracy). Dated April 2, 2020. Intent confidence analytics; NLU accuracy guidance consistent with [10].
12. [5 Ways to Build a Better Interaction Model for Your Alexa Skill, Alexa Blog](https://developer.amazon.com/en-US/blogs/alexa/post/9eb73b87-15ad-47c7-92d8-f3c3e5d058fd/5-ways-to-build-a-better-interaction-model-for-your-alexa-skill-and-improve-customer-engagemen). Undated in fetched copy. Intent confusion from overlapping samples, including built-in extension overlap.
13. [Automatically Update and Publish Your Skill's Slot Values with the Reference-Based Catalog Management API, Alexa Blog](https://developer.amazon.com/en-US/blogs/alexa/alexa-skills-kit/2020/09/automatic-updates-for-reference-based-catalogs). Dated September 16, 2020. Scheduled catalog updates that rebuild the slot and update the live skill.
14. [Interaction Model Schemas v0 (en-IN)](https://developer.amazon.com/en-IN/docs/alexa/smapi/interaction-model-schema-v0.html). Last updated August 8, 2024. CatalogValueSupplier type and valueCatalog fields.
15. [Alexa's ASRU papers concentrate on extracting high-value training data, Amazon Science](https://www.amazon.science/blog/alexas-asru-papers-concentrate-on-extracting-high-value-training-data). Dated December 11, 2019. Bootstrapping new intents from scarce intent-specific data via self-training; not about interference.
16. [Stack Overflow: Why are my sentences returning my intent even though they are not in the utterance list?](https://stackoverflow.com/questions/67509930/why-are-my-sentences-returning-my-intent-even-tough-they-are-not-in-the-utteranc). Asked May 12, 2021; last activity May 25, 2021. Community answer: ML generalization across similar utterances; advice to extend fallback or set sensitivity HIGH (predates the locale restriction in [1][2]).
17. [How Utterances and Slot Samples Affect Intent-Matching in Alexa Skills, Voiceflow on Medium](https://medium.com/voiceflow/how-utterances-slot-samples-affect-intent-matching-in-alexa-skills-dcb9b5f7a9ae). Dated October 22, 2017. Community analysis of word choice and word count effects; anecdotal, opaque mechanism.
18. [alexa/ask-cli issue 180: Find Utterance Conflicts in our Model](https://github.com/alexa/ask-cli/issues/180). Opened May 10, 2020. Shows the `ask smapi get-conflicts` command that existed before the REST API removal.

URLs attempted but not usable: the Amazon Science PDF "Improving Natural Language Understanding Accuracy by Pre-Adapting to Live Traffic" (HTTP 404 via WebFetch and empty via crw); the guessed reference-based catalog management URL (404); the entity-resolution synonyms page (454-byte stub); the Amazon skill-builder-limits page (pointer only).
