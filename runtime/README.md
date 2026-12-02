# DayBell local audio runtime

The runtime is an out-of-process Python sidecar. WPF communicates with it through a
versioned JSON-lines protocol over redirected standard input/output; model execution
never runs inside the WPF process.

## Data layout

- Worker entry point: `runtime/local_audio_worker.py`
- Private interpreter (bootstrap is a pending step):
  `%LOCALAPPDATA%\DayBell\runtime\python311\python.exe`
- DayBell-owned model weights:
  `%LOCALAPPDATA%\DayBell\models`
- Isolated Hugging Face cache:
  `%LOCALAPPDATA%\DayBell\hf-cache`

## Implemented worker methods

- `health`: Python/platform and optional NVIDIA/PyTorch CUDA diagnostics.
- `models.list`: inventory of the allowlisted T-one Russian streaming model.
- `models.install`: download the fixed upstream K2-FSA archive, validate/extract it
  into the DayBell-owned model directory, and record archive SHA-256 metadata.
- `models.remove`: remove only the exact DayBell-owned T-one model directory.
- `whisper.status/install/remove`: manage the allowlisted faster-whisper `small` model under `%LOCALAPPDATA%\\DayBell\\models`.
- `audio.transcribe`: run final Russian transcription locally with faster-whisper `small`, CPU `int8`, and return timestamped segments/word timestamps.

faster-whisper decodes common audio/video containers through PyAV, which bundles FFmpeg libraries; no system FFmpeg installation or PATH modification is required. The current transcription method uses the first audio stream in a container. Explicit OBS multi-track selection/extraction is a separate follow-up. CUDA inference is intentionally not enabled yet: CTranslate2/cuDNN 9 compatibility and GTX 1650 behavior must be validated before routing Whisper through the GPU lease manager.

The T-one CTC model is marked as a CPU provider. NVIDIA and PyTorch checks are
informational and do not claim that T-one itself runs on CUDA. It expects 8 kHz audio.
The upstream archive contains a roughly 138 MB ONNX model.

## Safety

The installer accepts no arbitrary model URLs or paths. It caps compressed and
expanded archive sizes, rejects traversal paths, links and device entries, verifies
required model files, and stages installation below the DayBell model directory.
DayBell never points model cleanup at a shared Hugging Face cache.

The signed, pip-capable private CPython bootstrap is installed under `runtime/python311`. The pinned ML stack is installed into a separate DayBell-owned virtual environment at `runtime/ml-env`; it does not modify PATH or system Python.

The pinned stack includes PyTorch 2.11.0 + CUDA 12.6, torchaudio 2.11.0 + CUDA 12.6, faster-whisper 1.2.1, sherpa-onnx 2.0.3, pyannote.audio 4.1.1, SpeechBrain 1.1.2, torchcodec 0.17.0, CTranslate2 4.9.1, NumPy 2.2.6 and SoundFile 0.13.1. Direct dependencies are pinned in `runtime/requirements-ml.txt`; PyTorch wheels are installed from the official CUDA 12.6 index. Installation runs `pip check` and import/version smoke checks before reporting success.

CUDA-enabled PyTorch is used for diarization/embedding components when the NVIDIA driver supports it. The streaming T-one model remains CPU-only. faster-whisper currently remains CPU-configured until the CTranslate2/cuDNN runtime combination is separately validated. A 4 GB GPU does not imply that all models can be resident together. The sidecar now provides cross-process CUDA leases, live free-VRAM checks, a 512 MiB safety reserve, a 75% total-VRAM cap and CPU fallback. Model-specific estimates are planning defaults and still need measurement on the target GTX 1650.

The ML environment installer does not download gated pyannote model weights or accept Hugging Face terms on the user's behalf. Model access/token setup remains a separate explicit step. GPU resource arbitration is implemented as a reusable primitive and a Settings diagnostic, but model inference, recording routing, and live capture are not implemented yet; all recordings continue through the existing PersonalHub server processing route.

## Tests

Run the worker unit tests with:

```powershell
python -m unittest discover -s runtime/tests -v
```

## Private Python bootstrap

DayBell installs the official Python 3.11.9 x64 per-user installer into its private `runtime/python311` directory. Before execution, the installer verifies the Authenticode signature and requires a valid signature from the Python Software Foundation. Installation enables pip but does not modify PATH or install the global Python launcher. ML packages are installed into a separate virtual environment under `runtime/ml-env`.
