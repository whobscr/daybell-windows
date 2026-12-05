# Development decisions

This file records durable product and engineering agreements that affect multiple features or future work. It is project memory, not a task log or roadmap. Feature-specific behavior belongs in the relevant document under `docs/features/`; cross-client protocol decisions belong in PersonalHub.

## 2026-12-05 — User-oriented implementation, not literal-minimum implementation

**Decision:** A task describes the desired outcome, not necessarily a complete technical specification. The implementation must account for the realistic user journey and relevant failure/recovery paths instead of merely making the named control or happy path work.

**Consequences:**
- Trace the affected flow end to end, including WPF bindings, ViewModels, domain logic, persistence/outbox, synchronization and process lifecycle where relevant.
- Consider applicable edge cases such as empty values, repeated actions, navigation, close/hide and tray behavior, restart, offline operation, stale/duplicate events, concurrent changes, permissions, DPI and keyboard interaction.
- Preserve established UX and architecture decisions; investigate reported bugs to their root cause.
- Make well-supported decisions independently. Ask only when an unresolved ambiguity materially changes behavior.
- Add regression coverage, run available checks and perform a separate review of the final diff.

## 2026-12-05 — Durable project memory

**Decision:** Durable agreements must live in repository documentation, not only in chat history.

**Consequences:**
- Add or update entries here when the user establishes a lasting cross-feature product, UX or engineering agreement.
- Update the focused feature contract when implemented behavior changes.
- Keep this log concise and avoid duplicating feature specifications or temporary task status.

## 2026-12-05 — Consolidate material clarification questions before implementation

**Decision:** When a task has unresolved ambiguity that could materially affect the user-visible result or technical contract, the agent must gather all necessary questions into one message and wait for one consolidated user response before implementation, even if the user initially requested immediate execution.

**Consequences:**
- Inspect repository evidence first; do not ask questions answerable from code, tests, documentation or established decisions.
- Ask only about material user/product decisions such as scenario, expected behavior, UX, business rules, data ownership, compatibility or permissions.
- Present all outstanding questions together, explain why each matters, and offer recommended options where useful.
- Avoid serial clarification, unnecessary questions and blocking on minor reversible implementation choices.
- If the intent is already clear, proceed without an unnecessary confirmation step.
- Carry the user's answers into implementation and update the relevant feature contract or decision record when they establish durable behavior.

## 2026-12-05 — Merge-only Git integration; no rebase

**Decision:** Parallel task branches must integrate the latest `main` through regular merge commits. Rebasing and rewriting published branch history are prohibited.

**Consequences:**
- Start each task branch from the latest `origin/main`.
- Before opening or updating a PR, fetch the latest `origin/main` and merge it into the task branch when it has advanced.
- Resolve conflicts surgically, preserving the intended changes from both sides; never blindly replace an entire conflicted file with one branch's version.
- Inspect the final diff against updated `main`, check for unexpected deletions, and validate both the task's behavior and unrelated existing functionality.
- After PR integration, inspect the actual `main` state rather than treating a successful merge or CI run as proof that all functionality survived.
- Do not force-push or rewrite published history.


## 2026-12-05 — Mixed recording with shared speaker diarization

**Decision:** DayBell live recordings are stored as one mixed mono WAV. T-one may continue recognizing microphone and system audio independently, but DIART must diarize their synchronized mixed signal once and use that shared speaker timeline to label utterances from both recognition streams. WebRTC AEC remains an opt-in microphone-path processor and is presented as “Подавление эхо”. The experimental WAV replay UI and separate-channel WAV recording are not part of the production workflow.

**Consequences:**
- Do not persist microphone and system audio as separate WAV channels or show capture-source labels as a substitute for speaker diarization.
- Keep the system loopback available as the AEC far-end reference; apply AEC to the microphone before forming the shared DIART mix.
- Attribute both microphone and system T-one finals against the same `mixed` DIART timeline and processed-time watermark.
- The user verified on 2026-12-05 that WebRTC AEC removed echo and T-one stopped recognizing echo residue as extra words; document this as a successful functional test, not a claim that every hardware scenario is validated.
