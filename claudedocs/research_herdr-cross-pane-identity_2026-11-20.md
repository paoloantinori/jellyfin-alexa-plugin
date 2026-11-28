# Research Report: herdr cross-pane identity and misdelivery-proof sibling addressing

**Date**: 2026-11-20
**Depth**: standard (local primary sources)
**Confidence**: HIGH (every rule quoted verbatim from our own fork's docs and generated skill)

## Executive Summary

herdr's own documentation already mandates the step our workstation protocol lacks: before sending input to a pane, INSPECT THE PANE ("A retained identity does not mean the agent is in the foreground; inspect the pane before sending input", skills/herdr/SKILL.md:57). An agent NAME is only an alias for the CURRENT OCCUPANT of a pane, names are unique only per-server (cross-machine collisions are documented), and no built-in identity handshake exists; the intended disambiguator among same-kind panes is reading the pane's content. The incident (brief sent to the wrong `fable` pane) happened because our workstation-protocols rule ("verify twice: name + cwd") is weaker than herdr's documented rule, and the generic home cwd carries no disambiguating power.

## Findings

### 1. What a name means (and does not mean)

"An agent name such as `reviewer` is a convenient alias for the current agent in that pane... The alias is cleared when that agent exits, is released, or is replaced; it does not permanently rename the pane." (agent-automation.mdx, "Agent identity and launch"). The generated skill every pane receives is blunter: "A name follows the current pane occupant and is cleared when that agent exits, is released, or is replaced... A retained identity does not mean the agent is in the foreground; inspect the pane before sending input." (SKILL.md:57). So name+cwd can both be correct while the occupant is not the intended recipient: the incident's `fab` had the right name, the right display kind (`fable`), and a truthful-but-generic cwd (/Users/pantinor).

### 2. Identity signals herdr exposes

From `agent list`/`agent get` JSON: `name` (occupant alias), `pane_id` (terminal location, "identifies the terminal location"), `cwd`, `display_agent` (kind label, e.g. `fable`, `zai`), `agent_status`, `revision`/`completion_seq` (state counters), and `agent_session`: "a read-only `agent_session` object when an official integration has reported a native session reference" (cli-reference.mdx:303), i.e. the underlying Claude session UUID. `agent_session` is the strongest per-conversation identity, but it only helps when you already know WHICH session you intend (it does not tell you what a pane is working on). `agent explain` "asks the running server to classify the same bottom-buffer detection snapshot" (cli-reference.mdx:368): it explains agent DETECTION, not occupant intent; useful when a pane is not detected as expected.

### 3. Scope and collisions

"IDs and live agent names are scoped to one server. Two saved SSH machines can both have `w1:p1` or an agent named `reviewer`." (SKILL.md:91). With `--machine mac` you address the MAC's namespace only; a same-named pane on bird is a different occupant. Daemon restarts clear renames entirely (names are session-scoped), and recycled panes come back nameless (already encoded in workstation-protocols from the 2026-10-19 local_ai lesson).

### 4. Delivery verification is NOT identity verification

"`agent prompt`... Success without `--wait` acknowledges the writes, not the start of a turn." And with `--wait`: "a prompt sent from another non-working state has up to five seconds after submission to produce an observed `working` or `blocked` state or Herdr returns `agent_prompt_stalled`" (cli-reference.mdx:362). This gate catches a dead terminal, not a wrong recipient: a healthy wrong pane happily starts working on your brief. Also: "A timeout or `agent_prompt_stalled` does not prove the prompt was never delivered. Inspect the agent before retrying." (cli-reference.mdx:420).

### 5. Reading panes and long replies

"`agent read` reads the resolved terminal stream"; reads default to 80 rows, `--lines N` selects the last N (cli-reference.mdx:251). For long replies the skill prescribes a fallback: "ask the agent to write it as Markdown in a temporary directory and reply only with the file path, then read that file on the same machine" (SKILL.md:202).

### 6. No built-in handshake

Nothing in the docs offers a "who are you" command or a prompt-identity assertion; the designed discipline is unique live names plus inspection. Self-identification can only be improvised as a prompt, which costs a turn and is strictly weaker than reading the pane's scrollback.

## The protocol addendum (proposed replacement for "verify twice: name + cwd")

Before ANY `agent prompt` to a pane you did not create this turn:

1. Enumerate with kind: `herdr [--machine <m>] agent list` and filter candidates by `display_agent` (the kind, e.g. fable/zai), NEVER by name substring alone.
2. Inspect before sending (the documented rule): `herdr [--machine <m>] agent read <candidate> --lines 40`; confirm the pane's recent work matches the intended recipient. If two panes of the same kind are live and content is ambiguous, ask the maintainer which one; do not guess.
3. Prompt with the activity gate: `herdr --machine mac agent prompt <name> "$(cat brief.md)" --wait --timeout 120000`, then verify state (`agent get` shows working), remembering this verifies delivery, not identity (identity was step 2).
4. Arm the completion waiter in the background: `herdr --machine mac agent wait <name> --until idle --timeout <ms>`.
5. Read the reply with `agent read`; for long replies, ask for a markdown file path per SKILL.md:202 and read the file on that machine.
6. Re-verify (steps 1-2) before any SUBSEQUENT prompt in the same consultation if a daemon restart, pane recycle, or second same-kind pane appeared since; names follow occupants and can be retaken.

Home for the addendum: the "herdr inter-agent communication" section of the workstation-protocols skill (bird side), replacing the current "resolve and verify twice: the pane whose name equals the target must ALSO have the expected cwd" sentence, which this incident proves insufficient (a generic cwd passes while the occupant is wrong).

## Incident replay under the new protocol

Step 1 would have listed TWO live fable-kind panes (`fab` @ /Users/pantinor and `gitops-fable-review` @ apicurio). Step 2 would have shown `fab`'s scrollback full of Zigbee/lattice anti-vocale research, not a consultation context, and would have either picked the other pane or asked the maintainer. Misdelivery impossible.

## Confidence Assessment

HIGH on all doc-grounded rules (verbatim quotes above from our fork at ~/data/repo/herdr: skills/herdr/SKILL.md, docs/next/website/src/content/docs/{agent-automation,cli-reference,socket-api}.mdx). MEDIUM on the addendum itself: it is our synthesis of the documented rules, not a herdr-shipped protocol; its first field use should confirm it fits the workstation flow.

## Sources

1. ~/data/repo/herdr/skills/herdr/SKILL.md (the generated agent skill, identical to `~/.local/bin/herdr --skill` output): name lifecycle, inspect-before-sending, machine scoping, long-reply fallback.
2. ~/data/repo/herdr/docs/next/website/src/content/docs/agent-automation.mdx: "Agent identity and launch" section.
3. ~/data/repo/herdr/docs/next/website/src/content/docs/cli-reference.mdx: agent_session (303), prompt/--wait semantics (362), explain (368), retry caution (420), read (251).
4. The incident itself: brief delivered to Mac pane `fab` (w1Y:p9) at 2026-11-20 ~14:10; pane scrollback showed unrelated anti-vocale work; the maintainer interrupted and redirected.
