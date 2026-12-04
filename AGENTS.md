# AGENTS.md

## Working method

- Review changes using SOLID, KISS, YAGNI and DRY.
- Do not read every document by default. Start with `README.md`, `docs/CURRENT_STATUS.md` and `docs/ARCHITECTURE.md`.
- Identify the feature from the task. Search the codebase for its ViewModel, service, domain type, persistence, settings, and tests; open only the relevant feature document from `docs/features/` or the focused operational document.
- For server-bound behavior, read the normative PersonalHub contract and inspect the actual server API. For Android parity, inspect the Android implementation only when the changed behavior is shared.
- Inspect callers and failure paths before editing. Treat code and tests as evidence of implementation; documentation describes behavior and known constraints.
- PersonalHub owns confirmed shared state. SQLite is the local working copy and durable outbox. Alarm execution must remain independent of network availability.
- Do not add abstractions, packages, services or background loops without a concrete requirement.

## Quality and validation

- Add regression tests for changed behavior and relevant failure paths.
- Run relevant tests, then the full .NET build/test suite where available.
- Clearly distinguish CI validation from physical Windows validation. Never claim hardware behavior was tested unless it was.

## Documentation

- Update the focused feature document when behavior changes; update CURRENT_STATUS only when repository-level implementation or validation status changes.
- Keep one canonical cross-client contract in PersonalHub; this repository documents Windows-specific implementation details.
- There is no active development roadmap. Historical stage notes are archived; do not treat their checklists as open work.
- Keep docs readable for maintainers: purpose, behavior, boundaries, failure handling and verification.