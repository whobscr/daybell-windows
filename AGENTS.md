# AGENTS.md

## Working method

- Review changes using SOLID, KISS, YAGNI and DRY.
- Do not pre-read every document. Use the task wording and repository search to identify the relevant Windows feature, then open its focused document in `docs/features/`.
- Read `docs/ARCHITECTURE.md` only for cross-cutting Windows boundaries; read `docs/CURRENT_STATUS.md` when repository status or validation matters; use README for build commands.
- Search for the actual ViewModels, services, domain types, persistence, settings, callers and tests involved. Follow references into PersonalHub or Android only when the changed behavior crosses that boundary.
- PersonalHub owns confirmed shared state. SQLite is the local working copy and durable outbox. Alarm execution must remain independent of network availability.
- Treat code and tests as evidence of implementation; documentation describes behavior and known constraints.

## Quality and validation

- Add regression tests for changed behavior and relevant failure paths.
- Run relevant tests, then the full .NET build/test suite where available.
- Clearly distinguish CI validation from physical Windows validation. Never claim hardware behavior was tested unless it was.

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
