# Roadmap

Status reflects this repository only. A feature is not implemented because it appears in a future phase.

## Phase 1 — Foundation and visual shell

- [x] .NET 10 WPF solution and Core/Windows project boundary.
- [x] Material Design 3 resource foundation and DayBell visual tokens.
- [x] Desktop main-screen preview with restrained diagonal accent hero.
- [x] Initial accent palette helper and unit tests.
- [x] Windows GitHub Actions workflow for restore, Release build and tests.
- [x] Initial Windows CI build and tests passed on the Phase 1 commit.

## Phase 2 — Alarm domain and local persistence

- [x] Platform-independent meeting model with validation and per-meeting lead time.
- [x] Weekly recurrence rules with captured time zone, inclusive end date and DST gap/overlap handling.
- [x] Stable deterministic occurrence IDs compatible with Android's nameUUIDFromBytes convention.
- [x] Recurrence materializer that preserves existing/overridden occurrences.
- [x] SQLite schema v1 with indexed meeting and recurrence tables and a versioned initialization path.
- [x] SQLite create/read/update/delete operations for meetings and recurrence series.
- [x] Unit tests for domain rules and SQLite round trips.
- [x] WPF startup initializes the local DB under LocalAppData/DayBell.
- [x] Main screen loads actual stored meetings; demo fixtures have been removed.
- [x] Create, edit, delete and enable/disable one-off meetings from the UI.
- [x] Weekly recurrence creation and deletion UI.
- [x] Weekly occurrences materialized for a rolling 90-day window.
- [x] Editing, disabling or deleting a single recurrence occurrence persists an explicit exception.
- [x] Recurrence series deletion removes its exceptions and generated future occurrences.
- [x] Windows timezone IDs are converted to IANA IDs for Android/PersonalHub interoperability.
- [x] Unique SQLite constraint prevents duplicate exceptions for one series/date.
- [ ] Durable local mutation outbox and operation ordering for later PersonalHub sync.
- [x] Windows CI passes on the latest recurrence UI and exception-test head (16 tests).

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
