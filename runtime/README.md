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

## Important implementation boundary

This manager downloads and inventories model weights. It does not by itself install
all inference frameworks (PyTorch, faster-whisper, pyannote.audio, SpeechBrain), nor
does it claim that every stage is ready to execute. The current local recording
processor still depends on the sidecar inference handlers being implemented and
validated separately. The existing PersonalHub server route remains the reliable
processing path until those handlers are complete.

## Tests

Run the worker unit tests with:

```powershell
python -m unittest discover -s runtime/tests -v
```
