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
- [x] SQLite v2 durable mutation outbox with stable mutation IDs and immutable JSON snapshots.
- [x] Local meeting/series writes and outbox insertion share one SQLite transaction.
- [x] Persisted pending/attempted/retry/committed states; interrupted attempts are retried after restart.
- [x] Per-aggregate FIFO REST dispatcher with durable attempted revision, exact mutation-ID retries and server receipts.
- [x] Revision rebasing for the next not-yet-attempted mutation after server commit.
- [x] Conflict persistence and aggregate queue pause on HTTP 409; explicit conflict resolution UI remains pending.
- [x] Windows CI passes on the latest recurrence UI and exception-test head (16 tests).

## Phase 3 — Windows alarm execution and desktop lifecycle

- [x] Schedule the next alarm through Windows Task Scheduler (interactive user session).
- [x] Replace the previous scheduled task whenever local alarm state changes.
- [x] Reconcile the task on application startup and periodically while running.
- [x] Schedule through Task Scheduler XML with wake-from-sleep and run-when-available settings.
- [x] Recover a recently missed alarm on normal application startup; cap late delivery at 15 minutes.
- [x] Launch the app with a stable meeting ID and revalidate the due item against SQLite.
- [x] Show a topmost alarm dialog with repeating system alert sound, five-minute snooze and dismiss.
- [x] Persist snooze and completion state, including recurrence occurrence exceptions.
- [x] Minimize-to-tray behavior with Open and Exit actions.
- [x] Single-instance mutex and named-pipe activation forwarding, including alarm launch arguments.
- [x] Optional per-user Windows startup registration, controlled from the tray menu.
- [ ] Validate restart, sleep/wake, logged-out and missed-alarm scenarios on physical Windows.

## Phase 4 — PersonalHub integration

- [x] HTTPS PersonalHub endpoint validation and bearer-token REST connectivity check.
- [x] DPAPI CurrentUser encrypted credential storage and settings UI.
- [x] Single long-lived PersonalHub bearer-token authentication; DPAPI CurrentUser encrypted token storage.
- [x] Read-only REST snapshot for meetings and recurrence series, including server revisions and tombstones.
- [x] Apply server snapshot atomically to SQLite; persist server revisions/tombstones separately and skip aggregates with pending local mutations.
- [x] REST create/update/delete for meetings and recurrence series.
- [x] Durable outbox dispatch, immutable mutation payloads, stable mutation IDs and persisted expected revisions across retries.
- [x] 409 conflict persistence and per-aggregate queue pause.
- [x] Conflict center with local/server previews and explicit keep-local / keep-server resolution.
- [x] Keep-local creates a new mutation ID at the freshly fetched server revision; attempted requests remain immutable.
- [x] Keep-server applies canonical server state and supersedes queued local mutations transactionally.
- [x] Tests cover both resolution choices, revision rebasing and queue cleanup.
- [x] WebSocket v1 authentication, initial snapshot and durable event replay.
- [x] SQLite per-user realtime cursor; snapshot/event application and cursor commit share one transaction.
- [x] Event ACK only after local commit; duplicate replay is idempotently skipped and ACKed.
- [x] Bounded WebSocket sessions, heartbeat, reconnect backoff and local alarm rescheduling after inbound changes.
- [x] Long-lived bearer-token authentication; token revocation is performed in PersonalHub.
- [ ] Android ↔ Windows contract fixtures and live PersonalHub multi-device integration tests.

## Phase 5 — Calendar projection and outage recovery

- [x] Provider-neutral server-first Calendar projection engine with durable event mappings, server revisions, ETags and external-edit conflict detection.
- [x] Google Calendar v3 provider adapter with ETag-conditional writes/deletes and Desktop OAuth foundation using DPAPI-protected token storage.
- [x] User-facing Google Calendar connection/settings flow, writable calendar discovery/selection and live account validation.
- [x] Opt-in server-first Calendar projection UI, manual sync and five-minute background scheduling.
- [x] Explicit import of 30-minute DayBell-owned events with matching private marker and deterministic event ID; skip local duplicates and server tombstones.
- [x] Outage-only emergency Calendar exchange for the latest unconfirmed meeting mutation; separate event IDs/markers, durable ETag/fingerprint state, and cleanup only after server receipt.
- [x] Recovery, revision checks and Calendar fingerprint verification.
- [x] Provider-specific validation and failure-path tests (ETag guards, invalid import windows, and provider construction validation).

## Calendar and meeting workspace

- [x] Replace the History navigation item with a month calendar and day meeting list.
- [x] Open a meeting workspace from the calendar with linked notes, transcript segments and AI analysis.
- [x] Separate AI summary visibility with a user-controlled toggle.

## Phase 6 — Release and deployment

- [x] Choose a self-contained Windows x64 publish and build a single per-user Inno Setup installer with Start menu and optional desktop shortcuts.
- [x] Centralized application version metadata, version-tagged GitHub Release workflow and optional Authenticode signing through protected repository secrets.
- [x] Operational documentation for Windows installation, updates, data handling and troubleshooting.
- [ ] End-to-end acceptance across Android, Windows and PersonalHub.
- [ ] Keep server-side deployment automation in the central `whobscr/arch-server` repository.


## Optional local GPU audio processing

See [LOCAL_AUDIO_PROCESSING.md](LOCAL_AUDIO_PROCESSING.md) for the architecture and acceptance criteria. This is additive and opt-in; the existing server-side audio processing remains the default and unchanged.

- [x] Select sherpa-onnx T-one CTC as the initial Russian streaming ASR candidate and add its model lifecycle; real-device quality/performance benchmarking remains pending.
- [x] Add the isolated Python sidecar protocol, health handshake, persisted opt-in setting and DayBell-owned model/cache directory contract.
- [x] Install the signed private CPython 3.11.9 Windows x64 runtime with Authenticode verification, pip and no PATH/global-launcher changes.
- [x] Add an isolated ML virtual environment with pinned direct dependencies and CUDA 12.6 PyTorch 2.11.0 installation; real-device compatibility validation remains pending.
- [x] Add cross-process GPU lease manager, runtime VRAM budgeting and CPU fallback; real-device memory estimates still require benchmarking.
- [x] Add allowlisted T-one Russian streaming-model install/list/remove operations with safe extraction and NVIDIA/PyTorch CUDA diagnostics.
- [x] Add SQLite local-audio job persistence, idempotent enqueue and interrupted-job recovery; startup recovery is isolated from alarm startup failures.
- [x] Add allowlisted faster-whisper small model lifecycle and local final Russian transcription with timestamped segments/word timestamps (CPU int8; GPU remains gated on CTranslate2/cuDNN validation).
- [ ] Add OBS multi-track selection/extraction and full media preparation (current local route decodes the first audio stream to mono 16 kHz PCM16 WAV).
- [x] Add local pyannote Community-1 diarization and SpeechBrain ECAPA-TDNN embeddings with serialized GPU/CPU resource use and PersonalHub-compatible preprocessing.
- [x] Add durable local ASR result submission to PersonalHub without uploading the original recording; DPAPI-protect pending transcript payloads and retry with a stable idempotency key.
- [x] Synchronize the owner-scoped PersonalHub speaker-profile cache, validate its model/preprocessing contract, match locally with the server threshold/margin, and submit recording-local speakers, turns and ECAPA embeddings with the transcript.
- [ ] Add explicit Windows speaker naming/enrollment confirmation before creating new canonical profiles; unconfirmed embeddings are stored only with the transcript speaker until the user assigns an identity.
- [ ] Add WASAPI microphone/system-audio capture and the separate tray-launched live transcription window.
- [x] Add explicit server-route fallback only before a local result is durably committed, plus local result retry using the same recording fingerprint/idempotency key.
- [ ] Add end-to-end tests on constrained GPUs and verify local transcript upload against a live PersonalHub instance.


## Optional local GPU audio processing — implementation status

- [x] PersonalHub client DTOs and REST methods for speaker-profile cache retrieval and local transcript/result submission.
- [x] Local runtime protocol foundation, health check and opt-in settings; local faster-whisper ASR is wired to the meeting recording UI.
- [x] SQLite job store, idempotent enqueue and startup recovery; local recording jobs persist ASR/submission stages and DPAPI-protected result artifacts.
- [x] Streaming T-one model lifecycle and GPU diagnostics (CUDA backend support for this streaming model is not claimed).
- [x] Install a private pip-capable CPython runtime with Authenticode verification and without changing PATH.
- [x] Add isolated ML environment bootstrap with pinned CUDA-enabled PyTorch 2.11.0, faster-whisper, sherpa-onnx, pyannote.audio and SpeechBrain; real-device validation remains pending.
- [ ] Add CUDA-enabled faster-whisper/CTranslate2 backend after cuDNN compatibility validation.
- [ ] Live capture, streaming ASR and tray-launched transcription window.
- [ ] Local final Whisper, pyannote diarization and ECAPA embedding pipeline.
- [ ] End-to-end local result retry/outbox and measured model lifecycle/VRAM arbitration.
