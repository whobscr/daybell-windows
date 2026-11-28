# Architecture

## Goals

DayBell for Windows is a native Windows desktop client. It must provide the same user-facing alarm and recurrence capabilities as Android while sharing the PersonalHub synchronization contract.

## Initial solution structure

- DayBell.Core: platform-independent domain and application logic.
- DayBell.Windows: WPF presentation and Windows-specific integration.
- DayBell.Core.Tests: tests for platform-independent behavior.

Keep platform APIs out of Core. Add further projects only when a concrete boundary or testability need justifies them.

## Technology

- C# 14 / .NET 10 LTS.
- WPF + XAML, MVVM.
- Material Design 3 Toolkit as the component foundation; DayBell owns its visual tokens, diagonal hero composition and accent-theme behavior.
- SQLite for durable local state and mutation outbox.

## Local mutation outbox

SQLite schema v2 stores each local mutation with a stable UUID, aggregate identity, operation, immutable JSON snapshot, creation sequence, attempt count and status. Domain write and outbox insert are committed in the same SQLite transaction. A process restart re-reads `pending`, `retry` and interrupted `attempted` entries; attempted payloads are never regenerated. The REST dispatcher processes one mutation at a time per aggregate in FIFO order. Before the first attempt it persists the optimistic `expected_revision`; ambiguous failures retry the same mutation ID, exact domain payload and revision. After a successful receipt it stores the returned revision and rebases only the next unattempted mutation. Schema v3 adds `server_aggregate_state` for server revisions and tombstones; schema v4 stores conflict details and indexes aggregate conflict state; schema v5 stores the durable per-user realtime cursor and credential identity. A 409 pauses later mutations for that aggregate. The canonical conflict review/resolution UI is still pending.

## PersonalHub REST integration

The Windows client reads `/v1/daybell/meetings?include_deleted=true` and `/v1/daybell/series` using the bearer access token. DTOs retain server revisions, update timestamps and tombstones. The settings window can fetch and apply a snapshot. SQLite schema v3 stores server revisions and tombstones separately from the local working copy. Snapshot application is one transaction and skips aggregates with pending/retry/attempted outbox entries while still retaining their server revision baseline. A deleted series is also skipped while any of its occurrence mutations remain pending. Applying a server tombstone removes the local working row but retains its revision/deletion metadata. The REST outbox sends meeting and series create/update/delete requests, retries ambiguous failures with the same mutation ID and expected revision, updates the next queued mutation after commit, and pauses an aggregate after 409 or permanent 4xx responses.
- DPAPI CurrentUser-backed credential storage and a settings UI are implemented. Device pairing and token refresh are pending.
- Windows Task Scheduler for alarm wake/launch integration.
- REST and WebSocket protocol v1 for PersonalHub.

## Realtime synchronization

At application startup, Windows first fetches and applies the REST aggregate snapshot before dispatching any queued mutations, so an existing server revision is known before a new local create/update is sent. A failed bootstrap does not block local alarms or offline editing. The Windows client then uses the PersonalHub WebSocket protocol v1. A new local account/session or a server cursor ahead of the local cursor requests a consistent DayBell aggregate snapshot. Otherwise it resumes durable replay. Snapshot state is applied in one SQLite transaction with its sequence cursor. Each event delta is also applied with its cursor in one transaction; the client sends `snapshot_ack` or `ack` only after that transaction commits. Duplicate/old replay frames are ignored by the durable high-water mark and ACKed again. Unknown event types still advance the cursor after parsing and durable state handling, preventing an endless replay loop.

Socket sessions are bounded to four minutes and use heartbeat/reconnect backoff. Alarm scheduling is reconciled after canonical meeting/series changes. The socket is a delivery channel only; REST remains the mutation API and SQLite remains the local offline working copy.

## Google Calendar projection state

SQLite schema v6 stores a per-meeting, per-calendar projection mapping: stable provider event ID, last projected fingerprint, server revision, provider ETag and an explicit conflict state. Only meeting aggregates with a server revision and no pending, attempted, retrying or conflicted local mutation are eligible for projection. Tombstones are retained as projection records so a previously owned Calendar event can be removed after checking that it has not been externally edited. A provider adapter must perform ETag-conditional updates/deletes; an event whose fingerprint changed outside DayBell is never overwritten automatically. The projection engine is provider-neutral and does not itself establish Google OAuth credentials.

## Windows alarm scheduling and recovery

The app keeps only the next active alarm registered in Task Scheduler. The task is created from Task Scheduler XML for the current interactive user, with `WakeToRun` and `StartWhenAvailable` enabled and battery restrictions disabled. The task launches the app with a stable meeting ID; the app reloads the meeting from SQLite and revalidates it before showing the alarm. Reconciliation replaces the task after local state changes and runs at startup and periodically.

If the app is opened normally after a missed trigger, it checks for one due alarm and offers it if it is no more than 15 minutes late. The same 15-minute window applies to delayed Task Scheduler delivery; older alarms are treated as missed to avoid surprising users with stale alerts. This is a software policy, not proof that Windows will wake every hardware/firmware configuration. Physical restart, sleep/wake, battery, logout and missed-trigger validation remains required.

## Windows desktop lifecycle

The WPF shell uses a per-user tray icon. Closing or minimizing the main window hides it instead of terminating the process; the tray menu restores the window or exits explicitly. A named mutex prevents a second process from starting, and a named pipe forwards activation requests (including Task Scheduler `--fire` arguments) to the existing process. Optional startup registration is stored under the current user's Windows Run key and can be toggled from the tray menu. No administrator permission is required. The tray icon is a lifecycle surface, not a replacement for the main window.

## Runtime principles

- The local database is the immediate working copy; alarm execution never waits for the server.
- PersonalHub is the sole source of truth for confirmed shared meeting and recurrence state.
- Every outbound mutation must be durable before network submission and retain its mutation ID and exact attempted payload across ambiguous failures.
- Calendar is a projection after server commit and a best-effort emergency exchange channel only when PersonalHub is unreachable.
- Inbound realtime events are ACKed only after their local transaction commits.
- WSS is bounded/recoverable; correctness must not depend on a permanently running socket.

## Current implementation status

The foundation, local meeting/recurrence persistence and editing UI, Windows Task Scheduler alarm execution, PersonalHub REST outbox and WebSocket snapshot/replay path are implemented in the repository. Device pairing/token refresh, conflict review UI, Calendar projection/outage recovery, physical Windows reliability validation and release packaging remain incomplete. The Windows client now also supports tray lifecycle, single-instance activation forwarding and optional per-user startup registration.
