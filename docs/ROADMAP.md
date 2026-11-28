# Roadmap

Status reflects this repository only. A feature is not implemented because it appears in a future phase.

## Phase 1 — Foundation and visual shell

- [x] .NET 10 WPF solution and Core/Windows project boundary.
- [x] Material Design 3 resource foundation and DayBell visual tokens.
- [x] Desktop main-screen preview with restrained diagonal accent hero.
- [x] Initial accent palette helper and unit tests.
- [x] Windows CI build/test workflow.
- [ ] Verify first CI run and refine any build issues.

## Phase 2 — Alarm domain and local persistence

- [ ] Alarm and recurrence domain model matching Android semantics.
- [ ] SQLite schema and migrations.
- [ ] CRUD, enable/disable, snooze and recurrence exceptions.
- [ ] Durable local queue boundary (without PersonalHub transport yet).
- [ ] Unit and persistence tests.

## Phase 3 — Windows alarm execution

- [ ] Task Scheduler integration and recovery on logon.
- [ ] Register/update/cancel next alarm safely.
- [ ] Validate scheduled invocation against SQLite before firing.
- [ ] Audio playback, snooze and dismiss UX.
- [ ] Tray behavior and single-instance handling.
- [ ] Test restart, sleep/wake and missed-alarm scenarios on Windows.

## Phase 4 — PersonalHub integration

- [ ] Secure credential storage and device authentication/pairing.
- [ ] REST snapshot and CRUD mutations.
- [ ] Durable outbox, immutable retry and revision rebasing.
- [ ] 409 conflict persistence and explicit resolution.
- [ ] WebSocket snapshot, replay, cursor and ACK.
- [ ] Token refresh/revocation handling and bounded reconnect.
- [ ] Android ↔ Windows contract fixtures and integration tests.

## Phase 5 — Calendar projection and outage recovery

- [ ] Server-first Calendar projection.
- [ ] Import only DayBell-owned events with validated stable identity.
- [ ] Outage-only emergency exchange, preserving unconfirmed mutations.
- [ ] Recovery, revision checks and Calendar fingerprint verification.
- [ ] Provider-specific validation and failure-path tests.

## Phase 6 — Release and deployment

- [ ] Installer / MSIX or self-contained package decision.
- [ ] Versioning, signing strategy and release workflow.
- [ ] Operational docs and Ansible integration handoff.
- [ ] End-to-end acceptance across Android, Windows and PersonalHub.
