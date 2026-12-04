# Live audio: observed problems and improvement backlog

> **Status:** temporary engineering notes. This document collects issues found during live-transcription testing and code review. Proposed fixes are not implemented unless explicitly stated.
>
> **Scope:** live audio capture, streaming ASR, live diarization, speaker attribution and their relationship to final recording processing. The final WAV and post-recording processing remain the reference result.

## Implementation status (feature branch)

- **Implemented, pending physical Windows validation:** an opt-in experimental mode captures synchronized microphone and loopback frames separately, stores them as left/right channels in a standard stereo PCM16 WAV, and runs WebRTC AEC3 before live recognition. The default mono recording mode is unchanged.
- **Dependency:** the private Live runtime profile now pins `pywebrtc-audio==0.2.0`; install/update that profile from Local audio settings to obtain the Windows x64 WebRTC bindings.
- **Not yet solved:** ASR-segment-to-speaker timestamp alignment, live ECAPA matching with PersonalHub profiles, robust cross-window cluster stabilization, source-specific independent ASR streams, end-to-end queue/drop observability, and AEC in final/offline processing.
- See [experimental AEC mode](EXPERIMENTAL_AEC_MODE.md) for recording layout, playback behavior, signal flow, limitations and the test checklist.

## 1. Context and observed symptoms

During a test call lasting approximately 36 minutes with one remote interlocutor, the live transcript showed several quality problems:

- Text from different speakers was sometimes merged or attributed to the wrong speaker.
- A third speaker appeared even though only one remote interlocutor was expected.
- Speaker assignments were unstable and did not consistently reflect the actual conversation.
- The final/offline speaker-identification path recognizes the user's configured voice profiles noticeably better than the live path. In the tested setup, live recognition did not identify the user's profile.

These are observations from a test session, not quantified quality metrics. Reproduce them with saved recordings before and after each change.

## 2. Confirmed implementation gaps and likely causes

### 2.1 Live diarization does not use known speaker profiles

**Observed:** the live path does not recognize the user's configured voice profile, while final processing performs substantially better.

**Code-level finding:**

- Final processing extracts speaker embeddings using SpeechBrain ECAPA-TDNN (speechbrain/spkrec-ecapa-voxceleb) with the personalhub-ecapa-v1 preprocessing contract.
- The live diarizer uses DIART with pyannote Community-1 segmentation and embedding components for recording-local speaker clustering.
- The live path does not load speaker profiles from PersonalHub, calculate ECAPA embeddings for profile comparison, or apply the canonical profile-match threshold/margin.
- LiveSpeakerUpdate.Similarity is parsed by the C# client, but the live Python worker does not currently populate it.
- PersonalHub is authoritative for canonical profile matching in the documented local/final processing contract. Do not assume the live client can perform profile matching until a compatible API/cache contract is designed.

**Recommended solution:**

1. Keep DIART responsible for detecting speaker turns and creating session-local speaker clusters.
2. Add a separate live speaker-identification stage based on the same ECAPA model and preprocessing contract as final processing.
3. Obtain authorized profile data through an agreed PersonalHub contract; cache it for the duration of a session rather than requesting it for every audio frame.
4. Compare only compatible ECAPA embeddings. DIART/pyannote embeddings and ECAPA embeddings belong to different feature spaces and must not be compared directly.
5. Run matching only on sufficiently long, clean, non-overlapping speech segments. Accumulate evidence across multiple observations; do not identify a person from a very short utterance.
6. Apply the server-defined threshold and separation margin, and leave the speaker unknown when confidence is insufficient.
7. Keep this stage optional and resource-bounded. Benchmark CPU use and latency before enabling it by default.

**Acceptance checks:** the live path identifies an enrolled speaker across multiple utterances; short/noisy segments remain unknown rather than producing false matches; an unregistered speaker is not forced into an existing profile.

### 2.2 ASR text is assigned to the latest diarization update, not its time interval

**Code-level finding:** LiveTranscriptionWindow.ApplyUpdate() selects the speaker update with the greatest EndSeconds, stores its label as the active speaker, and applies that label to incoming final ASR text. The text is therefore not matched to speaker turns by overlapping timestamps.

This can attach a whole recognized phrase to the wrong speaker when a speaker change occurs near the end of the phrase, when diarization updates arrive late, or when several speaker turns are returned together.

**Recommended solution:**

1. Preserve timestamps for finalized ASR segments (and word timestamps if the recognizer can provide them).
2. Keep diarization turns as timestamped intervals on the same session timeline.
3. Assign each ASR segment to the speaker interval with the strongest temporal overlap, not to the most recently received update.
4. If a phrase overlaps a speaker boundary or multiple speakers, split it when reliable word timings are available; otherwise mark attribution as uncertain instead of guessing.
5. Handle late diarization updates by allowing recent transcript segments to be reconciled for a bounded time window.

**Acceptance checks:** phrases spanning a speaker change are not assigned wholesale to the last speaker; late updates can correct recent attribution; uncertain overlaps remain explicitly uncertain.

### 2.3 Microphone and system audio are mixed before recognition

**Previous code-level finding:** the original implementation combined microphone and system/loopback audio into a single mono 16 kHz stream before live processing.

**Current implementation:** WASAPI now publishes synchronized source-separated frames. In the experimental mode, the original channels are also persisted as a stereo WAV (left = microphone, right = loopback). AEC cleans the microphone signal before the two sources are combined for the existing single live ASR/DIART stream. This preserves the raw sources but does not yet provide two independent source-labelled ASR streams.

**Remaining recommended work: keep source identity through ASR/diarization and use it as a diarization hint.**

- Keep microphone and system loopback as separate streams with a shared monotonic timeline and explicit sample positions.
- Feed the system-audio track to ASR/diarization as the remote-call reference.
- Feed the microphone track through echo cancellation and then to ASR/diarization as the local-speaker reference.
- Preserve the original separate tracks in the recording where practical; do not discard the source recording path.
- Treat source identity as a strong hint, not an unconditional speaker identity: remote audio can leak into the microphone, and local speech can be routed into loopback by device/application settings.
- Add source-aware overlap and duplicate detection before considering a speaker turn genuinely new.

**Acceptance checks:** remote speech is not routinely duplicated as a second speaker from microphone leakage; local speech remains available; source timing remains aligned through buffering and resampling.

### 2.4 Acoustic echo cancellation is not present in the live capture path

**Problem hypothesis:** when speakers are played through loudspeakers, their sound can enter the microphone after passing through the room and microphone. The call application may already suppress some echo for its own outgoing call signal, but this does not guarantee that the separate WASAPI microphone capture received by DayBell is echo-free.

**Current implementation:** the opt-in experimental mode uses WebRTC AEC3 through the pinned `pywebrtc-audio` Python binding. It feeds synchronized microphone capture and loopback render-reference frames to AEC3. The first experiment enables AEC only; noise suppression and AGC remain off. The raw stereo recording is preserved unchanged.

**Remaining work:** physical-device A/B validation, delay/convergence tuning, double-talk validation and deciding whether the experimental mode is safe enough to promote. AEC is not yet applied to final/offline processing.

1. Use loopback as the AEC render/reference signal and microphone as the capture signal.
2. Evaluate a mature adaptive AEC implementation such as WebRTC AEC3 rather than implementing sample-by-sample subtraction.
3. Ensure both streams have a shared clock/timeline; account for render/capture delay, drift, buffering and sample-rate conversion.
4. Run AEC on CPU and measure its latency/CPU cost on the target Windows laptop.
5. Keep the unprocessed microphone signal available for diagnostics and A/B testing.
6. Detect or configure headphone use so AEC does not unnecessarily damage clean microphone speech.
7. Validate double-talk (local and remote participants speaking simultaneously), changing playback volume, room/device changes and residual echo.

**Important:** this is a proposed investigation, not an implemented feature. AEC3 integration and its Windows/Python packaging compatibility must be verified before selecting the final integration point.

**Acceptance checks:** remote playback leakage in the processed microphone is measurably reduced without suppressing the user's own voice or damaging double-talk.

### 2.5 Live and final processing use different pipelines

**Code-level finding:**

- Live ASR uses the streaming sherpa-onnx T-one recognizer.
- Live diarization uses DIART / Community-1 streaming windows.
- Final processing uses faster-whisper, pyannote Community-1 and SpeechBrain ECAPA embeddings.

The live result is therefore a low-latency preview, not an equivalent execution of the final pipeline. Differences in recognition and speaker assignment are expected, but live attribution still needs to be internally consistent.

**Recommended solution:**

- Keep the live path explicitly best-effort and do not treat it as the authoritative transcript.
- Reconcile the final transcript and diarization against the persisted source recording.
- Share compatible audio normalization, timestamps and speaker-profile contracts where possible.
- Document which live results are provisional and which final results supersede them.

### 2.6 Live diarization stability and window aggregation need stronger validation

**Code-level finding:** the live DIART worker processes overlapping five-second windows at a 0.5-second step with a one-second latency configuration. It maps DIART cluster labels to display labels, but the application does not currently provide a robust cross-window speaker identity stabilization layer.

**Risks to test:** cluster label churn between windows, duplicate/fragmented turns, short interjections, overlapping speech, and false speakers caused by echo or noisy audio.

**Recommended solution:**

- Aggregate and reconcile turns across overlapping windows before publishing stable speaker updates.
- Keep internal cluster IDs separate from display labels and canonical PersonalHub profile IDs.
- Apply conservative merge/split rules supported by embedding similarity and temporal continuity.
- Do not merge clusters solely because their display labels or numeric suffixes happen to match.
- Expose uncertain speaker changes instead of manufacturing a confident new identity.

### 2.7 Backpressure and dropped audio need end-to-end observability

**Code-level finding:** the live ASR and diarization paths use bounded queues and have different failure behavior. The diarization queue can reject input when full; live diarization is best-effort and can be disabled after an error. This protects the ASR/capture path from waiting indefinitely, but it can create gaps in speaker updates.

**Recommended solution:**

- Attach sequence numbers and capture timestamps to audio frames.
- Track queue depth, oldest-frame age, dropped/rejected frames, processing duration and diarization gaps.
- Surface a diagnostic warning when live diarization falls behind or stops, without stopping the independent WAV recording.
- Define explicit recovery behavior after a gap; do not silently treat discontinuous audio as a continuous timeline.
- Keep queues bounded. Do not solve latency by allowing unbounded memory growth.

### 2.8 Audio resampling and preprocessing require quality validation

**Code-level finding:** the live capture path converts audio to mono 16 kHz, and the current conversion uses a simple linear interpolation resampler. The live path does not currently have a complete, validated per-source AEC/noise-suppression/VAD chain.

**Recommended solution:**

- Benchmark a proper anti-aliased resampler against the current implementation.
- Keep channel selection/downmixing explicit and consistent between mic and loopback.
- Evaluate per-source VAD and optional noise suppression after source separation.
- Avoid adding multiple audio filters without measuring their effect on Russian speech recognition and speaker embeddings.

## 3. Suggested implementation order

The order below minimizes the risk of tuning diarization on top of a corrupted or ambiguous input signal.

1. **Make source capture observable and separable:** preserve mic and loopback independently, synchronize timestamps, and add queue/drop diagnostics.
2. **Fix transcript-to-speaker alignment:** use ASR segment timestamps and diarization intervals instead of the latest speaker update.
3. **Evaluate AEC:** run controlled A/B recordings with and without WebRTC AEC3; keep it behind an experimental setting until validated.
4. **Stabilize live diarization:** reconcile overlapping windows, cluster churn, short turns and uncertain attribution.
5. **Add live ECAPA profile identification:** agree on the PersonalHub profile-data contract, then implement compatible ECAPA extraction/matching with conservative confidence handling.
6. **Build repeatable quality tests:** compare live output and final output against manually annotated reference recordings.

Do not combine all changes into one large rewrite. Each stage should have tests and before/after recordings so regressions can be isolated.

## 4. Regression and quality test matrix

| Scenario | What to verify |
|---|---|
| One local + one remote speaker, headphones | No phantom speaker; correct local/remote attribution |
| One local + one remote speaker, loudspeakers | Echo is reduced; remote voice is not duplicated as a new speaker |
| Remote participant speaks continuously | No cluster churn or fragmented identity |
| Local and remote speakers interrupt each other | Both voices survive; attribution follows timestamps |
| Short acknowledgements and interjections | No false new speaker from very short samples |
| Three or more remote participants | Stable distinct session-local clusters |
| Long pauses and silence | No stale active-speaker label applied to later text |
| Different microphone gain / playback volume | Stable AEC and speaker matching |
| Audio-device change during a session | Explicit recovery or visible failure; no silent timeline corruption |
| Queue saturation / slow GPU inference | Bounded memory, visible gaps/diagnostics, recording remains intact |
| Enrolled user profile | Live ECAPA match agrees with final/canonical profile match |
| Unknown speaker / noisy speech | Unknown remains unknown; no forced false match |
| Long session (30–60 minutes) | No accumulating latency, memory growth or timestamp drift |

Track at least: ASR word error rate, diarization error rate, speaker-attribution accuracy, false-speaker count, profile false-accept/false-reject rates, end-to-end live latency, queue drops/gaps, CPU/RAM/VRAM usage.

## 5. Boundaries and safety requirements

- The independent source recording remains the recovery and final-processing source of truth.
- Live ASR/diarization failures must not stop or corrupt WAV capture.
- Do not upload raw audio or speaker embeddings to a new endpoint without an agreed PersonalHub contract and explicit privacy/security review.
- Speaker embeddings are sensitive biometric data: protect them in transit and at rest, scope them to the authenticated owner, avoid logging vectors, and require appropriate user consent/confirmation.
- Do not compare embeddings produced by different model families or preprocessing contracts.
- Do not claim hardware validation based solely on CI tests.
- Keep the existing final/offline processing path working while the live path is improved.

## 6. Related documentation

- [Current repository status](../CURRENT_STATUS.md)
- [Local audio processing architecture and contracts](../features/local-audio-processing.md)
- [PersonalHub Windows audio contract](https://github.com/whobscr/personal-hub/blob/main/docs/audio/WINDOWS_CLIENT_CONTRACT.md)


## 7. Implemented timeline and queue-observability foundation

The live runtime now maintains a sample-count-based session timeline for accepted 16 kHz frames. DIART turns are indexed by their timestamp intervals; overlapping outputs from adjacent DIART windows are coalesced. Final T-one utterances are attributed only when one speaker has sufficient temporal coverage and a clear lead over competing speakers. Ambiguous or insufficiently covered utterances remain unattributed. The Windows UI no longer labels final text with the most recently received DIART event; partial text is also shown without a potentially stale speaker label.

The live DIART worker exposes submitted/processed frame counts, queue depth, rejected frames, worker liveness and worker error in each live response. Its queue remains bounded; a full queue is reported as a rejection and is not silently treated as successfully processed audio.

**Important limitations of this first implementation tranche:**

- DIART is asynchronous. This version attributes against turns available when the ASR endpoint is emitted; it does not yet revise an already displayed utterance when a late DIART window completes. The next tranche must add bounded late-result reconciliation.
- Source-separated mic/loopback capture and stereo WAV are implemented, but live ASR still consumes the current combined/AEC-processed stream. Independent source-labelled ASR streams are not yet implemented.
- Live ECAPA matching against the PersonalHub profile-cache endpoint is not yet implemented. The server contract exists; the Windows client must add authorized cache retrieval, compatible embedding extraction, conservative matching and result submission.
- DIART cluster identity is still recording-local. Cross-window cluster reconciliation beyond overlapping-turn coalescing remains to be implemented and validated.
- These changes are algorithmically unit-testable, but AEC/diarization quality and long-session drift still require physical Windows testing.
