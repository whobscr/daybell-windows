"""Pinned, isolated ML dependency environment for DayBell's local audio pipeline."""
from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path

TORCH_VERSION = "2.11.0"
TORCHAUDIO_VERSION = "2.11.0"
TORCHVISION_VERSION = "0.26.0"
FASTER_WHISPER_VERSION = "1.2.1"
PYANNOTE_AUDIO_VERSION = "4.1.1"
SPEECHBRAIN_VERSION = "1.1.2"
CUDA_WHEEL_INDEX = "https://download.pytorch.org/whl/cu126"
ENVIRONMENT_PACKAGES = {
    "torch": TORCH_VERSION,
    "torchaudio": TORCHAUDIO_VERSION,
    "torchvision": TORCHVISION_VERSION,
    "faster-whisper": FASTER_WHISPER_VERSION,
    "pyannote-audio": PYANNOTE_AUDIO_VERSION,
    "speechbrain": SPEECHBRAIN_VERSION,
}
IMPORTS = {
    "torch": "torch",
    "torchaudio": "torchaudio",
    "torchvision": "torchvision",
    "faster-whisper": "faster_whisper",
    "pyannote-audio": "pyannote.audio",
    "speechbrain": "speechbrain",
}
_DLL_HANDLES = []


def data_root() -> Path:
    root = Path(os.environ.get("LOCALAPPDATA") or (Path.home() / "AppData" / "Local"))
    return root / "DayBell"


def runtime_root() -> Path:
    return data_root() / "runtime"


def environment_root() -> Path:
    return runtime_root() / "ml-env"


def environment_python() -> Path:
    return environment_root() / "Scripts" / "python.exe"


def _run(command: list[str], timeout: int = 5400) -> subprocess.CompletedProcess:
    completed = subprocess.run(
        command, capture_output=True, text=True, timeout=timeout, check=False,
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    )
    if completed.returncode != 0:
        details = (completed.stderr or completed.stdout)[-6000:]
        raise RuntimeError(f"Команда установки ML-зависимостей завершилась с кодом "
                           f"{completed.returncode}: {details}")
    return completed


def _pip_for_environment(python: Path, *arguments: str, timeout: int = 5400) -> None:
    _run([sys.executable, "-m", "pip", "--python", str(python), *arguments], timeout)


def _environment_probe(python: Path) -> dict:
    script = r"""
import importlib.metadata as metadata
import importlib
import json
result = {"versions": {}, "imports_ok": True, "cuda_available": None,
          "torch_version": None, "cuda_error": None}
for package, module in {
    "torch": "torch", "torchaudio": "torchaudio", "torchvision": "torchvision",
    "faster-whisper": "faster_whisper", "pyannote-audio": "pyannote.audio",
    "speechbrain": "speechbrain"
}.items():
    try:
        result["versions"][package] = metadata.version(package)
        importlib.import_module(module)
    except Exception as exc:
        result["imports_ok"] = False
        result.setdefault("import_errors", {})[package] = f"{type(exc).__name__}: {exc}"
try:
    import torch
    result["torch_version"] = str(torch.__version__)
    result["cuda_available"] = bool(torch.cuda.is_available())
    if result["cuda_available"]:
        result["gpu_name"] = torch.cuda.get_device_name(0)
except Exception as exc:
    result["cuda_error"] = f"{type(exc).__name__}: {exc}"
print(json.dumps(result))
"""
    completed = subprocess.run(
        [str(python), "-c", script], capture_output=True, text=True, timeout=180,
        check=False, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    )
    if completed.returncode != 0:
        return {"versions": {}, "imports_ok": False,
                "error": (completed.stderr or completed.stdout)[-4000:]}
    try:
        return json.loads(completed.stdout.strip().splitlines()[-1])
    except (ValueError, IndexError):
        return {"versions": {}, "imports_ok": False,
                "error": "Не удалось разобрать результат проверки ML-окружения."}


def status() -> dict:
    python = environment_python()
    if not python.is_file():
        return {
            "installed": False, "python_executable": str(python),
            "versions": {}, "cuda_available": None, "torch_version": None,
            "message": "ML-зависимости ещё не установлены.",
        }
    probe = _environment_probe(python)
    versions = probe.get("versions", {})
    complete = probe.get("imports_ok", False) and all(
        package in versions for package in ENVIRONMENT_PACKAGES
    )
    return {
        "installed": bool(complete),
        "python_executable": str(python),
        "versions": versions,
        "cuda_available": probe.get("cuda_available"),
        "torch_version": probe.get("torch_version"),
        "gpu_name": probe.get("gpu_name"),
        "error": probe.get("error") or probe.get("import_errors") or probe.get("cuda_error"),
        "message": "ML-окружение готово." if complete else
                   "ML-окружение установлено частично или требует исправления.",
    }


def install() -> dict:
    if os.name != "nt":
        raise RuntimeError("Установка ML-окружения DayBell поддерживается только в Windows.")
    if sys.version_info[:2] != (3, 11):
        raise RuntimeError("Для ML-окружения требуется приватный Python 3.11 DayBell.")
    if status()["installed"]:
        return status()

    root = environment_root()
    root.parent.mkdir(parents=True, exist_ok=True)
    python = environment_python()
    if not python.is_file():
        # The embedded distribution has pip but does not ship ensurepip. Create a
        # standard venv without pip and use the base runtime's pip --python support.
        _run([sys.executable, "-m", "venv", "--without-pip", str(root)], timeout=180)

    if not python.is_file():
        raise RuntimeError("Python не создал исполняемый файл изолированного ML-окружения.")

    _pip_for_environment(python, "install", "--upgrade", "pip", "setuptools", "wheel")
    # Keep CUDA 12.6 explicit: GTX 1650 (Turing) is supported by this wheel family.
    _pip_for_environment(
        python, "install", "--index-url", CUDA_WHEEL_INDEX,
        f"torch=={TORCH_VERSION}", f"torchvision=={TORCHVISION_VERSION}",
        f"torchaudio=={TORCHAUDIO_VERSION}",
    )
    # Install inference libraries only after the CUDA-enabled PyTorch stack is fixed.
    _pip_for_environment(
        python, "install",
        f"faster-whisper=={FASTER_WHISPER_VERSION}",
        f"pyannote.audio=={PYANNOTE_AUDIO_VERSION}",
        f"speechbrain=={SPEECHBRAIN_VERSION}",
    )
    _pip_for_environment(python, "check", timeout=300)

    probe = _environment_probe(python)
    if not probe.get("imports_ok") or not all(
        package in probe.get("versions", {}) for package in ENVIRONMENT_PACKAGES
    ):
        raise RuntimeError(
            "Пакеты установлены, но проверка импортов не пройдена: " +
            json.dumps(probe.get("import_errors") or probe.get("error") or probe,
                       ensure_ascii=False)[:5000]
        )

    manifest = {
        "schema_version": 1,
        "python_version": ".".join(map(str, sys.version_info[:3])),
        "packages": probe["versions"],
        "cuda_available": probe.get("cuda_available"),
        "gpu_name": probe.get("gpu_name"),
        "installed_at_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "cuda_wheel_index": CUDA_WHEEL_INDEX,
    }
    (root / "daybell-ml-environment.json").write_text(
        json.dumps(manifest, ensure_ascii=False, indent=2), encoding="utf-8"
    )
    return status()


def remove() -> dict:
    root = environment_root()
    if root.exists():
        shutil.rmtree(root)
    return {"removed": True, "path": str(root)}


def configure_dll_search() -> None:
    """Expose CUDA DLL folders shipped inside the private PyTorch environment."""
    if os.name != "nt":
        return
    site_packages = Path(sys.prefix) / "Lib" / "site-packages"
    candidates = [
        site_packages / "torch" / "lib",
        site_packages / "nvidia" / "cublas" / "bin",
        site_packages / "nvidia" / "cudnn" / "bin",
        site_packages / "nvidia" / "cuda_runtime" / "bin",
        site_packages / "nvidia" / "cuda_nvrtc" / "bin",
    ]
    for directory in candidates:
        if directory.is_dir():
            try:
                _DLL_HANDLES.append(os.add_dll_directory(str(directory)))
            except (OSError, AttributeError):
                pass
