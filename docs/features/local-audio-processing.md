# Local audio processing on Windows

**Status:** the Windows sidecar now has local media inspection/preparation, final faster-whisper transcription, pyannote diarization, SpeechBrain ECAPA embeddings, and GPU status/planning handlers. The client protects and submits structured local results. Packaging is covered by CI; real-device quality, CUDA compatibility, memory and latency validation remain pending.
**Scope:** optional DayBell Windows capability. PersonalHub's existing server-side recording pipeline remains the default and authoritative processing path.
**Related:** [Windows architecture](../ARCHITECTURE.md), [PersonalHub audio/client contract](https://github.com/whobscr/personal-hub/blob/main/docs/audio/WINDOWS_CLIENT_CONTRACT.md), [current Windows status](../CURRENT_STATUS.md).

## 1. Product boundary: two independent processing modes

### Default route — existing server processing

- This remains the default when the Windows local-GPU option is disabled.
- DayBell uploads the original recording using the existing PersonalHub media API.
- PersonalHub performs its existing server-side media preparation, CPU Whisper transcription, diarization/speaker processing, durable scheduling, checkpoints, and subsequent AI analysis.
- This route must continue to work exactly as it does today.

### Optional route — local Windows processing

- The user explicitly enables local GPU processing in Windows settings.
- DayBell processes the recording locally. The original audio is not uploaded after a successful local run.
- The client sends PersonalHub the completed transcript, timed segments, diarization/speaker assignments, and any newly created speaker-profile embeddings/metadata required to update the shared speaker database.
- PersonalHub remains the source of truth for shared meetings, transcripts, and speaker profiles, and continues to run the existing asynchronous Qwen/meeting-intelligence analysis over the submitted transcript.
- This is an optional client-side capability, not a replacement for or migration of the server pipeline.

The route is selected per recording and persisted in local job metadata. Never process one recording through both routes automatically after successful completion. Use idempotency keys to protect retries.

## 2. Mode selection, capability detection and fallback

The local-GPU setting is an opt-in preference, not a guarantee that every recording can be processed locally.

Before accepting a local job, check supported Windows architecture/runtime, model files and checksums, disk space, CUDA/GPU and driver compatibility, available VRAM/RAM, selected model compatibility, and required Hugging Face access/consent for pyannote.

If local processing is disabled, unavailable, or fails before a valid final result is committed, the client may use the existing server upload path. Preserve the source recording until the selected route reaches a durable terminal state. The fallback must be explicit in job state and observable to the user. Do not silently upload audio after a successful local result.

A network outage after local processing must not discard local transcript or speaker results. Persist them locally and retry result submission idempotently when connectivity returns. The server must not receive the original audio in this successful local route.

## 3. Shared audio primitives, distinct execution routes

The workflows share audio formats and server contracts, but they do not currently use one identical local execution route:

1. **Live capture:** the transcription window captures selected microphone input and/or Windows system audio using WASAPI loopback. Live ASR is best-effort; the original mixed WAV is persisted on an independent recording queue.
   - The “Подавление эхо” (WebRTC AEC) checkbox is a per-user preference stored under `%LOCALAPPDATA%\\DayBell`; its value is restored when the live transcription window is reopened or DayBell restarts. It affects live processing only; the original stereo WAV remains unchanged.
2. **Post-recording processing:** a live recording can be finalized locally when local processing is enabled. The Meeting Workspace “Загрузить запись” action also uses the local GPU pipeline for audio/video recordings when the setting is enabled; video track selection is passed to the local decoder. If local processing is disabled or fails before a durable result is saved, the original recording is automatically uploaded to PersonalHub for server processing. Imported text transcripts (`.txt`, `.md`, `.srt`, `.vtt`) always go directly to PersonalHub, where they are stored and the existing server-side asynchronous AI analysis is queued.

Do not describe Meeting Workspace import as local GPU processing unless that workflow is explicitly routed through the local processor.

Keep capture, media preparation, ASR, diarization, speaker embedding, profile matching, persistence, and PersonalHub upload independently testable. Do not put Python model execution inside the WPF process.

A separately managed local processing service is the preferred integration boundary: WPF/.NET communicates through a versioned local protocol (for example, named pipes with JSON messages); the Python runtime owns FFmpeg and the Python ML stack. Keep process lifecycle, cancellation, health checks, and protocol versioning explicit.

## 4. ASR: live recognition versus final transcript

Use separate ASR roles where appropriate:

- **Live ASR:** a genuinely streaming or incremental recognizer that accepts short audio frames and emits provisional/final text with low latency. sherpa-onnx with a Russian streaming model such as T-one is an initial candidate to benchmark, not a locked dependency. Verify language coverage, licence, accuracy on Russian meeting speech, latency, CPU/GPU backend, and Windows packaging before adoption.
- **Final ASR:** retain faster-whisper for high-quality post-recording transcription unless benchmark results justify a change. It can process audio in chunks, but it is not a native token-by-token streaming recognizer. A rolling-window implementation may be used for interim display only if provisional text is reconciled against final segment output.

The live window must distinguish provisional text from finalized segments. Chunk/window overlap, timestamp correction, and deduplication are required to avoid missing or repeating words at boundaries. The final pass may correct live wording and timestamps.

Do not assume the live ASR model and final Whisper model must use the same hardware backend. A small ONNX streaming model can run on CPU while Whisper/pyannote/ECAPA use the GPU in controlled, non-overlapping resource windows.

## 5. Diarization and shared speaker profiles

The local route should use the same model families and compatible preprocessing as the server-side speaker system:

- **pyannote.audio** for recording-local diarization and speaker turns;
- **SpeechBrain ECAPA-TDNN** for speaker embeddings;
- the shared PersonalHub speaker-profile database for matching known speakers.

The client must not invent a global identity from a recording-local diarization label. SPEAKER_00 and similar labels are scoped to one recording. A global profile match is allowed only when the similarity threshold and separation margin meet the server-defined policy. Otherwise the speaker remains unknown or awaits manual assignment.

### Local profile cache and matching

- PersonalHub is authoritative for owner-scoped speaker profiles and performs canonical matching when final local results are submitted.
- The live preview additionally retrieves the owner's compatible profile cache once per session through GET /v1/media/speaker-profiles/cache (media:read), validates the embedding contract, and performs local ECAPA matching for live labels.
- Live matching uses the same speechbrain/spkrec-ecapa-voxceleb / personalhub-ecapa-v1 contract and the canonical 0.55 cosine threshold / 0.08 best-vs-second margin. It runs on CPU and does not enroll profiles or upload embeddings.
- If the cache, model or compatible metadata is unavailable, live speaker identity remains unknown; the preview does not guess from raw DIART labels.
- Manual corrections must be represented explicitly and must not silently enroll or rewrite a global profile.

### New profiles created by Windows

When local processing produces a genuinely new speaker profile/sample and the user confirms the identity/enrollment:

- create a stable client-generated idempotency identifier;
- include embedding vector(s), display name/label if provided, enrollment/confirmation state, provenance, and model/preprocessing metadata in the result submission;
- submit new profile material together with the transcript/result payload (or as an atomic linked upload in the same logical operation);
- PersonalHub validates owner scope, model compatibility, consent/confirmation, dimensions, and duplicate/idempotency state before updating its canonical speaker database;
- after server acceptance, reconcile the returned canonical profile identity/status into the local cache.

Embeddings are sensitive biometric data. Use TLS in transit, strict owner authorization, protected storage, no logging of vectors, explicit user confirmation/consent, and deletion semantics. Never upload raw enrollment audio as part of this contract unless a separate explicit product decision authorizes it. Do not transmit embeddings that cannot be interpreted because model or preprocessing metadata is missing.

## 6. Result submission to PersonalHub

For a successful local run, submit only structured results and speaker-profile data, never the source audio:

- meeting/occurrence identity and client-generated idempotency key;
- transcript language and final text;
- segments with absolute start/end timestamps and text;
- recording-local speaker identifiers and diarization turns, including overlap/uncertainty;
- segment-to-recording-local-speaker links;
- matched canonical speaker-profile IDs, match method/score and manual overrides;
- newly confirmed profile embeddings and their metadata;
- ASR, diarization and embedding model identifiers/versions, preprocessing configuration, and processing provenance.

The implemented endpoints are GET /v1/media/speaker-profiles/cache and POST /v1/media/meetings/{occurrence_id}/local-results. The result API supports owner authorization, schema/model compatibility validation and idempotent retries; it does not accept audio. PersonalHub persists the transcript/profile changes and enqueues the existing asynchronous AI analysis without making the client wait for Qwen inference.

## 7. GPU and model resource management

The reference benchmark device includes a Windows laptop with NVIDIA GTX 1650 4 GB VRAM; this is a benchmark target, not a guarantee that every model combination fits.

- Implement one GPU resource manager for Whisper, pyannote and ECAPA.
- Avoid loading all large models into VRAM simultaneously.
- Measure peak VRAM/RAM and latency on representative recordings.
- Permit CPU execution for compatible components when VRAM is insufficient.
- Prefer streaming ASR on CPU/ONNX if that leaves VRAM available for final inference.
- Never assume model download size equals runtime memory usage.
- Surface a clear reason when local processing is unavailable or falls back to server processing.

## 8. Model lifecycle and settings

Windows settings must expose an opt-in local processing checkbox, selectable live/final ASR models where supported, diarization and speaker-identification options, model download/verification status and disk usage, GPU/runtime status, and model download progress/cancellation/retry.

Store DayBell-owned model weights under a dedicated directory such as %LOCALAPPDATA%\\DayBell\\models, not in a shared Hugging Face cache that could contain files owned by other applications.

Disabling local processing stops accepting new local jobs; it does not currently remove downloaded model weights. Model weights must be removed explicitly through model management. Disabling must not delete user transcripts, speaker-profile data, local job history, or the shared Python/runtime installation. Validate model files before activation; downloading a replacement must not destroy the currently usable model until the new copy passes integrity checks.

Store Hugging Face credentials using Windows-protected secret storage (DPAPI). Model terms and gated access requirements must be accepted by the user where applicable.

## 8.1 Per-stage activation settings

The **Local audio** settings tab exposes independent switches for live T-one ASR, live DIART diarization, final local Whisper ASR, final pyannote diarization, and ECAPA speaker embeddings.

- Live ASR and live DIART are optional previews and do not determine where the original WAV is processed after the meeting.
- The master local-processing opt-in together with the final Whisper switch selects the final route. If either is off, DayBell preserves the recording and submits the WAV to PersonalHub, even if a live preview was running.
- Turning off both live switches records WAV only. The file is then processed by the selected final local route or by PersonalHub.
- Final pyannote can be disabled while keeping local Whisper ASR. ECAPA embeddings require final pyannote and are automatically disabled when final diarization is switched off.
- Legacy settings migrate the previous behavior: live stages are enabled only when the former local-processing opt-in was enabled.

## 8.1 Per-stage model and machine settings

The Windows settings page has a separate **Models and performance** tab. It persists a model identifier and execution preference for each stage:

- live ASR: sherpa-onnx T-one (CPU);
- final ASR: faster-whisper large-v3-turbo, medium, or small;
- diarization: pyannote Community-1;
- speaker embeddings: SpeechBrain ECAPA-TDNN.

Each stage has an independent device preference (`auto`, `cpu`, or `cuda`, where supported). Machine-level values include CPU thread count, a target VRAM percentage, Whisper batch size and compute type, maximum concurrently loaded heavy models, and CPU fallback preference. Values are stored in `%LOCALAPPDATA%\DayBell\local-audio.settings.json`; changing them does not download model weights.

**Current limitation:** this is the persisted configuration surface, not a claim that every stage is already configurable at runtime. The currently registered sidecar model is T-one and it reports CPU execution. Final ASR, diarization and embedding selections, CUDA routing, VRAM budgeting, batching and concurrency become effective only when their stage adapters consume these settings. Keep the default server-side PersonalHub processing path unchanged until that pipeline is connected and validated.


## 9. Live capture and user interface boundary

The WPF live transcription window captures synchronized WASAPI microphone and loopback frames. The original recording is a stereo PCM16/16 kHz WAV: microphone on the left channel and system loopback on the right. Live T-one keeps independent microphone and system-audio recognition streams. DIART receives each source independently and maintains separate rolling timelines; microphone and system audio are never averaged into one diarization signal. Each capture source has its own stateful DIART SpeakerDiarization pipeline and online clustering state; DIART's cluster labels are retained across sequential windows within that source. DIART cluster labels are the sole source of live speaker identity; ECAPA is called only once when a new DIART cluster first appears and can only enrich its display name with a confirmed PersonalHub profile. Known DIART clusters bypass ECAPA entirely. No temporal-overlap matching or ECAPA recording-local clustering can merge distinct DIART clusters. No DIART clustering state or local speaker ID is shared between microphone and system audio. Local speaker cluster IDs remain independent across sources even when both match the same known profile; only the display name may be shared. Finalized ASR segments are attributed against the matching source's DIART timeline and then presented as one chronological transcript without source labels. No source/channel metadata is included in the user-facing transcript or sent to Qwen. When WebRTC AEC is enabled, the system-audio loopback is used as the microphone echo reference for live microphone processing; the original stereo WAV remains unchanged. Live preview is best-effort; the independent WAV queue remains the source of truth. The preview queue is bounded and reports dropped frames without stopping WAV recording.


## 10. Durability, privacy and acceptance criteria

- Local jobs, stage outputs, model/config fingerprints and retry state are persisted in SQLite.
- A model or preprocessing change invalidates only incompatible checkpoints.
- A network failure after local processing preserves the final transcript and profile payload for retry.
- Duplicate submission does not create duplicate transcript/profile records or duplicate AI jobs.
- A successful local route sends no audio bytes to PersonalHub.
- The default server route remains unchanged and continues to upload the recording.
- Local failure can safely route to the existing server pipeline without losing the source.
- New confirmed speaker profiles created locally become available through the canonical PersonalHub profile database after successful synchronization.
- Test Russian speech, overlapping speakers, short/noisy samples, multiple OBS tracks, long recordings, low VRAM, GPU contention, model download interruption, process crash/restart, and network loss.
- Benchmark live latency, word error rate, diarization quality, speaker-match false acceptance/rejection, CPU/RAM/VRAM, and final processing time.

## 11. Implementation status

Implemented in code: persisted opt-in preference (disabled by default), isolated Python sidecar, JSON-lines protocol v1, private Python bootstrap, allowlisted model downloader, isolated pinned ML dependency manager, local media inspection and synchronized multi-track mixing, final faster-whisper ASR, pyannote Community-1 diarization, SpeechBrain ECAPA embeddings, GPU diagnostics/planning, and protected/idempotent PersonalHub result submission. PersonalHub remains authoritative for canonical profiles; the live preview downloads the compatible profile cache once per session and applies conservative local ECAPA matching. Live WASAPI capture feeds independent T-one and DIART timelines for microphone and loopback. Each source owns a separate stateful DIART pipeline and online-clustering state; stable DIART cluster labels are retained across non-overlapping turns, without temporal matching; ECAPA is gated to newly observed DIART clusters and only assigns confirmed PersonalHub profile display names. ECAPA does not create live recording-local clusters; confirmed PersonalHub profile matches may reuse a display name while source-scoped DIART IDs remain distinct. Finalized ASR utterances are attributed against the matching source timeline using absolute capture sample offsets and timestamp-watermark finalization. Live diagnostics report processed windows, emitted speaker turns, created clusters, ECAPA matches, stable DIART cluster matches and unresolved new speakers. AEC3 remains opt-in and affects only the live microphone path; the persisted WAV is always a mono mix. WebRTC AEC was successfully tested by the user on 2026-12-05: audible echo disappeared and T-one no longer produced extra words from the echo. Batched Whisper processes long recordings as timestamp-offset chunks, and PyAV container offsets use the correct time base. Interrupted WAVs are repaired during startup recovery. Physical Windows validation is still required for WASAPI device behavior, AEC delay/convergence, PyAV/FFmpeg decoding, CTranslate2 CUDA DLL compatibility, pyannote/SpeechBrain execution, GTX 1650 4 GB memory pressure, long recordings, Russian WER and diarization/profile accuracy.

## Scope and verification boundary

The optional local processing path is implemented as a client capability, but hardware-dependent behavior remains subject to physical validation. This document is a behavior and operations contract, not an implementation plan. Do not treat unvalidated hardware scenarios as queued development work.