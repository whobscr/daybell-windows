# Agent instructions

1. Review your changes using SOLID, KISS, YAGNI and DRY.
2. Read README.md, docs/ARCHITECTURE.md, docs/DAYBELL_SYNC.md and docs/ROADMAP.md before changing project architecture.
3. Inspect the current implementation; never assume a planned feature exists.
4. Keep the Windows client aligned with the Android client and the normative PersonalHub contract in `whobscr/personal-hub/docs/DAYBELL_SYNC.md`.
5. PersonalHub is the sole source of truth for confirmed shared state. SQLite is the local working copy and durable outbox. Calendar is a projection and emergency exchange channel only.
6. Alarm execution must never depend on network availability or a running PersonalHub connection.
7. Do not store credentials in source control or logs. Use Windows-protected credential storage when authentication is implemented.
8. Add tests for behavior and failure paths. Do not claim physical-device validation from CI.
9. Keep documentation explicit about implemented, planned and unvalidated functionality.
10. Do not add infrastructure or abstractions without a concrete requirement.
