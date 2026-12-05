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
