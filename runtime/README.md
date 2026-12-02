# DayBell local audio runtime

The runtime is an out-of-process Python sidecar. WPF communicates with it through a
versioned JSON-lines protocol over redirected standard input/output; model execution
never runs inside the WPF process.

## Development layout

- Worker entry point: `runtime/local_audio_worker.py`
- Private interpreter (planned bootstrap location):
  `%LOCALAPPDATA%\DayBell\runtime\python.exe`
- DayBell-owned model weights:
  `%LOCALAPPDATA%\DayBell\models`
- Isolated Hugging Face cache (when model support is added):
  `%LOCALAPPDATA%\DayBell\hf-cache`

The worker currently implements only the protocol health handshake. It deliberately
does not import PyTorch, allocate VRAM, download weights, or process recordings.
The UI's local-processing switch is an opt-in preference; it does not claim that
the engine is ready. Recording processing must continue to use the existing
PersonalHub route until runtime/model capability checks and the local pipeline
are implemented.

Never point model cleanup at a shared Hugging Face cache. Only files below the
DayBell-owned directories may be removed by DayBell.
