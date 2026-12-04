# Experimental live audio: source-separated WAV and WebRTC AEC

> **Status:** implemented behind an opt-in checkbox; requires Windows hardware testing. This is an experiment, not the default recording mode.

## Activation

In the live transcription window, enable **«Экспериментально: раздельные каналы + WebRTC AEC»** before starting the recording.

Both microphone and system audio must be selected. The source toggles are locked while this mode is recording so the AEC render reference cannot disappear mid-session. Device selection can still be changed.

The local audio **Live** dependency profile now includes pinned `pywebrtc-audio==0.2.0`, which provides WebRTC AEC3 bindings and prebuilt Windows x64 wheels for supported CPython versions. DayBell's private runtime is Python 3.11. Installing/updating the Live profile through the existing Local audio settings installs this dependency; it is not installed into the global Python environment.

AEC runs on CPU. The first experiment enables echo cancellation only; noise suppression and automatic gain control remain disabled so their effects do not confound the AEC comparison. WebRTC receives 100 ms microphone and loopback frames on the same 16 kHz timeline and estimates the acoustic delay internally (`stream_delay_ms=0`).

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

The source file intentionally stores the **unprocessed originals**. AEC changes only the live-recognition signal; it does not overwrite or replace the recorded microphone channel. This keeps the recording useful for diagnosis and future reprocessing.

The default mode remains mono WAV with the previous mixed source behavior.

## Playback

The stereo experiment recording is a standard playable WAV. A normal stereo player sends the microphone channel to the left output and system audio to the right output. This is useful for source inspection, but it is not the most natural way to listen to the meeting.

For ordinary combined playback, create a separate mono listening copy (the original two-channel recording remains unchanged):

```powershell
ffmpeg -i "live-recording.wav" -ac 1 "live-recording-listen.wav"
```

The audio processing pipeline already decodes input through PyAV into mono 16 kHz working audio, so the existing final-processing route remains compatible with the stereo WAV. That final route currently receives a downmixed source, not a separately AEC-cleaned microphone plus loopback. Do not treat final/offline AEC as implemented.

## Live signal flow

```text
WASAPI microphone --------------------+----> original WAV channel 1
                                      |
                                      +----> WebRTC AEC3 capture input --+
                                                                         +--> cleaned mic
WASAPI loopback ----------------------+----> original WAV channel 2     |
                                      +----> WebRTC AEC3 render reference+
                                                                         |
                                      cleaned mic + loopback ------------+--> live T-one / DIART
```

The app does **not** play the recording back through Windows. It feeds the actual live WASAPI source buffers directly into AEC and live recognition. The separate WAV is recorded in parallel as the durable source of truth. This avoids virtual-device routing, playback latency, feedback loops and the risk of treating a file's playback as a new microphone/system capture.

## Current limitations and test requirements

- The WASAPI capture code resamples and drift-corrects the two endpoint buffers before publishing paired frames. The WebRTC delay estimator still needs validation against real device timing and room acoustics.
- The current live ASR/DIART path combines the cleaned microphone with loopback after AEC. It does not yet run two independent ASR streams with source-specific transcript labels.
- Live text-to-speaker attribution still uses the most recently received diarization label; timestamp-based ASR/diarization alignment remains unresolved because the current streaming recognizer output does not provide segment timestamps in the app protocol.
- Live ECAPA matching against PersonalHub profiles is not implemented.
- Final/offline processing does not yet apply AEC to the two original WAV channels.
- The mode is opt-in and should remain experimental until checked on physical Windows hardware.

Compare the same meeting under default and experimental modes:

1. Headphones, one local and one remote speaker.
2. Loudspeakers, one local and one remote speaker.
3. Remote participant speaks while the local user is silent.
4. Local and remote participants speak simultaneously.
5. Different playback volumes and microphone gains.
6. 30–60 minute recording, including pauses and device changes.

Review the original left/right channels separately and the live transcript. Confirm that local speech is not attenuated, remote echo is reduced in the cleaned microphone, and the system-audio channel remains intact. Record CPU use, dropped live frames, AEC latency and recognition quality. Disable the experiment if it suppresses the user's speech or produces unstable results.

## Rollback

Uncheck the experimental option. Default mono capture/recording and live recognition continue through the legacy route. The stereo WAV format is used only for recordings started with the experimental option enabled.
