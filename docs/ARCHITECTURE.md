# Architecture

## Goals

DayBell for Windows is a native Windows desktop client. It must provide the same user-facing alarm and recurrence capabilities as Android while sharing the PersonalHub synchronization contract.

## Initial solution structure

- DayBell.Core: platform-independent domain and application logic.
- DayBell.Windows: WPF presentation and Windows-specific integration.
- DayBell.Core.Tests: tests for platform-independent behavior.

Keep platform APIs out of Core. Add further projects only when a concrete boundary or testability need justifies it.

## Technology

- C# 14 / .NET 10 LTS.
- WPF + XAML, MVVM.
- Material Design 3 Toolkit as the component foundation; DayBell owns its visual tokens, diagonal hero composition and accent-theme behavior.
- SQLite for durable local state and mutation outbox.

## Local mutation outbox

SQLite schema v2 stores each local mutation with a stable UUID, aggregate identity, operation, immutable JSON snapshot, creation sequence, attempt count and status. Domain write and outbox insert are committed in the same SQLite transaction. A process restart re-reads `pending`, `retry` and interrupted `attempted` entries; attempted payloads are never regenerated. The REST dispatcher processes one mutation at a time per aggregate in FIFO order. Before the first attempt it persists the optimistic `expected_revision`; ambiguous failures retry the same mutation ID, exact domain payload and revision. After a successful receipt it stores the returned revision and rebases only the next unattempted mutation. Schema v3 adds `server_aggregate_state` for server revisions and tombstones; schema v4 stores conflict details and indexes aggregate conflict state; schema v5 stores the durable per-user realtime cursor and credential identity. A 409 pauses later mutations for that aggregate. The conflict center lists the immutable attempted payload and a freshly fetched server version. Choosing the server applies the canonical aggregate and supersedes queued local edits in one SQLite transaction. Choosing local creates a new mutation ID using the newest local queued snapshot and the freshly fetched server revision; the original attempted payload is never rewritten. A local delete against an already tombstoned server object is deliberately blocked pending an explicit recreate workflow.

## PersonalHub REST integration

The Windows client reads `/v1/daybell/meetings?include_deleted=true` and `/v1/daybell/series` using the long-lived PersonalHub bearer token. DTOs retain server revisions, update timestamps and tombstones. The settings window can fetch and apply a snapshot. SQLite schema v3 stores server revisions and tombstones separately from the local working copy. Snapshot application is one transaction and skips aggregates with pending/retry/attempted outbox entries while still retaining their server revision baseline. A deleted series is also skipped while any of its occurrence mutations remain pending. Applying a server tombstone removes the local working row but retains its revision/deletion metadata. The REST outbox sends meeting and series create/update/delete requests, retries ambiguous failures with the same mutation ID and expected revision, updates the next queued mutation after commit, and pauses an aggregate after 409 or permanent 4xx responses.
- DPAPI CurrentUser-backed storage for one long-lived PersonalHub bearer token is implemented. The client does not implement pairing codes, access/refresh token pairs or token refresh/rotation; tokens are created and revoked in PersonalHub.
- Windows Task Scheduler for alarm wake/launch integration.
- REST and WebSocket protocol v1 for PersonalHub.

## Realtime synchronization

At application startup, Windows first fetches and applies the REST aggregate snapshot before dispatching any queued mutations, so an existing server revision is known before a new local create/update is sent. A failed bootstrap does not block local alarms or offline editing. The Windows client then uses the PersonalHub WebSocket protocol v1. A new local account/session or a server cursor ahead of the local cursor requests a consistent DayBell aggregate snapshot. Otherwise it resumes durable replay. Snapshot state is applied in one SQLite transaction with its sequence cursor. Each event delta is also applied with its cursor in one transaction; the client sends `snapshot_ack` or `ack` only after that transaction commits. Duplicate/old replay frames are ignored by the durable high-water mark and ACKed again. Unknown event types still advance the cursor after parsing and durable state handling, preventing an endless replay loop.

Socket sessions are bounded to four minutes and use heartbeat/reconnect backoff. Alarm scheduling is reconciled after canonical meeting/series changes. The socket is a delivery channel only; REST remains the mutation API and SQLite remains the local offline working copy.

## Google Calendar projection state

SQLite schema v6 stores a per-meeting, per-calendar projection mapping: stable provider event ID, last projected fingerprint, server revision, provider ETag and an explicit conflict state. Only meeting aggregates with a server revision and no pending, attempted, retrying or conflicted local mutation are eligible for projection. Tombstones are retained as projection records so a previously owned Calendar event can be removed after checking that it has not been externally edited. A provider adapter must perform ETag-conditional updates/deletes; an event whose fingerprint changed outside DayBell is never overwritten automatically. The projection engine is provider-neutral and does not itself establish Google OAuth credentials.

## Google Calendar provider adapter

The Windows client now has a Google Calendar v3 implementation of the provider-neutral projection boundary. Desktop OAuth uses a Google OAuth client of type Desktop and a loopback redirect. OAuth tokens are encrypted per Windows user with DPAPI CurrentUser; the client-secrets JSON is supplied by the user and must never be committed. Provider updates and deletes use the ETag read from the last event representation as an If-Match precondition. A precondition failure is surfaced as a concurrency conflict and must not be retried as an unconditional write. Stable event IDs are encoded with Google's permitted base32hex alphabet.

The provider adapter and authorization primitive do not by themselves enable automatic projection: a user-facing connection flow, calendar selection, and orchestration from the server-first sync lifecycle are tracked separately in the roadmap.

## Google Calendar account connection

The PersonalHub settings window also exposes a separate Google Calendar connection section. The user selects a Google OAuth Desktop client-secrets JSON file and starts the browser-based OAuth flow. The resulting OAuth token store lives under `%LOCALAPPDATA%\\DayBell\\google-calendar-tokens` and is encrypted with DPAPI CurrentUser. The selected calendar ID/name and the client-secrets file path are stored separately as non-token preferences in `google-calendar.settings.json`.

After OAuth, the client calls the Google Calendar `CalendarList.list` API, follows all result pages, and offers only calendars for which the account has owner or writer access. This API request is the live account/access validation; it is deliberately user-triggered rather than blocking application startup. The user can change the target calendar or disconnect, which clears the local DPAPI token store and saved selection. No Google credentials are committed or written to application logs.

The connection settings now include an opt-in projection switch and a manual sync action. When enabled, the Windows shell runs the provider-neutral projection after startup reconciliation, after PersonalHub outbox commits and realtime updates, and on a five-minute timer. The projection engine reads only `server_aggregate_state` records without pending, retrying, attempted or conflicted local mutations; a local outbox write therefore cannot leak into Google Calendar before PersonalHub confirms it. Manual sync is available while automation is paused. Disabling automation leaves existing provider events and mapping records intact. Recovery/revision verification and provider failure-path coverage remain separate roadmap work.

## Outage-only Calendar exchange

When a PersonalHub REST outbox request fails because the service/network is unavailable, the Windows shell may publish the latest unconfirmed local meeting snapshot to the selected Google Calendar. This path is separate from the server-confirmed projection and uses a distinct deterministic event-ID namespace (`do...`) and private marker (`daybell://outage/meeting/{meeting-guid}/{mutation-guid}`). The event title and description visibly state that the change is not confirmed by PersonalHub. Only meeting aggregates are exchanged; recurrence-series mutations remain in the durable outbox and are not flattened into misleading one-off Calendar events.

The exchange reads the newest immutable pending/retry/attempted mutation per meeting and never marks it committed, changes its payload, changes its mutation ID, or changes its expected server revision. Calendar is only a temporary visibility channel; PersonalHub remains the authority. A local delete of a server-confirmed meeting is shown as a separate pending-deletion overlay while the confirmed event remains untouched; deleting a never-confirmed local create removes only its emergency copy. ETag and a persisted fingerprint guard updates/deletes; missing or externally edited events are retained as conflicts rather than recreated or overwritten.

SQLite schema v7 stores emergency event IDs, mutation IDs, fingerprints, ETags and conflict state independently of the ordinary confirmed projection mapping. After a successful PersonalHub receipt removes a mutation from the pending outbox, the emergency copy is deleted only if its marker and fingerprint still match the last DayBell write. External Calendar edits are never silently discarded. Emergency exchange is opt-in through the existing Google Calendar projection setting and is attempted only after an observed PersonalHub network failure; it is not a second always-on sync loop.

## DayBell-owned Calendar import

The Google provider can list timed event instances in a bounded window. Explicit import accepts an event only when its private `daybell_marker` parses as a non-empty canonical meeting GUID and both the marker and Google event ID exactly match the deterministic identity functions used by Calendar projection. The importer currently accepts only 30-minute events because that is the duration represented by the DayBell meeting model's Calendar projection. All-day events and other durations are rejected.

Before creating a local meeting, import checks both the local meeting table and the server revision/tombstone table. Existing records and deleted server IDs are skipped. A newly imported meeting is persisted through the ordinary local write path, so its immutable create mutation is committed to SQLite in the same transaction. The outbox dispatcher then sends it to PersonalHub; the Calendar event itself never establishes server confirmation. Import is a user-triggered operation over a 90-day-past / 365-day-future window, not a background calendar crawler. The marker/ID match validates stable identity against accidental foreign events but is not a cryptographic authenticity proof.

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

The foundation, local meeting/recurrence persistence and editing UI, Windows Task Scheduler alarm execution, PersonalHub REST outbox and WebSocket snapshot/replay path are implemented in the repository. Long-lived bearer-token authentication and the first conflict review/resolution UI are implemented. Google Calendar Desktop OAuth, DPAPI token persistence, user-facing connection, writable calendar selection, live account validation, opt-in server-first projection and five-minute scheduling are implemented. Calendar recovery/fingerprint verification, Android/Windows live multi-device validation, physical Windows reliability validation and release packaging remain incomplete.


## Optional local GPU audio processing

The existing PersonalHub server-side recording pipeline remains the default and must not be changed to introduce the optional Windows local-GPU route. The two per-recording routes, live streaming ASR, final Whisper, local pyannote + SpeechBrain ECAPA processing, speaker-profile cache and synchronization, result-only upload, fallback, model lifecycle, GPU management, and tray-launched live transcription window are specified in [features/local-audio-processing.md](features/local-audio-processing.md). This is a future client capability, not an implemented feature. The cross-repository server API contract is documented in [PersonalHub audio client contract](https://github.com/whobscr/personal-hub/blob/main/docs/audio/WINDOWS_CLIENT_CONTRACT.md).
