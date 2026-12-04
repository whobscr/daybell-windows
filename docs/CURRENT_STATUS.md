# DayBell Windows — current implementation status

**Scope:** this file describes the Windows repository only. It distinguishes code present in the repository from behavior that still requires physical Windows validation.

## Implemented in the repository

- Native WPF/.NET 10 desktop client with Core/Windows separation and SQLite local state.
- Meeting and recurrence domain, local editing and recurrence occurrence handling.
- Local alarm scheduling through Windows Task Scheduler, startup reconciliation and tray-based single-instance lifecycle.
- Durable SQLite mutation outbox, PersonalHub bearer-token authentication, REST synchronization, WebSocket snapshot/replay and explicit conflict handling.
- Google Calendar Desktop OAuth, protected token storage, writable calendar selection, opt-in server-first projection, manual synchronization, outage-only emergency exchange and explicit import of DayBell-owned events.
- Meeting Workspace with linked notes, transcript segments and server-generated Meeting Intelligence.
- Optional local audio sidecar: model/runtime management, local media preparation, faster-whisper, pyannote diarization, SpeechBrain ECAPA embeddings, protected/idempotent result submission and live audio capture primitives.

## Boundaries and source of truth

- PersonalHub is authoritative for confirmed shared meeting and recurrence state.
- SQLite is the local working copy and durable outbound queue.
- Alarm execution is local and must not wait for PersonalHub or Google Calendar.
- Google Calendar is a projection and outage-only exchange channel, not the canonical database.
- The canonical sync contract is [PersonalHub DAYBELL_SYNC.md](https://github.com/whobscr/personal-hub/blob/main/docs/DAYBELL_SYNC.md).

## Validation limitations

Code presence does not establish hardware or production validation. Physical Windows checks remain necessary for Task Scheduler wake/recovery behavior, sleep/restart/logout edge cases, Google OAuth/provider behavior, WASAPI device capture, FFmpeg/PyAV decoding, CUDA/driver compatibility, VRAM pressure, long recordings, Russian ASR quality and diarization quality. CI cannot prove these hardware-dependent behaviors.

The separate live transcription WPF window and production-grade GPU resource arbitration are not part of the verified end-to-end user workflow. Do not describe them as complete.

## Documentation

- [Architecture](ARCHITECTURE.md)
- [Feature documentation](features/README.md)
- [Windows sync checklist](DAYBELL_SYNC.md)
- [PersonalHub connection](PERSONALHUB_CONNECTION.md)
- [Operations](OPERATIONS.md)
- [Release](RELEASE.md)
