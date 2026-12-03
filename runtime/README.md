# DayBell local audio runtime

The runtime is an out-of-process Python sidecar. WPF communicates with it through a
versioned JSON-lines protocol over redirected standard input/output.

## Data layout

- Worker entry point: `runtime/local_audio_worker.py`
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
  conditions and provide a read token. The token is stored using Windows DPAPI.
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
- faster-whisper 1.2.1 (CTranslate2).
- pyannote.audio 4.1.1.
- SpeechBrain 1.1.2.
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

## Important implementation boundary

The model manager downloads and inventories model weights; the dependency manager
installs the inference libraries separately. Neither component provides the actual
Whisper, diarization or speaker-embedding inference handlers yet. The current local
recording processor therefore still depends on those sidecar handlers being implemented
and validated separately. The existing PersonalHub server route remains the reliable
processing path until the full pipeline is connected.

## Tests

Run the worker unit tests with:

```powershell
python -m unittest discover -s runtime/tests -v
```
