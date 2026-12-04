# Live audio: implementation status and validation plan

> **Status:** implementation is on the current feature branch. The items below describe code paths and their limits; they are not claims of measured recognition quality. The final WAV and post-recording processing remain authoritative.

## 1. What is implemented

### Source-separated live recognition

- WASAPI emits synchronized 16 kHz microphone and system-loopback frames with source-enabled flags and a shared capture timeline.
- The Python sidecar owns one T-one recognizer model and creates an independent sherpa stream for each active source. Mic and loopback are never mixed before live ASR.
- Live DIART uses one GPU worker/model instance, but maintains independent rolling windows and absolute sample positions for microphone and system.
- With experimental AEC enabled, WebRTC AEC3 receives microphone capture plus synchronized loopback render reference. Only the microphone ASR/DIART input is cleaned; the system stream remains separate and the WAV retains the original source samples.
- The default WAV remains mono/mixed. The opt-in AEC mode records the unprocessed microphone and loopback as left/right stereo PCM16.

### Timestamp-based speaker attribution

- Every source has its own sample-count timeline. The sidecar carries final ASR start/end times and source identity to the WPF client.
- If sherpa-onnx supplies token timestamps, the runtime uses their bounds for the utterance. Otherwise it falls back to the interval between consecutive ASR endpoints. This is utterance-level timing, not word-level alignment.
- DIART turns are stored as absolute timestamp intervals. Overlapping outputs from adjacent windows are coalesced by stable speaker ID.
- Final text is held until the DIART worker's processed-time watermark covers that utterance. If DIART falls more than ten seconds behind, fails, or is stopped, the text is released without a speaker rather than assigned to a stale/latest label.
- If one speaker does not clearly dominate the interval overlap, the phrase remains unattributed.

### ECAPA and PersonalHub profiles

- Live speaker embeddings use SpeechBrain ECAPA-TDNN (speechbrain/spkrec-ecapa-voxceleb) with the personalhub-ecapa-v1 preprocessing contract, 16 kHz mono input, 192 dimensions and L2 normalization. Crop policy follows PersonalHub: ignore clean segments shorter than 0.25 s, require at least 1.5 s total speech, select longest clean turns up to 30 s, encode 8 s chunks, then average normalized vectors.
- The WPF client retrieves the authenticated owner's compatible profile cache once when the live session starts through GET /v1/media/speaker-profiles/cache (media:read). The cache is passed to the sidecar for that session; no request is made per frame.
- ECAPA runs on CPU to avoid competing with DIART for the Windows GPU.
- Confirmed PersonalHub profiles are matched using the server policy: cosine similarity >= 0.55 and a best-vs-second-best margin >= 0.08.
- Speakers that do not match a profile are reconciled into recording-local clusters using a conservative 0.65 similarity threshold and 0.08 margin. This registry is shared across mic and loopback streams, so the same voice can retain one identity across both sources.
- Raw DIART labels are scoped to one inference window and are never reused as cross-window identities. If there is not enough clean, non-overlapping speech for an ECAPA embedding, the turn remains unknown.
- Live preview does not enroll profiles or upload embeddings. PersonalHub remains the canonical profile store; final local-result submission continues to use the existing server-side matching and idempotent API contract.
- If the cache endpoint is unavailable, the profile contract is incompatible, or the ECAPA model is not installed, the UI reports that identity matching is unavailable. Turns remain unknown rather than being forced into a profile.

### Queue backpressure and observability

- WAV recording has its own independent non-dropping queue.
- The live WASAPI preview queue is bounded. On saturation, it discards the oldest preview frame to keep latency bounded and increments a counter carried to the UI. Every frame also carries its absolute capture sample offset; ASR inserts bounded silence or resets its stream across a gap, while DIART resets its rolling buffer. Thus preview drops do not compress the speaker-attribution timeline.
- The DIART queue is bounded and also drops the oldest stale frame on saturation. The worker detects timestamp gaps, resets the affected source's rolling buffer, and never stitches discontinuous audio together.
- The live diagnostics expose submitted/processed/dropped frames, queue depth, per-source processed-time watermarks, worker state and worker errors. The WPF log reports capture-queue and DIART-queue drops.
- Queue saturation no longer silently disables the whole diarizer or blocks WAV recording.

## 2. Important limits

- Live ASR/DIART remains a best-effort preview. The final local/server processing path remains the authoritative transcript.
- ASR-to-speaker matching is at utterance level unless the streaming recognizer provides usable token timestamps. It does not split a sentence into words at a speaker boundary.
- The live path delays final text while waiting for DIART, up to a ten-second lag bound. After that bound it emits the text without attribution; it does not revise an already emitted phrase later.
- ECAPA matching is conservative and depends on clean speech of at least 1.5 seconds. Short interjections, overlapping speech, noisy turns and incompatible profile embeddings remain unknown.
- Anonymous local clusters use ECAPA similarity; this reduces DIART label churn but does not guarantee perfect diarization. Similar voices can still split or merge incorrectly.
- AEC is still opt-in and is not applied to final/offline processing.
- Live source streams are not automatically deduplicated when the same remote speech is acoustically present in both microphone and loopback. AEC should reduce this in loudspeaker scenarios, but this needs physical testing.

## 3. Validation still required on the actual Windows machine

No CI test can validate WASAPI device timing, room echo, AEC convergence, CUDA compatibility or recognition quality. Before promoting AEC or relying on live identity matching, test:

| Scenario | What to verify |
|---|---|
| Headphones, one local + one remote speaker | Separate source transcripts; local profile match; no stale speaker attribution |
| Loudspeakers, one local + one remote speaker | AEC reduces remote leakage in mic without suppressing local speech |
| Local and remote double-talk | Both sources remain intelligible; ambiguous overlap stays unassigned |
| Three or more remote speakers | ECAPA clusters remain stable across rolling DIART windows |
| Short acknowledgements/noisy speech | No forced profile match from insufficient samples |
| Mic or output device change | Source timeline restarts at the correct recording offset |
| Slow GPU / queue saturation | Drop counters increase; WAV remains complete; preview latency remains bounded |
| 30–60 minute recording | No accumulating timestamp drift, memory growth or unbounded queue |
| PersonalHub unavailable / missing media:read | Live recognition continues; known-profile matching is clearly unavailable |
| ECAPA model missing or incompatible cache | Unknown speakers remain unknown; no false global identity |

Track WER, diarization error rate, speaker-attribution accuracy, profile false-accept/false-reject rates, live latency, capture/DIART queue drops, CPU/RAM/VRAM and AEC latency.

## 4. Privacy and architecture boundaries

- Never log profile embeddings or raw audio samples.
- The live cache is owner-scoped and held only in the live sidecar process; it is not persisted as a second source of truth.
- Do not enroll a speaker automatically from a DIART cluster.
- Do not upload audio or embeddings as part of live preview.
- Preserve the original recording queue and existing PersonalHub server-processing route.
- The existing asynchronous PersonalHub meeting-intelligence job remains server-managed.
