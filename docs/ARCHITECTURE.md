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

SQLite schema v2 stores each local mutation with a stable UUID, aggregate identity, operation, immutable JSON snapshot, creation sequence, attempt count and status. Domain write and outbox insert are committed in the same SQLite transaction. A process restart re-reads `pending`, `retry` and interrupted `attempted` entries; attempted payloads are never regenerated. The REST dispatcher processes one mutation at a time per aggregate in FIFO order. Before the first attempt it persists the optimistic `expected_revision`; ambiguous failures retry the same mutation ID, exact domain payload and revision. After a successful receipt it stores the returned revision and rebases only the next unattempted mutation. Schema v3 adds `server_aggregate_state` for server revisions and tombstones; schema v4 stores conflict details and indexes aggregate conflict state. A 409 pauses later mutations for that aggregate. The canonical conflict review/resolution UI is still pending.

## PersonalHub REST integration

The Windows client reads `/v1/daybell/meetings?include_deleted=true` and `/v1/daybell/series` using the bearer access token. DTOs retain server revisions, update timestamps and tombstones. The settings window can fetch and apply a snapshot. SQLite schema v3 stores server revisions and tombstones separately from the local working copy. Snapshot application is one transaction and skips aggregates with pending/retry/attempted outbox entries while still retaining their server revision baseline. A deleted series is also skipped while any of its occurrence mutations remain pending. Applying a server tombstone removes the local working row but retains its revision/deletion metadata. The REST outbox sends meeting and series create/update/delete requests, retries ambiguous failures with the same mutation ID and expected revision, updates the next queued mutation after commit, and pauses an aggregate after 409 or permanent 4xx responses.
- DPAPI CurrentUser-backed credential storage and a settings UI are implemented. Device pairing and token refresh are pending.
- Windows Task Scheduler for alarm wake/launch integration.
- REST and WebSocket protocol v1 for PersonalHub.

## Runtime principles

- The local database is the immediate working copy; alarm execution never waits for the server.
- PersonalHub is the sole source of truth for confirmed shared meeting and recurrence state.
- Every outbound mutation must be durable before network submission and retain its mutation ID and exact attempted payload across ambiguous failures.
- Calendar is a projection after server commit and a best-effort emergency exchange channel only when PersonalHub is unreachable.
- Inbound realtime events are ACKed only after their local transaction commits.
- WSS is bounded/recoverable; correctness must not depend on a permanently running socket.

## Current implementation status

Phase 1 contains the solution skeleton, a visual UI preview and a small platform-independent theme palette helper. Alarm scheduling, persistence, synchronization and Windows integration are not implemented yet.
