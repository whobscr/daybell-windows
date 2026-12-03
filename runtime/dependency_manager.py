"""Pinned, isolated ML dependencies for DayBell's embedded Python runtime."""
from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path

TORCH_VERSION = "2.11.0+cu126"
TORCHAUDIO_VERSION = "2.11.0+cu126"
TORCHVISION_VERSION = "0.26.0+cu126"
FASTER_WHISPER_VERSION = "1.2.1"
PYAV_VERSION = "16.0.1"
PYANNOTE_AUDIO_VERSION = "4.1.1"
SPEECHBRAIN_VERSION = "1.1.2"
TORCHCODEC_VERSION = "0.17.0"
 TORCHCODEC_FFMPEG_VERSION = "8.1.3"
NUMPY_VERSION = "2.2.6"
SHERPA_ONNX_VERSION = "1.12.28"
CUDA_WHEEL_INDEX = "https://download.pytorch.org/whl/cu126"
PYPI_INDEX = "https://pypi.org/simple"
ENVIRONMENT_PACKAGES = {
    "torch": TORCH_VERSION,
    "torchaudio": TORCHAUDIO_VERSION,
    "torchvision": TORCHVISION_VERSION,
    "faster-whisper": FASTER_WHISPER_VERSION,
    "av": PYAV_VERSION,
    "pyannote-audio": PYANNOTE_AUDIO_VERSION,
    "speechbrain": SPEECHBRAIN_VERSION,
    "torchcodec": TORCHCODEC_VERSION,
    "torchcodec-ffmpeg": TORCHCODEC_FFMPEG_VERSION,
    "numpy": NUMPY_VERSION,
    "sherpa-onnx": SHERPA_ONNX_VERSION,
}
_DLL_HANDLES = []


def data_root() -> Path:
    root = Path(os.environ.get("LOCALAPPDATA") or (Path.home() / "AppData" / "Local"))
    return root / "DayBell"


def runtime_root() -> Path:
    return data_root() / "runtime"


def packages_root() -> Path:
    return runtime_root() / "inference-packages"


def staging_root() -> Path:
    return runtime_root() / "inference-packages.installing"


def backup_root() -> Path:
    return runtime_root() / "inference-packages.backup"


def _add_dll_directories(package_path: Path) -> None:
    candidates = [
        package_path / "torch" / "lib",
        package_path / "nvidia" / "cublas" / "bin",
        package_path / "nvidia" / "cudnn" / "bin",
        package_path / "nvidia" / "cuda_runtime" / "bin",
        package_path / "nvidia" / "cuda_nvrtc" / "bin",
    ]
    if os.name == "nt" and hasattr(os, "add_dll_directory"):
        for directory in candidates:
            if directory.is_dir():
                try:
                    _DLL_HANDLES.append(os.add_dll_directory(str(directory)))
                except OSError:
                    pass


def _environment_probe(package_path: Path) -> dict:
    script = r"""
import importlib
import importlib.metadata as metadata
import json
import os
import sys
from pathlib import Path
packages = Path(sys.argv[1])
sys.path.insert(0, str(packages))
import torchcodec_ffmpeg
torchcodec_ffmpeg.install()
dll_handles = []
if os.name == "nt" and hasattr(os, "add_dll_directory"):
    for relative in (
        "torch/lib", "nvidia/cublas/bin", "nvidia/cudnn/bin",
        "nvidia/cuda_runtime/bin", "nvidia/cuda_nvrtc/bin"
    ):
        directory = packages / relative
        if directory.is_dir():
            dll_handles.append(os.add_dll_directory(str(directory)))
result = {"versions": {}, "imports_ok": True, "cuda_available": None,
          "torch_version": None, "cuda_error": None}
for package, module in {
    "torch": "torch", "torchaudio": "torchaudio", "torchvision": "torchvision",
    "faster-whisper": "faster_whisper", "av": "av", "pyannote-audio": "pyannote.audio",
    "speechbrain": "speechbrain", "torchcodec": "torchcodec",
    "torchcodec-ffmpeg": "torchcodec_ffmpeg", "numpy": "numpy",
    "sherpa-onnx": "sherpa_onnx"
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
        [sys.executable, "-c", script, str(package_path)],
        capture_output=True, text=True, timeout=240, check=False,
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    )
    if completed.returncode != 0:
        return {"versions": {}, "imports_ok": False,
                "error": (completed.stderr or completed.stdout)[-4000:]}
    try:
        return json.loads(completed.stdout.strip().splitlines()[-1])
    except (ValueError, IndexError):
        return {"versions": {}, "imports_ok": False,
                "error": "Не удалось разобрать результат проверки ML-окружения."}


def _matches_expected_version(actual: str | None, expected: str) -> bool:
    """Match the pinned release while allowing a PEP 440 local build suffix.

    For packages pinned to a specific local build (for example torch +cu126),
    the local suffix remains significant. For plain upstream pins such as
    torchcodec 0.17.0, a wheel suffix like +cu126 does not change the release.
    """
    if not actual:
        return False
    if "+" in expected:
        return actual == expected
    return actual.split("+", 1)[0] == expected


def status() -> dict:
    target = packages_root()
    if not target.is_dir():
        return {
            "installed": False, "python_executable": sys.executable,
            "versions": {}, "cuda_available": None, "torch_version": None,
            "message": "ML-зависимости ещё не установлены.",
        }
    probe = _environment_probe(target)
    versions = probe.get("versions", {})
    version_mismatches = {
        package: {"expected": expected, "actual": versions.get(package)}
        for package, expected in ENVIRONMENT_PACKAGES.items()
        if not _matches_expected_version(versions.get(package), expected)
    }
    complete = probe.get("imports_ok", False) and not version_mismatches
    return {
        "installed": bool(complete),
        "python_executable": sys.executable,
        "versions": versions,
        "cuda_available": probe.get("cuda_available"),
        "torch_version": probe.get("torch_version"),
        "gpu_name": probe.get("gpu_name"),
        "error": probe.get("error") or probe.get("import_errors") or probe.get("cuda_error") or version_mismatches or None,
        "message": "ML-окружение готово." if complete else
                   "ML-окружение установлено частично или требует исправления.",
    }


def install() -> dict:
    if os.name != "nt":
        raise RuntimeError("Установка ML-зависимостей DayBell поддерживается только в Windows.")
    if sys.version_info[:2] != (3, 11):
        raise RuntimeError("Для ML-зависимостей требуется приватный Python 3.11 DayBell.")
    if status()["installed"]:
        return status()

    runtime_root().mkdir(parents=True, exist_ok=True)
    staging = staging_root()
    target = packages_root()
    backup = backup_root()
    if staging.exists():
        shutil.rmtree(staging)
    staging.mkdir(parents=True)

    environment = os.environ.copy()
    environment["PIP_CACHE_DIR"] = str(runtime_root() / "pip-cache")
    environment["PIP_DISABLE_PIP_VERSION_CHECK"] = "1"
    command = [
        sys.executable, "-m", "pip", "install",
        "--disable-pip-version-check", "--no-warn-script-location", "--upgrade",
        "--target", str(staging),
        "--index-url", PYPI_INDEX, "--extra-index-url", CUDA_WHEEL_INDEX,
        f"torch=={TORCH_VERSION}",
        f"torchvision=={TORCHVISION_VERSION}",
        f"torchaudio=={TORCHAUDIO_VERSION}",
        f"faster-whisper=={FASTER_WHISPER_VERSION}",
        f"av=={PYAV_VERSION}",
        f"pyannote.audio=={PYANNOTE_AUDIO_VERSION}",
        f"speechbrain=={SPEECHBRAIN_VERSION}",
        f"torchcodec=={TORCHCODEC_VERSION}",
        f"torchcodec-ffmpeg=={TORCHCODEC_FFMPEG_VERSION}",
        f"numpy=={NUMPY_VERSION}",
        f"sherpa-onnx=={SHERPA_ONNX_VERSION}",
    ]
    completed = subprocess.run(
        command, capture_output=True, text=True, timeout=5400, check=False,
        env=environment, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    )
    if completed.returncode != 0:
        details = (completed.stderr or completed.stdout)[-7000:]
        raise RuntimeError(
            f"Не удалось установить ML-зависимости (код {completed.returncode}): {details}"
        )

    probe = _environment_probe(staging)
    if not probe.get("imports_ok") or not all(
        package in probe.get("versions", {}) for package in ENVIRONMENT_PACKAGES
    ):
        raise RuntimeError(
            "Пакеты скачаны, но проверка импортов не пройдена: " +
            json.dumps(probe.get("import_errors") or probe.get("error") or probe,
                       ensure_ascii=False)[:5000]
        )

    if backup.exists():
        shutil.rmtree(backup)
    if target.exists():
        target.replace(backup)
    try:
        staging.replace(target)
    except Exception:
        if backup.exists() and not target.exists():
            backup.replace(target)
        raise
    if backup.exists():
        shutil.rmtree(backup)

    manifest = {
        "schema_version": 1,
        "python_version": ".".join(map(str, sys.version_info[:3])),
        "packages": probe["versions"],
        "cuda_available": probe.get("cuda_available"),
        "gpu_name": probe.get("gpu_name"),
        "installed_at_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "cuda_wheel_index": CUDA_WHEEL_INDEX,
    }
    (target / "daybell-ml-environment.json").write_text(
        json.dumps(manifest, ensure_ascii=False, indent=2), encoding="utf-8"
    )
    return status()


def remove() -> dict:
    target = packages_root()
    staging = staging_root()
    backup = backup_root()
    for path in (target, staging, backup):
        if path.exists():
            shutil.rmtree(path)
    return {"removed": True, "path": str(target)}


def configure_dll_search() -> None:
    """Load packages and CUDA DLLs only from DayBell's private package directory."""
    target = packages_root()
    if target.is_dir():
        package_path = str(target)
        if package_path not in sys.path:
            sys.path.insert(0, package_path)
        _add_dll_directories(target)
        # Must run before pyannote/torchaudio import TorchCodec.
        try:
            import torchcodec_ffmpeg
            torchcodec_ffmpeg.install()
        except ImportError:
            pass
        except Exception:
            # Keep the worker available so environment.status can report the failure.
            pass
