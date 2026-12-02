"""DayBell local audio sidecar. JSON-lines protocol; stdout is reserved for responses."""
from __future__ import annotations

import json
import os
import platform
import sys
from pathlib import Path

PROTOCOL_VERSION = "1"
RUNTIME_VERSION = "0.1.0"


def model_directory() -> Path:
    local_app_data = os.environ.get("LOCALAPPDATA")
    root = Path(local_app_data) if local_app_data else Path.home() / "AppData" / "Local"
    return root / "DayBell" / "models"


def health() -> dict:
    # CUDA/model imports are intentionally lazy: health must work before ML packages
    # or model weights have been installed and must not allocate GPU memory.
    return {
        "protocol_version": PROTOCOL_VERSION,
        "runtime_version": RUNTIME_VERSION,
        "python_version": platform.python_version(),
        "platform": platform.platform(),
        "cuda_available": False,
        "model_directory": str(model_directory()),
    }


def dispatch(message: dict) -> dict:
    request_id = message.get("id")
    if message.get("protocol_version") != PROTOCOL_VERSION:
        return {"id": request_id, "error": "Unsupported protocol version"}
    method = message.get("method")
    if method == "health":
        return {"id": request_id, "result": health()}
    return {"id": request_id, "error": f"Unknown method: {method}"}


def main() -> int:
    if "--stdio" not in sys.argv:
        print("DayBell audio worker requires --stdio", file=sys.stderr)
        return 2
    for line in sys.stdin:
        try:
            request = json.loads(line)
            response = dispatch(request if isinstance(request, dict) else {})
        except Exception as exc:  # keep one malformed request from crashing the host
            response = {"id": None, "error": f"{type(exc).__name__}: {exc}"}
        sys.stdout.write(json.dumps(response, ensure_ascii=False) + "\n")
        sys.stdout.flush()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
