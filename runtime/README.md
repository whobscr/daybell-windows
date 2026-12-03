# DayBell local audio runtime

The runtime is an out-of-process Python sidecar. WPF communicates with it through a
versioned JSON-lines protocol over redirected standard input/output.

## Data layout

- Worker entry point: `runtime/local_audio_worker.py`
- Media and inference handlers: `runtime/audio_pipeline.py`
- Allowlisted model downloader: `runtime/model_manager.py`
- Private interpreter: `%LOCALAPPDATA%\DayBell\runtime\python311`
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

## Isolated ML dependency environment

The optional inference stack is installed only after the user clicks the explicit
**Install ML dependencies** action. It is isolated at
`%LOCALAPPDATA%\\DayBell\\runtime\\inference-packages`; the embedded Python runtime and
system Python are not modified.

Pinned initial stack for Python 3.11 / Windows x64:

- PyTorch 2.11.0 + TorchAudio 2.11.0 + TorchVision 0.26.0 from the official
  CUDA 12.6 wheel index.
- faster-whisper 1.2.1 (CTranslate2) and PyAV 16.0.1 for FFmpeg-backed media decoding.
- pyannote.audio 4.1.1.
- SpeechBrain 1.1.2.
- NumPy 2.2.6 and sherpa-onnx 1.12.28 for the T-one streaming recognizer.
- TorchCodec 0.17.0 + torchcodec-ffmpeg 8.1.3 (private FFmpeg 8 shared libraries for pyannote audio I/O).

The CUDA 12.6 PyTorch build is selected explicitly for the GTX 1650 (Turing) target.
The worker adds only DayBell's private PyTorch/CUDA/FFmpeg DLL directories to its own process
DLL search path. It does not modify the global PATH. `torchcodec_ffmpeg.install()` runs
before TorchCodec/pyannote imports, so pyannote audio decoding does not depend on a
machine-wide FFmpeg installation. A successful package install
does not guarantee that the current NVIDIA driver or device can execute every model;
the environment status reports whether PyTorch actually sees CUDA.

The inference packages are installed together into one isolated package directory
so pyannote and SpeechBrain use the same PyTorch/TorchAudio ABI. The embedded Python
interpreter remains the only interpreter used by the sidecar. Whisper uses CTranslate2 in that
environment; its CUDA execution still requires the NVIDIA CUDA/cuDNN DLLs to load
successfully on the target machine. CPU fallback remains the safe option until
hardware validation is complete.

The dependency package directory can be checked or removed independently. The bundled
FFmpeg adds about 23 MB to the download and does not install a global ffmpeg.exe or change PATH. Removing it
does not delete model weights, the private base Python runtime, Hugging Face token,
or user data. Installation is retryable after a failed/partial pip operation.

## Local inference handlers

The worker now exposes `audio.inspect`, `audio.transcribe`, `gpu.status`, and
`gpu.plan`. Media inspection and preparation use PyAV (the FFmpeg-backed dependency
installed with faster-whisper): selected audio streams are decoded to mono 16 kHz PCM,
kept aligned by their stream timestamps, and mixed into one waveform with a recording-wide peak limiter before inference.
If no stream selection is supplied, the default audio stream is used.

The final pass runs the selected faster-whisper model, then pyannote Community-1
diarization, then SpeechBrain ECAPA embeddings. Heavy models are loaded sequentially;
the Whisper model is released before diarization and the diarization pipeline is released
before ECAPA. CUDA is attempted only when PyTorch reports it available and the configured percentage of total VRAM is free; failed CUDA
execution can fall back to CPU when the saved setting allows it. The default ECAPA
execution is CPU to match PersonalHub's `personalhub-ecapa-v1` preprocessing contract.

Speaker labels are recording-local. ECAPA vectors use the same 16 kHz mono PCM16,
1.5-second minimum, 30-second per-speaker cap, 8-second embedding chunks, and L2
normalization as PersonalHub. The client sends vectors with the exact
`personalhub-ecapa-v1` contract but does not assign profile IDs. PersonalHub matches
against its current profile set during submission, so the server remains the single
source of truth. Unmatched speakers remain unassigned; the worker never enrolls a new
profile automatically.

The result contains the transcript, word-level timestamps when available, speaker
turns, segment-to-speaker assignments, and normalized embeddings. The existing Windows
processor protects the structured result with DPAPI before submission and retries the
same idempotency key if PersonalHub is unavailable. The original recording is not sent
on a successful local route.

These handlers are covered by Python unit tests, but CUDA/CTranslate2 compatibility,
pyannote runtime behavior, audio quality, latency, and peak memory still require
validation on the target Windows laptop. The server-side PersonalHub route remains the
default and fallback until that acceptance testing is complete.

## Tests

Run the worker unit tests with:

```powershell
python -m unittest discover -s runtime/tests -v
```
