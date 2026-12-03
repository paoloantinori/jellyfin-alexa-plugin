---
id: JF-1004
title: >-
  Release workflow duplicate-run race: late tag trigger re-uploads zips
  (invalidating checksums) then dies on the non-FF manifest push; needs
  concurrency guard + FF-tolerant manifest push
status: Done
assignee: []
created_date: '2026-12-02 21:53'
updated_date: '2026-12-02 22:29'
labels:
  - ci
  - release
dependencies: []
references:
  - 1.4.0.0
priority: high
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from the 1.4.0.0 release incident (2026-12-02, live): the release workflow has a duplicate-run race with a destructive tail. Sequence: the tag push did not trigger the workflow immediately (race with the same-instant main push); a manual workflow_dispatch on the tag ref completed the whole release INCLUDING the manifest commit to main; then the ORIGINAL tag-push trigger fired ~4 minutes later and ran the FULL pipeline again: it RE-UPLOADED both zips (non-deterministic timestamps = NEW MD5s, silently invalidating the checksums the first run's manifest commit recorded), re-rendered the release body (appending the auto changelog line over the curated notes), and only THEN failed at its manifest push (non-fast-forward: its checkout is the TAG commit, whose history does not include the first run's manifest commit). Net user-facing damage: the catalog would reject the download on checksum mismatch; required a manual hotfix (checksums recomputed from the live downloadable zips, notes re-applied; commit c40e851a).
STRUCTURAL FIXES to weigh (the workflow should be self-healing against both shapes):
1. The manifest push must handle non-fast-forward: pull --rebase (or fetch + reset to origin/main, re-apply the version entries) before push, so a late or duplicate run UPDATES main instead of dying after the destructive re-upload.
2. The asset upload should be idempotent-ordered: EITHER make add_release_to_manifest.py run BEFORE the asset upload (checksum computed, then upload, then commit with retry), OR make the release step skip upload when the release already exists with the same tag (softprops overwrites by default), OR add a concurrency group (concurrency: group: release-${{ github.ref }}, cancel-in-progress: true) so a late duplicate run is CANCELLED instead of re-running the pipeline.
3. The runbook note: when a tag push does not trigger the workflow within ~1 minute, the dispatch is the recovery, but the ORIGINAL trigger may still fire late; the concurrency group is the only guard that makes the combination safe.
Related incident data: the run ids (dispatched 46946368447 success; late original 46947316607 failure), the asset re-upload timestamps 19:11:18Z vs the first upload ~19:03Z.
<!-- SECTION:DESCRIPTION:END -->

## Definition of Done
<!-- DOD:BEGIN -->
- [ ] #1 dotnet build passes with 0 errors
- [ ] #2 dotnet test passes
- [ ] #3 No new compiler warnings introduced
- [ ] #4 Session attributes use proper DTOs not raw ValueTuples for serialization
- [ ] #5 HttpClient instances are not shared across calls that modify BaseAddress
- [ ] #6 NLU test fixtures updated if interaction model changed
- [ ] #7 E2E test added for new intent or handler logic
- [ ] #8 Locale response strings added to all 17 locales
- [ ] #9 /simplify passed (no blocking cleanups remaining)
- [ ] #10 /code-review high passed (no blocking findings remaining or findings applied/tracked)
<!-- DOD:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Implementation landed 2026-12-02 on worktree branch jf-1004-release-race (commit d34931c9, local only, NOT pushed; file .github/workflows/release-build.yml, +89 lines, no other file touched, add_release_to_manifest.py unchanged). Three layers: (1) workflow-level concurrency group release-${{ github.ref }} with cancel-in-progress true; (2) a tag-only guard step (id release_check, gh release view --json assets, continue-on-error handled inside the script via || true) that sets release_complete=true when BOTH assets exist, gating every build-side step (Setup .NET through Create github release) with != 'true', plus a == 'true' gated download step (gh release download with the two exact patterns and --clobber into the workspace root) so the manifest reconciliation computes checksums from the EXISTING downloadable assets; setup-python and pip install pyyaml are deliberately UNCONDITIONAL because the reconciliation needs python+yaml on the skip path; (3) the commit step now fetches origin main, saves manifest.json to /tmp, discards the local mod (git checkout -- manifest.json; required, otherwise git refuses the branch switch), re-branches release-manifest-update off origin/main, restores, and carries a git diff --cached --quiet no-op guard (staged form; plain 'git diff --quiet' after 'git add' would always be quiet and make the guard dead). Verification run and read: yaml.safe_load OK; structural walk asserting exact skip-condition coverage, unchanged bodies for every pre-existing step (commit step is the one intentional rewrite), original order preserved, manifest script untouched; bash -n on all run blocks; shellcheck -s bash clean on the three new scripts; guard matcher tested against the LIVE 1.4.0.0 asset list (gh release view: AlexaSkill_1.4.0.0.zip + AlexaSkill_1.4.0.0.net10.zip) plus single-asset/no-release/other-version negatives; layer 3 proven in a scratch bare-remote repo (old body dies non-FF exactly as in the incident, new body fast-forwards main, identity rerun exits 0 with no commit). RESIDUAL: the script rewrites the version entries with a fresh datetime.now() timestamp, so a true late-duplicate lands a semantically null manifest commit (same checksums, new timestamps) instead of the no-op; the diff-quiet guard fires only on exact content identity. KNOWN LIMIT, live validation: there is no local runner for the tag-push/dispatch path; the first real exercise of all three layers is the NEXT release (watch for one run per ref, skip+reconcile on any duplicate, and a fast-forward manifest push).
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Delivered the three-layer fix for the release duplicate-run race (the 1.4.0.0 incident): (1) a concurrency group per ref with cancel-in-progress (the simultaneous shape); (2) a release_check step that, on tag refs, detects an already-complete release and gates every build-side step off (the late duplicate SKIPS build/test/zips/re-upload entirely and converges on manifest reconciliation, computing checksums from the DOWNLOADED live assets so the recorded MD5s always match what is downloadable); (3) the manifest work re-branches to live main BEFORE the script runs (the FF-tolerant push; a duplicate UPDATES main instead of dying non-fast-forward after the destructive re-upload), with a staged-diff no-op guard for the identity rerun. Simplify round applied: the ten skip conditions collapse to ONE YAML anchor, and the /tmp save/restore dance is deleted by the reorder (the script mutates main's manifest in place). Rounds: implementation d34931c9 (worker), simplify 896b5486. Pushed through 896b5486, YAML parser + structural walk verified in-transcript, worker's bare-remote simulation reproduced the incident and proved the new push fast-forwards. LIVE VALIDATION IS THE NEXT RELEASE: one run per ref, skip+reconcile on any duplicate, fast-forward manifest push. Known benign residual: a true late duplicate lands a semantically null manifest commit (fresh timestamps, identical checksums/order) rather than a no-op. gate-exempt: DoD dotnet/test items (CI workflow YAML only).
<!-- SECTION:FINAL_SUMMARY:END -->
