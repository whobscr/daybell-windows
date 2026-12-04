# DayBell local audio runtime

The runtime is an out-of-process Python sidecar. WPF communicates with it through a
versioned JSON-lines protocol over redirected standard input/output.

## Data layout

- Worker entry point: `runtime/local_audio_worker.py`
- Media and inference handlers: `runtime/audio_pipeline.py`
- Allowlisted model downloader: `runtime/model_manager.py`
- Private interpreter: `%LOCALAPPDATA%\DayBell\runtime\python311`
- Dependency profiles: `%LOCALAPPDATA%\DayBell\runtime\dependency-profiles\{live,asr,speaker}`
- DayBell-owned model weights: `%LOCALAPPDATA%\DayBell\models`
- Hugging Face cache: `%LOCALAPPDATA%\DayBell\hf-cache`
- Download helper packages: `%LOCALAPPDATA%\DayBell\runtime\ml-packages`

## Model catalog

The worker exposes `models.catalog`, `models.install`, and `models.remove`.
The catalog is allowlisted; the UI cannot supply arbitrary repository URLs or file
paths. Downloads are staged in the DayBell-owned model directory and promoted only
after required files are verified.

- T-one Russian streaming: existing K2-FSA archive download, CPU/8 kHz.
- faster-whisper small, medium, and large-v3-turbo: CTranslate2 model snapshots.
- pyannote Community-1: gated Hugging Face model; the user must accept its model
  conditions and provide a read token for the explicit download. The token is stored
  using Windows DPAPI; inference later uses the local snapshot without a token or network.
- SpeechBrain ECAPA-TDNN: public speaker-embedding model snapshot.

The first Hugging Face model download installs the pinned `huggingface_hub` downloader
and `hf_xet` into the private DayBell runtime. No system Python, PATH, registry, or
shared Hugging Face cache is modified. Only exact catalog IDs can be installed or
removed. Model status checks verify the required weight/config files, not just folder
existence.

## Independent dependency profiles

Dependencies are installed only after the user explicitly selects a profile. Each
profile has its own package directory and can be installed, checked, or removed
without installing or deleting the other profiles.

| Profile | Packages | Used by |
| --- | --- | --- |
| Live | NumPy 2.2.6, sherpa-onnx 1.12.28 | T-one streaming ASR |
| Audio recognition | faster-whisper 1.2.1, CTranslate2 dependencies, PyAV 16.0.1, NumPy 2.2.6 | Media inspection, audio decoding, final ASR |
| Speaker analysis | PyTorch 2.11.0 + CUDA 12.6, TorchAudio 2.11.0, TorchVision 0.26.0, pyannote.audio 4.1.1, SpeechBrain 1.1.2, DIART 0.9.2, TorchCodec 0.17.0 and FFmpeg 8.1.3 | Diarization, speaker embeddings, CUDA diagnostics |

The live profile is deliberately small and does not import or require PyTorch,
Whisper, pyannote, SpeechBrain, DIART, or TorchCodec. DIART is installed into the
speaker profile alongside the existing CUDA/pyannote stack. Starting a live session therefore
does not wait for the multi-gigabyte speaker-analysis stack.

The audio-recognition and speaker-analysis profiles are loaded only for their
respective handlers. A complete local final transcription requires both profiles:
the first performs media decoding and Whisper ASR, while the second performs
diarization and ECAPA speaker embeddings. GPU diagnostics are available after the
speaker profile is installed; otherwise the pipeline safely uses CPU where supported.

DIART 0.9.2 is installed with --no-deps because its wheel metadata still declares
numpy<2, while its 0.9.2 release notes report the NumPy 2 compatibility fix. The
DIART import compatibility is reported separately and never marks the existing final
speaker profile as broken.
Actual model loading and CUDA execution still require hardware validation.

The CUDA 12.6 PyTorch build is selected explicitly for the GTX 1650 (Turing) target.
The worker adds only DayBell's private PyTorch/CUDA/FFmpeg DLL directories to its own
process DLL search path. It does not modify the global PATH. `torchcodec_ffmpeg.install()`
runs before TorchCodec/pyannote imports. CUDA availability still depends on the
installed NVIDIA driver and must be validated on the target machine.

A legacy monolithic `inference-packages` directory from older DayBell versions is
recognized by all three profile checks so an existing installation is not forced to
download the same dependencies again. New installs use the split profile directories.
Removing a new profile never removes model weights, Python Runtime, the Hugging Face
token, another profile, or user data.

## Local inference handlers

The worker exposes `audio.inspect`, `audio.transcribe`, `gpu.status`, and
`gpu.plan`. Media inspection and preparation use PyAV: selected audio streams are
decoded to mono 16 kHz PCM, kept aligned by their stream timestamps, and mixed into
one waveform with a recording-wide peak limiter before inference.

The live window optionally runs DIART on a dedicated background worker over rolling
five-second windows with a 500 ms step and one-second algorithmic latency, using
segmentation and embedding components from the already-installed Community-1 snapshot.
T-one remains on CPU and does not wait for GPU diarization calls. If the bounded
DIART input queue falls behind, live diarization is disabled without interrupting ASR
or WAV recording. The final pass
runs faster-whisper, then pyannote Community-1 diarization and SpeechBrain ECAPA.
Live speaker labels are provisional; final Community-1 output remains authoritative. Heavy models are loaded sequentially;
the Whisper model is released before diarization and the diarization pipeline is
released before ECAPA. CUDA is attempted only when PyTorch reports it available and
the configured percentage of total VRAM is free; failed CUDA execution can fall
back to CPU when the saved setting allows it.

Speaker labels are recording-local. ECAPA vectors use the same 16 kHz mono PCM16,
1.5-second minimum, 30-second per-speaker cap, 8-second embedding chunks, and L2
normalization as PersonalHub. PersonalHub remains the single source of truth for
profile matching; the worker never enrolls a new profile automatically.

The result contains transcript, timestamps, speaker turns, segment assignments, and
normalized embeddings. The Windows processor protects the structured result with
DPAPI before submission and retries the same idempotency key if PersonalHub is
unavailable. The original recording is not sent on a successful local route.

## Tests

Run the worker unit tests with:

```powershell
python -m unittest discover -s runtime/tests -v
```
