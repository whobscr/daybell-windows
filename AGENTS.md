# AGENTS.md

## Working method

- Review changes using SOLID, KISS, YAGNI and DRY.
- Do not pre-read every document. Use the task wording and repository search to identify the relevant Windows feature, then open its focused document in `docs/features/`.
- Read `docs/ARCHITECTURE.md` only for cross-cutting Windows boundaries; read `docs/CURRENT_STATUS.md` when repository status or validation matters; use README for build commands.
- Search for the actual ViewModels, services, domain types, persistence, settings, callers and tests involved. Follow references into PersonalHub or Android only when the changed behavior crosses that boundary.
- PersonalHub owns confirmed shared state. SQLite is the local working copy and durable outbox. Alarm execution must remain independent of network availability.
- Treat code and tests as evidence of implementation; documentation describes behavior and known constraints.

## User-oriented engineering

- Implement the user's intended outcome, not only the literal UI action or the narrowest interpretation of the request. The user describes the problem and desired result; the agent is responsible for investigating and designing a complete solution.
- Before editing, trace the complete affected flow: user action, WPF view/binding, ViewModel, domain/service logic, SQLite/outbox, background work, network/API boundaries, process lifecycle and recovery. Follow only the paths relevant to the task, but do not stop at the first matching method.
- Think through realistic user journeys and relevant edge cases before choosing an implementation. Consider, where applicable: empty and cleared values, repeated or rapid actions, navigation and window close/hide behavior, tray and single-instance activation, process restart, offline use, delayed or duplicate events, concurrent edits, stale data, permission denial, time/date changes, DPI/scaling, keyboard navigation and small screens.
- Identify adjacent behavior that could regress. Preserve established UX and architecture decisions unless the task explicitly changes them or evidence shows they are incorrect. Do not silently remove, simplify or reinterpret existing behavior.
- Prefer fixing the root cause over adding a workaround. When a bug is reported, reproduce or trace the failure path, identify the invariant that was broken, and verify that the fix addresses that cause.
- Make reasonable product and implementation decisions independently when repository conventions and existing behavior make the answer clear. Ask the user only when a genuinely consequential ambiguity cannot be resolved from the code, tests, documentation or established decisions.
- Avoid both underbuilding and speculative overengineering. Cover the relevant failure paths without adding abstractions or features that the task does not need.

## Clarification before implementation

- First inspect the relevant code, feature documentation, existing decisions and actual user flows. Do not ask the user to explain something that can be established from repository evidence.
- Before implementation, identify unresolved questions whose answers could materially change the user-visible scenario, UX, business rules, data model, API contract, architecture, permissions or compatibility.
- If any such questions remain, pause implementation and present **one consolidated message containing the complete set of necessary questions**. Do not drip-feed questions one at a time across multiple turns.
- For each question, briefly explain why the answer matters. Where useful, provide clear options and state the recommended option with a short rationale. Keep questions focused on decisions the user is uniquely positioned to make.
- Group related details so the user can answer everything in one reply. Make it easy to respond by numbering the questions; accept concise answers and allow the user to say “use your recommendation” for individual items.
- Do not ask about implementation details that can be decided from existing architecture, conventions, code or tests. Do not turn minor, reversible choices into blockers.
- If the user initially asked to implement immediately, this rule still applies: when material ambiguity remains, ask the consolidated questions first and wait for the user's single clarifying response before making implementation changes.
- After the user answers, reflect those decisions in the implementation and relevant project documentation; then proceed without reopening settled questions unless new, genuinely material information appears.
- If no material ambiguity remains, proceed directly. Do not manufacture a questionnaire or delay work for confirmation.

## Quality and validation

- Add regression tests for changed behavior and relevant failure paths, including edge cases identified during design.
- Run relevant tests, then the full .NET build/test suite where available.
- Review the final diff as a separate step. Look for dispatcher/threading errors, async-void exception paths, stale or duplicated UI state, race conditions, incorrect SQLite/outbox/sync behavior, process/tray lifecycle bugs, resource leaks and keyboard/accessibility/usability regressions.
- Check adjacent features and callers, not just the changed method. Verify that existing documented invariants still hold.
- Clearly distinguish CI validation from physical Windows validation. Never claim hardware behavior was tested unless it was.
- Do not claim CI validation or physical-device validation unless it actually ran. Report exactly what was run, what passed, what failed and what remains unverified.

## Persistent project knowledge

- Treat repository documentation as the durable memory of project decisions; do not rely on chat history or ask the user to repeat a decision already recorded.
- When the user establishes a durable cross-feature product, UX or engineering agreement, record it in `docs/DEVELOPMENT_DECISIONS.md` in the same task. Include the date, decision and practical consequence. Update an existing entry instead of creating duplicates.
- When implementation behavior changes, update the focused feature document in `docs/features/`. Update architecture documentation only when a boundary or cross-cutting invariant changes, and CURRENT_STATUS only when implementation or verification status changes.
- Keep the decision log concise. It records why durable choices were made; it is not a task log, roadmap or duplicate feature specification.
- Before implementing a task, consult the relevant existing decision entries and feature contract. If a new request conflicts with a recorded decision, surface the conflict rather than silently ignoring either instruction.

## Documentation

- Update the focused feature document when behavior changes; update CURRENT_STATUS only when repository-level implementation or validation status changes.
- Keep one canonical cross-client contract in PersonalHub; this repository documents Windows-specific implementation details.
- There is no active development roadmap. Historical stage notes are archived; do not treat their checklists as open work.
- Keep docs readable for maintainers: purpose, behavior, boundaries, failure handling and verification.

## Application versioning

- Every pull request that changes application code under `src/` or `runtime/` must increment the app version in `Directory.Build.props` (Version, AssemblyVersion, FileVersion and InformationalVersion) and update the installer fallback in `installer/DayBell.iss` to the same version.
- Keep all four version properties consistent: `X.Y.Z`, `X.Y.Z.0`, `X.Y.Z.0`, `X.Y.Z` respectively.
- Do not wait for a user reminder. Treat the version bump as part of the implementation, and verify it in the PR diff.
- The pull-request CI enforces this rule for changes under `src/` and `runtime/`.

## Git workflow: merge-only, no rebase

Multiple independent sessions may work on this repository concurrently. Use merge commits to integrate the latest `main` without rewriting published branch history.

### Branch creation

- Fetch the latest `origin/main` before starting a task.
- Create every task branch from the latest `origin/main`.
- Do not start a new task branch from another task branch unless the user explicitly requests it.

### Rebase and history rewriting are prohibited

- Never run `git rebase` or `git pull --rebase`.
- Never rewrite published branch history with interactive rebase, amend of published commits, reset-and-recreate, or an equivalent operation.
- Never force-push a task branch.
- Preserve existing commits and their ancestry.

### Merge the latest main into the task branch

- Before creating or updating a PR, fetch the latest `origin/main`.
- Merge `origin/main` into the task branch with a regular merge commit. If `main` has not advanced beyond the task branch's merge base, no merge commit is needed.
- Do not merge a task branch directly into `main` unless the user explicitly authorizes it; use the PR integration process.

### Conflict resolution

- Resolve conflicts by preserving the intended changes from both branches.
- Never blindly accept an entire file from `ours` or `theirs`.
- Never resolve a conflict by replacing a file with an older snapshot from one branch.
- Inspect the common ancestor, both branch versions and the final merged result.
- Resolve conflicts in the smallest meaningful regions.
- Preserve unrelated existing functionality, including changes introduced by other sessions.
- If intent cannot be established safely, stop and ask the user rather than discarding either side.

### Post-merge validation

- After conflict resolution, inspect the complete diff against the updated `origin/main`.
- Verify that all functionality introduced by the task branch remains present.
- Verify that unrelated functionality from `origin/main` remains present.
- Run relevant tests and builds.
- Before declaring the PR ready, confirm that the task branch includes the latest `origin/main` and inspect the diff for unexpected deletions or broad file replacements.
- After the PR is merged, fetch the actual `origin/main` and verify the resulting implementation.

A successful Git merge alone does not prove that the resulting application behavior is correct.