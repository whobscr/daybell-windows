# Experimental live audio: source-separated capture and WebRTC AEC

> **Status:** opt-in AEC mode is implemented behind a checkbox. Source-separated live ASR/DIART is now used independently of this checkbox. Physical Windows/AEC validation is still required.

## Activation

In the live transcription window, enable **«Экспериментально: WebRTC AEC»** before starting the recording.

Both microphone and system audio must be selected. The source toggles are locked while this mode is recording so the AEC render reference cannot disappear mid-session. Device selection can still be changed.

The private Live runtime profile pins pywebrtc-audio==0.2.0. Install/update that profile from Local audio settings to obtain the Windows x64 WebRTC bindings. DayBell's private runtime is Python 3.11; the dependency is not installed into the global Python environment.

AEC runs on CPU. The first experiment enables echo cancellation only; noise suppression and automatic gain control remain disabled. WebRTC receives synchronized 100 ms microphone and loopback frames on the same 16 kHz timeline and estimates acoustic delay internally (stream_delay_ms=0).

## Recording format

The experiment writes one ordinary PCM WAV file:

| Property | Value |
|---|---|
| Container | RIFF/WAVE |
| Encoding | PCM signed 16-bit |
| Sample rate | 16,000 Hz |
| Channels | 2 |
| Channel 1 / left | Original microphone capture |
| Channel 2 / right | Original Windows loopback capture |

The source file intentionally stores the **unprocessed originals**. AEC changes only the live microphone recognition signal; it does not overwrite the recorded microphone channel. This keeps the recording useful for diagnosis and future reprocessing.

The default mode remains mono WAV with the mixed source. It still performs source-separated live recognition when both live sources are selected.

## Playback

The stereo experiment recording is a standard playable WAV. A normal stereo player sends the microphone channel to the left output and system audio to the right output. This is useful for source inspection, but it is not the most natural way to listen to the meeting.

For ordinary combined playback, create a separate mono listening copy (the original two-channel recording remains unchanged):

```powershell
ffmpeg -i "live-recording.wav" -ac 1 "live-recording-listen.wav"
```

The existing final-processing route decodes input through PyAV into mono 16 kHz working audio. It receives a downmixed source, not a separately AEC-cleaned microphone plus loopback. Final/offline AEC is not implemented.

## Replaying a saved stereo WAV through the live pipeline

The live transcription window also provides **«Прогнать WAV»**. It reuses the saved source-separated recording instead of opening the microphone or playing audio through Windows.

1. Keep the original stereo WAV. The replay accepts PCM16, 16 kHz, two-channel files only: left is microphone, right is Windows loopback.
2. Open the live transcription window and click **«Прогнать WAV»**.
3. Select the saved `live-….wav` file.
4. Leave **«С WebRTC AEC»** unchecked for the baseline run. T-one and DIART use the original microphone and system channels independently.
5. Run the same file again with **«С WebRTC AEC»** checked. WebRTC receives the left channel as capture audio and the right channel as its synchronized render reference; only the microphone stream is echo-cancelled.
6. Compare the two transcripts shown in the window. Each run is also saved as a separate UTF-8 text report in `%LOCALAPPDATA%\\DayBell\\live-replays` (the filename contains `aec-on` or `aec-off`). The replay does not upload, overwrite, or delete the selected WAV.

Frames are fed in 100 ms slices at live cadence to preserve the rolling DIART timing and avoid flooding its bounded queue. Processing therefore takes approximately the recording's duration, plus model overhead. Live T-one and DIART must be enabled in Local audio settings; the corresponding runtime profiles and models must be installed. If DIART cannot initialize (for example, CUDA/model dependencies are unavailable), the diagnostic journal reports that and T-one can still run when enabled.

This replay is specifically a re-entry into the **live** pipeline. It is not the existing final Whisper/pyannote batch route. A mono recording cannot be used for the AEC comparison because it has no separate synchronized render-reference channel.

## Live signal flow

```text
WASAPI microphone --------------------+----> original WAV channel 1
                                      |
                                      +----> WebRTC AEC3 capture input --+
                                                                         +--> cleaned mic
WASAPI loopback ----------------------+----> original WAV channel 2     |
                                      +----> WebRTC AEC3 render reference+
                                                                         |
                                      cleaned mic ----------------------+--> independent T-one / DIART stream
                                      original loopback --------------------> independent T-one / DIART stream
```

Without AEC, the two original source frames go directly to their own live streams. With AEC, only the microphone stream receives the cleaned signal; loopback remains its own independent stream.

The app does **not** play the recording back through Windows. It feeds the actual live WASAPI source buffers directly into AEC and live recognition. The separate WAV is recorded in parallel as the durable source of truth.

## Live speaker attribution and profiles

- Mic and loopback have independent T-one streams and independent DIART timelines.
- Final utterances are assigned to DIART turns by timestamp overlap after the worker's processed-time watermark covers the utterance.
- Live ECAPA uses the same model/preprocessing contract as PersonalHub. It loads the owner's compatible profile cache once per session and applies the canonical threshold/margin. Matching runs on CPU; DIART remains on GPU.
- Short or overlapping speech without a clean ECAPA crop remains unknown. Raw DIART window labels are never treated as persistent speaker identities.
- If PersonalHub profile cache or the ECAPA model is unavailable, live transcription continues but profile identity is disabled and the UI reports the reason.

## Current limitations and test requirements

- The live path remains a best-effort preview; final processing remains authoritative.
- T-one timestamps are used when available; otherwise the utterance interval is approximated from endpoint boundaries. Word-level speaker splitting is not implemented.
- The bounded preview/DIART queues drop stale frames on saturation and report counters. Absolute capture sample offsets preserve the timeline across preview drops; ASR bridges short gaps with silence and resets after long gaps, while DIART resets its rolling window. WAV capture has a separate non-dropping queue.
- The same remote voice can still appear in both mic and loopback when acoustic leakage exists. AEC should reduce this in loudspeaker scenarios, but it has not been validated on the user's actual devices.
- Final/offline processing does not apply AEC.
- Keep the checkbox opt-in until physical A/B tests confirm that local speech is not attenuated and double-talk remains intelligible.

Compare default and AEC modes with headphones and loudspeakers, single-speaker and double-talk cases, different playback volumes, device changes, and 30–60 minute sessions. Track AEC latency, live WER, speaker-attribution accuracy, queue drops and CPU/RAM/VRAM use.

## Rollback

Uncheck the experimental option. Source-separated live ASR/DIART remains active according to the Local audio settings; only WebRTC AEC and stereo recording are disabled. The default mono recording format is unchanged.
