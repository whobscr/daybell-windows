# DayBell local audio runtime

The runtime is an out-of-process Python sidecar. WPF communicates with it through a
versioned JSON-lines protocol over redirected standard input/output; model execution
never runs inside the WPF process.

## Data layout

- Worker entry point: `runtime/local_audio_worker.py`
- Private interpreter (bootstrap is a pending step):
  `%LOCALAPPDATA%\DayBell\runtime\python.exe`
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

The T-one CTC model is marked as a CPU provider. NVIDIA and PyTorch checks are
informational and do not claim that T-one itself runs on CUDA. It expects 8 kHz audio.
The upstream archive contains a roughly 138 MB ONNX model.

## Safety

The installer accepts no arbitrary model URLs or paths. It caps compressed and
expanded archive sizes, rejects traversal paths, links and device entries, verifies
required model files, and stages installation below the DayBell model directory.
DayBell never points model cleanup at a shared Hugging Face cache.

The worker currently uses the Python standard library only. The signed, pip-capable private CPython bootstrap is implemented. ML inference packages, model execution, recording routing, and live capture are not implemented yet. Until those steps are complete, all recordings continue
through the existing PersonalHub server processing route.

## Tests

Run the worker unit tests with:

```powershell
python -m unittest discover -s runtime/tests -v
```

## Private Python bootstrap

DayBell installs the official Python 3.11.9 x64 per-user installer into its private `runtime/python311` directory. Before execution, the installer verifies the Authenticode signature and requires a valid signature from the Python Software Foundation. Installation enables pip but does not modify PATH or install the global Python launcher. ML packages will be installed into a separate virtual environment in a subsequent step.
