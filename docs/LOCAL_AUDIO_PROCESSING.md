# Optional local GPU audio processing and live transcription

**Status:** architecture and implementation contract. The Windows client has an opt-in preference, a versioned out-of-process Python sidecar, a private pinned ML environment, model lifecycle controls, DPAPI-protected Hugging Face token storage, GPU diagnostics, a cross-process VRAM lease manager and a wired optional local ASR/diarization/ECAPA recording route. The local route performs final ASR, pyannote Community-1 diarization and SpeechBrain ECAPA-TDNN embeddings. It now exposes sidecar operations to inspect audio streams and prepare one or more selected tracks as a timestamp-aligned mono 16 kHz PCM16 mix. The WPF recording flow now inspects available streams, lets the user select one or several tracks, remembers the choice for the exact meeting/file revision, and passes those indices to the local sidecar; live capture remains pending.
**Scope:** optional DayBell Windows capability. PersonalHub's existing server-side recording pipeline remains the default and authoritative processing path.
**Related:** [Windows architecture](ARCHITECTURE.md), [roadmap](ROADMAP.md), [PersonalHub audio/client contract](https://github.com/whobscr/personal-hub/blob/main/docs/audio/WINDOWS_CLIENT_CONTRACT.md).

## 1. Product boundary: two independent processing modes

### Default route — existing server processing

- This remains the default when the Windows local-GPU option is disabled.
- DayBell uploads the original recording using the existing PersonalHub media API.
- PersonalHub performs its existing server-side media preparation, CPU Whisper transcription, diarization/speaker processing, durable scheduling, checkpoints, and subsequent AI analysis.
- This route must continue to work exactly as it does today.

### Optional route — local Windows processing

- The user explicitly enables local processing in Windows settings. The current route uses faster-whisper small on CPU int8, pyannote diarization through the cross-process GPU lease manager with CPU fallback, and ECAPA embeddings on CPU to match PersonalHub preprocessing. GTX 1650 quality/performance still requires physical-device validation.
- DayBell processes the recording locally. The original audio is not uploaded after a successful local run.
- The client sends PersonalHub only the completed transcript, timed segments, recording-local speaker turns, speaker embeddings and any confident profile matches. It never uploads the original audio on a successful local run. New canonical profiles are not silently enrolled: unconfirmed embeddings are stored with transcript speakers until the user explicitly assigns an identity.
- PersonalHub remains the source of truth for shared meetings, transcripts, and speaker profiles, and continues to run the existing asynchronous Qwen/meeting-intelligence analysis over the submitted transcript.
- This is an optional client-side capability, not a replacement for or migration of the server pipeline.

The route is selected per recording and persisted in local job metadata. Never process one recording through both routes automatically after successful completion. Use idempotency keys to protect retries.

## 2. Mode selection, capability detection and fallback

The local-GPU setting is an opt-in preference, not a guarantee that every recording can be processed locally.

Before accepting a local job, check supported Windows architecture/runtime, model files and checksums, disk space, CUDA/GPU and driver compatibility, available VRAM/RAM, selected model compatibility, and required Hugging Face access/consent for pyannote.

If local processing is disabled, unavailable, or fails before a DPAPI-protected result is durably saved, the client asks for confirmation before using the existing server upload path. Preserve the source recording until the selected route reaches a durable terminal state. The fallback must be explicit in job state and observable to the user. Do not silently upload audio after a successful local result.

A network outage after local transcription must not discard the transcript. The client stores the structured result under LocalAppData protected with Windows DPAPI and retries with the same idempotency key when the user selects the same unchanged recording again. The Hugging Face token required for gated pyannote Community-1 access is separately protected with DPAPI CurrentUser and is passed only to the local sidecar. A previously completed or pending local job remains bound to the local route even if the user later disables local processing or removes the Whisper model. The server must not receive the original audio in this successful local route.

## 3. Shared local audio engine

Both supported client workflows use the same local processing engine:

1. **Live capture:** capture selected microphone input and/or Windows system audio using WASAPI loopback, feed audio to a streaming ASR engine, and progressively update the transcription window.
2. **Post-recording processing:** the sidecar can inspect audio streams through PyAV and decode one or more explicitly selected streams into a temporary mono 16 kHz PCM16 WAV. Selected streams are aligned using media timestamps and averaged where they overlap to reduce clipping. Faster-whisper, pyannote and ECAPA all use this same prepared waveform. The WPF flow presents the discovered tracks before local processing. A saved selection is reused only for the same meeting and unchanged file revision; a changed file is inspected and selected again. If no selection exists, the sidecar's default stream is preselected.

Keep capture, media preparation, ASR, diarization, speaker embedding, profile matching, persistence, and PersonalHub upload independently testable. Do not put Python model execution inside the WPF process.

A separately managed local processing service is the preferred integration boundary: WPF/.NET communicates through a versioned local protocol (for example, named pipes with JSON messages); the Python runtime owns FFmpeg and the Python ML stack. Keep process lifecycle, cancellation, health checks, and protocol versioning explicit.

## 4. Live transcription window

The tray menu exposes the Живая транскрибация command. The window requires the opt-in local processing setting, the isolated ML environment, and the installed Russian T-one streaming model.

- WASAPI captures the default communications microphone and/or the default Windows render endpoint in loopback mode. System loopback captures all audio played through that output device; it cannot isolate a particular application.
- Each selected source is converted to mono float32 at 16 kHz. When both are enabled, frames are mixed locally and sent to a persistent Python sidecar session as bounded 100 ms chunks.
- The sidecar owns one sherpa-onnx T-one CTC streaming recognizer per live session. It emits provisional text while an utterance is active and finalizes/reset the stream at detected endpoints. In parallel, a lightweight energy VAD collects speech utterances and submits ECAPA-TDNN embedding inference to a single background CPU worker; the worker clusters embeddings into provisional session-local speaker IDs and the client polls updates without blocking the ASR request path. The live window shows a timestamped speaker timeline and allows the user to rename each provisional speaker label. Finalized streaming ASR utterances are timestamped against the same audio clock and are annotated with the nearest matching provisional speaker segment; if ECAPA completes after the text endpoint, the existing transcript line is updated when the speaker result arrives. Renaming a speaker updates both the timeline and its attributed transcript lines. Attribution is approximate because streaming ASR does not provide word-level timestamps. These labels are local hints only: they are not uploaded or treated as canonical identities, and the final post-stop pyannote/ECAPA pass remains authoritative for transcript turns and PersonalHub profile matching. The streaming speaker tracker requires the installed SpeechBrain model/cache and may emit no label until a sufficiently long speech segment has ended. Stopping flushes the recognizer tail and waits up to 15 seconds for queued ECAPA work before the sidecar exits, so completed speaker updates for the final utterance are returned without allowing a stalled model download to block Stop indefinitely.
- The UI supports start, pause/resume, stop, automatic scrolling, elapsed timestamps on finalized utterances and copy. Pause stops WASAPI capture but retains the recognizer state; stop closes the recognizer session.
- Live ASR runs with sherpa-onnx CPU provider. The selected microphone/system mix is simultaneously written to a local mono 16 kHz PCM16 WAV. On explicit stop, DayBell runs the existing final faster-whisper + pyannote Community-1 + SpeechBrain ECAPA pipeline against that WAV, matches owner-scoped PersonalHub speaker profiles, and submits only the structured transcript/speaker result to the selected meeting through `/local-results`. PersonalHub revalidates profile matches and enqueues its existing asynchronous Qwen job. Raw live audio is never uploaded. The WAV is deleted after successful submission; if submission is pending, the DPAPI-protected structured result and source WAV are retained for retry. If local inference fails before a durable result exists, the WAV is retained and is never silently routed to server upload.
- The live session uses a long-lived JSON-lines connection over redirected standard input/output; ordinary one-shot worker operations remain unchanged. The worker protocol version remains 1, and the runtime implementation version is 0.10.0. Live sessions require an explicit PersonalHub meeting selection and use the exact same captured mixed audio for streaming display and final diarization/transcription. If final processing or submission fails, the closed WAV remains under `%LOCALAPPDATA%\\DayBell\\live-recordings`; the live window scans this directory on next open, restores the meeting association from the filename and exposes a retry action.

## 5. ASR: live recognition versus final transcript

Use separate ASR roles where appropriate:

- **Live ASR:** a genuinely streaming or incremental recognizer that accepts short audio frames and emits provisional/final text with low latency. sherpa-onnx with a Russian streaming model such as T-one is an initial candidate to benchmark, not a locked dependency. Verify language coverage, licence, accuracy on Russian meeting speech, latency, CPU/GPU backend, and Windows packaging before adoption.
- **Final ASR:** retain faster-whisper for high-quality post-recording transcription unless benchmark results justify a change. It can process audio in chunks, but it is not a native token-by-token streaming recognizer. A rolling-window implementation may be used for interim display only if provisional text is reconciled against final segment output.

The live window must distinguish provisional text from finalized segments. Chunk/window overlap, timestamp correction, and deduplication are required to avoid missing or repeating words at boundaries. The final pass may correct live wording and timestamps.

Do not assume the live ASR model and final Whisper model must use the same hardware backend. A small ONNX streaming model can run on CPU while Whisper/pyannote/ECAPA use the GPU in controlled, non-overlapping resource windows.

## 6. Diarization and shared speaker profiles

The local route should use the same model families and compatible preprocessing as the server-side speaker system:

- **pyannote.audio** for recording-local diarization and speaker turns;
- **SpeechBrain ECAPA-TDNN** for speaker embeddings;
- the shared PersonalHub speaker-profile database for matching known speakers.

The client must not invent a global identity from a recording-local diarization label. SPEAKER_00 and similar labels are scoped to one recording. A global profile match is allowed only when the similarity threshold and separation margin meet the server-defined policy. Otherwise the speaker remains unknown or awaits manual assignment.

### Local profile cache and matching

- PersonalHub is authoritative for owner-scoped speaker profiles.
- Windows obtains the owner-scoped profile embeddings through the authorized, versioned cache endpoint for each new local recording. The profile vectors are held only in the sidecar request memory and are not persisted as a second cache.
- Match locally using compatible ECAPA embeddings and preprocessing metadata.
- Include the compatible model/version/preprocessing metadata and proposed canonical profile ID in the result. PersonalHub independently reruns its 0.55 cosine threshold and 0.08 best-vs-second-best margin policy before accepting the link.
- Manual corrections must be represented explicitly and must not silently enroll or rewrite a global profile.

### New profiles created by Windows

When local processing produces a new recording-local speaker, its embedding is submitted with the transcript but is not automatically enrolled as a canonical profile. Only after the user explicitly assigns a name or existing profile should the client confirm enrollment. For confirmed enrollment:

- create a stable client-generated idempotency identifier;
- include embedding vector(s), display name/label if provided, enrollment/confirmation state, provenance, and model/preprocessing metadata in the result submission;
- submit new profile material together with the transcript/result payload (or as an atomic linked upload in the same logical operation);
- PersonalHub validates owner scope, model compatibility, consent/confirmation, dimensions, and duplicate/idempotency state before updating its canonical speaker database;
- after server acceptance, reconcile the returned canonical profile identity/status into the local cache.

Embeddings are sensitive biometric data. Use TLS in transit, strict owner authorization, protected storage, no logging of vectors, explicit user confirmation/consent, and deletion semantics. Never upload raw enrollment audio as part of this contract unless a separate explicit product decision authorizes it. Do not transmit embeddings that cannot be interpreted because model or preprocessing metadata is missing.

## 7. Result submission to PersonalHub

For a successful local run, submit only structured results and speaker-profile data, never the source audio:

- meeting/occurrence identity and client-generated idempotency key;
- transcript language and final text;
- segments with absolute start/end timestamps and text;
- recording-local speaker identifiers and diarization turns, including overlap/uncertainty;
- segment-to-recording-local-speaker links;
- matched canonical speaker-profile IDs, match method/score and manual overrides;
- newly confirmed profile embeddings and their metadata;
- ASR, diarization and embedding model identifiers/versions, preprocessing configuration, and processing provenance.

The structured result endpoint and schema are implemented in PersonalHub. The Windows recording UI now routes enabled local jobs through faster-whisper, pyannote and SpeechBrain, persists an encrypted structured payload, and submits transcript segments, recording-local speakers/turns, embeddings and compatible profile matches without uploading audio. The sidecar exposes `audio.inspect` and `audio.prepare` operations and accepts selected stream indices for `audio.transcribe`; WPF selection controls and persistence of a per-recording track choice are not yet wired. PersonalHub revalidates every profile match and remains authoritative. The API must support idempotent retries and must not create duplicate transcripts, speaker profiles, samples, or meeting-intelligence jobs. A successful result submission should persist transcript/profile changes and enqueue the existing asynchronous AI analysis without making the client wait for Qwen inference.

## 8. GPU and model resource management

The reference benchmark device includes a Windows laptop with NVIDIA GTX 1650 4 GB VRAM; this is a benchmark target, not a guarantee that every model combination fits.

- Implement one GPU resource manager for Whisper, pyannote and ECAPA.
- Avoid loading all large models into VRAM simultaneously.
- Measure peak VRAM/RAM and latency on representative recordings.
- Permit CPU execution for compatible components when VRAM is insufficient.
- Prefer streaming ASR on CPU/ONNX if that leaves VRAM available for final inference.
- Never assume model download size equals runtime memory usage.
- Surface a clear reason when local processing is unavailable or falls back to server processing.

## 9. Model lifecycle and settings

Windows settings expose the opt-in local processing checkbox, isolated runtime/model lifecycle controls, GPU diagnostics, and a DPAPI-protected Hugging Face token field for gated pyannote Community-1 access. The user must accept the model terms on Hugging Face before the first local diarization run. Explicit speaker naming/enrollment controls, detailed model download progress/cancellation, and multi-track selection remain pending.

Store DayBell-owned Whisper/T-one model weights under %LOCALAPPDATA%\\DayBell\\models and pyannote/ECAPA Hugging Face artifacts under the isolated %LOCALAPPDATA%\\DayBell\\hf-cache (HF_HOME), never in another application's shared cache.

Disabling local processing stops accepting new local jobs, allows active work to reach a safe checkpoint or be cancelled cleanly, and removes DayBell-managed model weights. It must not delete user transcripts, speaker-profile data, local job history, or the shared Python/runtime installation. Validate model files before activation; downloading a replacement must not destroy the currently usable model until the new copy passes integrity checks.

Store Hugging Face credentials using Windows-protected secret storage (DPAPI). Model terms and gated access requirements must be accepted by the user where applicable.


## 9.1 Per-stage model and machine settings

The Windows client exposes a separate **Models and performance** tab. It persists separate model/device preferences for live ASR, final Whisper, pyannote diarization and SpeechBrain ECAPA, plus CPU thread count, VRAM budget target, Whisper batch size/compute type and CPU fallback preference. The settings file remains backward-compatible with older installations.

The live streaming stage now consumes its selected model, device and CPU thread count. T-one is currently the only live ASR model and is CPU-only; unsupported model/device selections are rejected before capture starts. Final Whisper, diarization and ECAPA selections are stored for the next execution-adapter integration step; do not assume they are active until their runtime calls explicitly consume them. Changing settings does not download model weights.

## 10. Live transcription window — implemented baseline and remaining work

The separate tray window now requires an explicit meeting selection and explicit Start action. It captures the selected microphone/system sources, records the mixed stream locally, displays streaming provisional/final text, and on Stop performs the final local Whisper/pyannote/ECAPA pass before submitting the structured result to PersonalHub. A pending submission can be retried from the window; the original WAV is retained until the result is accepted. No audio is uploaded.

The live window also performs provisional incremental speaker segmentation: an energy VAD collects utterances and a background CPU ECAPA worker assigns session-local speaker labels without blocking streaming ASR. Finalized streaming utterances are attributed to the nearest overlapping provisional speaker interval; late speaker results update the corresponding transcript line, and renaming a provisional speaker updates its timeline and transcript labels. This attribution is approximate because T-one has no word-level timestamps. The provisional labels are not canonical and are not uploaded; final post-session pyannote/ECAPA diarization remains authoritative. Active live WAV recordings are now crash-recoverable: every 100 ms PCM frame is flushed to disk before the RIFF/data length checkpoint is flushed, so the file remains a valid readable WAV if the process or machine terminates unexpectedly. On the next window open, DayBell validates and repairs the WAV header, drops only a possible incomplete trailing PCM16 byte, and offers the preserved audio for the existing final Whisper/pyannote/ECAPA pipeline and PersonalHub submission. Multiple pending files are handled oldest-first, one at a time. This recovers the captured audio, not the in-memory sherpa recognizer state or provisional live transcript; the final transcript is reconstructed from the complete recovered WAV. Users can select a specific active Windows microphone and render endpoint, or retain the Windows default for either source. Each source is converted to mono 16 kHz independently. The mixer targets 200 ms of buffered audio per source (with a 2-second hard cap) and applies a smoothed, bounded (±0.5%) adaptive resampling correction based on queue depth, preventing independent device clocks from gradually overrunning or starving the mixed stream during long sessions. When one selected source has no packets, it contributes silence without attenuating the other active source. This is queue-based clock-drift compensation, not hardware-clock timestamp synchronization; initial endpoint latency and device-specific resampling quality still require real-device validation. Closed recordings awaiting final processing or submission are rediscovered on window reopen and can be retried. Final diarization remains post-session and can take several minutes; it does not block the streaming ASR loop.

## 11. Durability, privacy and acceptance criteria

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

## 12. Implementation status

Implemented in the Windows client: persisted opt-in preference (disabled by default), isolated sidecar process boundary, JSON-lines protocol v1, private signed pip-capable CPython bootstrap, allowlisted T-one model lifecycle, NVIDIA/PyTorch diagnostics, SQLite job index, and a separately managed pinned ML virtual environment. The ML installer provisions PyTorch 2.11.0 + CUDA 12.6 and torchaudio 2.11.0 + CUDA 12.6, faster-whisper 1.2.1, sherpa-onnx 2.0.3, pyannote.audio 4.1.1, SpeechBrain 1.1.2, TorchCodec 0.17.0, CTranslate2 4.9.1, NumPy 2.2.6 and SoundFile 0.13.1. It runs pip consistency checks and import/version smoke tests. Post-recording local inference, OBS multi-track selection, live streaming ASR/WASAPI capture with selectable microphone/render endpoints and adaptive per-source clock-drift correction, local WAV persistence and crash recovery, meeting selection, final live-session diarization/ECAPA and structured PersonalHub result submission are implemented in the Windows client. The live window also shows provisional session-local speaker labels and attributes finalized utterances to them using audio-clock intervals; final diarization remains post-session and authoritative. CUDA PyTorch availability and actual model memory/latency must be validated on the target GTX 1650. faster-whisper remains CPU-configured pending CTranslate2/cuDNN compatibility testing; the T-one streaming recognizer remains CPU-only. Gated pyannote model weights/token acceptance and FFmpeg shared-library provisioning are separate pending steps.

## 13. Remaining implementation order

1. Validate selected-device capture, queue-based drift correction, initial microphone/loopback alignment, resampling quality, long-running memory behavior, live speaker attribution, latency and recognition quality on the target Windows machine.

Do not mark any capability implemented until its code, tests, Windows packaging and real-device behavior have been verified.


## 14. GPU resource arbitration

The sidecar exposes a GPU resource manager that queries live PyTorch CUDA availability and `mem_get_info` rather than trusting the GPU's nominal VRAM. It applies a 512 MiB safety reserve and caps DayBell's planned allocation at 75% of total VRAM. Initial model-role estimates are 2048 MiB for final Whisper, 1536 MiB for diarization, 768 MiB for speaker embeddings and 512 MiB for streaming ASR; these are conservative planning defaults, not measured model footprints, and can be overridden by the caller.

CUDA leases are serialized across DayBell worker processes with a DayBell-owned lock file and within a process with a thread lock. The manager rechecks free VRAM after obtaining the lease, falls back to CPU when the budget is insufficient (unless fallback is explicitly disallowed), and calls `torch.cuda.empty_cache()` after a CUDA lease. CPU leases do not reserve the GPU lock. The Windows settings page exposes a diagnostic showing GPU availability, free/total VRAM and a sample diarization execution plan.

This manager is the resource-arbitration primitive for the final Whisper/pyannote inference pipeline; live T-one streaming ASR currently uses the sherpa-onnx CPU provider and does not acquire a CUDA lease. Actual model load/unload boundaries, measured peak memory, GPU contention with other applications, and GTX 1650 end-to-end performance remain to be validated on the target machine.
