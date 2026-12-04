"""Pinned, independently installable dependency profiles for DayBell's audio runtime."""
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
WEBRTC_AUDIO_VERSION = "0.2.0"
DIART_VERSION = "0.9.2"
DIART_OPTIONAL_PACKAGES = {"diart": DIART_VERSION, "rx": "3.2.0"}
CUDA_WHEEL_INDEX = "https://download.pytorch.org/whl/cu126"
PYPI_INDEX = "https://pypi.org/simple"

# Live ASR deliberately excludes the heavyweight final-inference stack.
PROFILES = {
    "live": {
        "label": "Live-транскрибация",
        "packages": {"numpy": NUMPY_VERSION, "sherpa-onnx": SHERPA_ONNX_VERSION, "pywebrtc-audio": WEBRTC_AUDIO_VERSION},
        "modules": {"numpy": "numpy", "sherpa-onnx": "sherpa_onnx", "pywebrtc-audio": "pywebrtc_audio"},
    },
    "asr": {
        "label": "Распознавание аудио",
        "packages": {"numpy": NUMPY_VERSION, "av": PYAV_VERSION, "faster-whisper": FASTER_WHISPER_VERSION},
        "modules": {"numpy": "numpy", "av": "av", "faster-whisper": "faster_whisper"},
    },
    "speaker": {
        "label": "Анализ спикеров",
        "packages": {
            "numpy": NUMPY_VERSION, "torch": TORCH_VERSION,
            "torchaudio": TORCHAUDIO_VERSION, "torchvision": TORCHVISION_VERSION,
            "pyannote-audio": PYANNOTE_AUDIO_VERSION, "speechbrain": SPEECHBRAIN_VERSION,
            "torchcodec": TORCHCODEC_VERSION, "torchcodec-ffmpeg": TORCHCODEC_FFMPEG_VERSION,
        },
        "modules": {
            "numpy": "numpy", "torch": "torch", "torchaudio": "torchaudio",
            "torchvision": "torchvision", "pyannote-audio": "pyannote.audio",
            "speechbrain": "speechbrain", "torchcodec": "torchcodec",
            "torchcodec-ffmpeg": "torchcodec_ffmpeg",
        },
    },
}
_DLL_HANDLES = []
_VALID_PROFILES = tuple(PROFILES)


def data_root() -> Path:
    root = Path(os.environ.get("LOCALAPPDATA") or (Path.home() / "AppData" / "Local"))
    return root / "DayBell"


def runtime_root() -> Path:
    return data_root() / "runtime"


def profiles_root() -> Path:
    return runtime_root() / "dependency-profiles"


def _validate_profile(profile: str) -> str:
    if profile not in PROFILES:
        raise ValueError(f"Неизвестный профиль зависимостей: {profile!r}.")
    return profile


def profile_root(profile: str) -> Path:
    return profiles_root() / _validate_profile(profile)


def profile_staging_root(profile: str) -> Path:
    return profiles_root() / (_validate_profile(profile) + ".installing")


def profile_backup_root(profile: str) -> Path:
    return profiles_root() / (_validate_profile(profile) + ".backup")


def profile_install_marker(profile: str) -> Path:
    return profiles_root() / (_validate_profile(profile) + ".installing.json")


def packages_root() -> Path:
    """Legacy monolithic package directory, retained for in-place upgrades."""
    return runtime_root() / "inference-packages"


def _matches_expected_version(actual: str | None, expected: str) -> bool:
    if not actual:
        return False
    if "+" in expected:
        return actual == expected
    return actual.split("+", 1)[0] == expected


def _probe(profile: str, package_path: Path) -> dict:
    definition = PROFILES[_validate_profile(profile)]
    script = r"""
import importlib
import importlib.metadata as metadata
import json
import os
import sys
from pathlib import Path
packages = Path(sys.argv[1])
sys.path.insert(0, str(packages))
runtime_path = Path(sys.argv[4])
sys.path.insert(0, str(runtime_path))
profile = sys.argv[2]
dll_handles = []
if os.name == "nt" and profile == "speaker" and hasattr(os, "add_dll_directory"):
    for relative in ("torch/lib", "nvidia/cublas/bin", "nvidia/cudnn/bin",
                     "nvidia/cuda_runtime/bin", "nvidia/cuda_nvrtc/bin"):
        directory = packages / relative
        if directory.is_dir():
            dll_handles.append(os.add_dll_directory(str(directory)))
if profile == "speaker":
    try:
        import torchaudio
        from torchaudio_compat import apply_torchaudio_compat
        apply_torchaudio_compat(torchaudio)
    except Exception as exc:
        result = {"versions": {}, "imports_ok": False,
                  "import_errors": {"torchaudio-compat": f"{type(exc).__name__}: {exc}"}}
        print(json.dumps(result))
        raise SystemExit(0)
    try:
        import torchcodec_ffmpeg
        torchcodec_ffmpeg.install()
    except Exception:
        pass
result = {"versions": {}, "imports_ok": True, "cuda_available": None, "torch_version": None}
for package, module in json.loads(sys.argv[3]).items():
    try:
        result["versions"][package] = metadata.version(package)
        importlib.import_module(module)
    except Exception as exc:
        result["imports_ok"] = False
        result.setdefault("import_errors", {})[package] = f"{type(exc).__name__}: {exc}"
if profile == "speaker":
    result["diart_installed"] = False
    result["diart_available"] = False
    try:
        import importlib.metadata as optional_metadata
        optional_metadata.version("diart")
        result["diart_installed"] = True
        import diart
        result["diart_available"] = True
    except Exception as exc:
        # DIART is an optional live-only extension. Its incompatibility must not
        # mark the final pyannote/SpeechBrain speaker profile as broken.
        result["diart_error"] = f"{type(exc).__name__}: {exc}"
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
        [sys.executable, "-c", script, str(package_path), profile,
         json.dumps(definition["modules"]), str(Path(__file__).resolve().parent)],
        capture_output=True, text=True, timeout=300, check=False,
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    )
    if completed.returncode != 0:
        return {"versions": {}, "imports_ok": False, "error": (completed.stderr or completed.stdout)[-4000:]}
    try:
        return json.loads(completed.stdout.strip().splitlines()[-1])
    except (ValueError, IndexError):
        return {"versions": {}, "imports_ok": False, "error": "Не удалось разобрать результат проверки профиля."}


def _status_from_path(profile: str, path: Path, source: str) -> dict:
    definition = PROFILES[profile]
    probe = _probe(profile, path)
    versions = probe.get("versions", {})
    mismatches = {
        package: {"expected": expected, "actual": versions.get(package)}
        for package, expected in definition["packages"].items()
        if not _matches_expected_version(versions.get(package), expected)
    }
    installed = probe.get("imports_ok", False) and not mismatches
    return {
        "profile": profile, "label": definition["label"], "installed": bool(installed),
        "path": str(path), "source": source, "versions": versions,
        "cuda_available": probe.get("cuda_available"), "torch_version": probe.get("torch_version"),
        "diart_installed": probe.get("diart_installed", False),
        "diart_available": probe.get("diart_available", False),
        "diart_error": probe.get("diart_error"),
        "error": probe.get("error") or probe.get("import_errors") or probe.get("cuda_error") or mismatches or None,
    }


def status(profile: str) -> dict:
    profile = _validate_profile(profile)
    marker = profile_install_marker(profile)
    if marker.is_file():
        return {
            "profile": profile, "label": PROFILES[profile]["label"], "installed": False,
            "installing": True, "path": str(profile_root(profile)), "source": None,
            "versions": {}, "cuda_available": None, "torch_version": None, "error": None,
        }
    target = profile_root(profile)
    if target.is_dir():
        result = _status_from_path(profile, target, "profile")
        if result["installed"]:
            return result
    legacy = packages_root()
    if legacy.is_dir():
        legacy_result = _status_from_path(profile, legacy, "legacy")
        if legacy_result["installed"]:
            return legacy_result
        if target.is_dir():
            return result
        return legacy_result
    return {
        "profile": profile, "label": PROFILES[profile]["label"], "installed": False,
        "path": str(target), "source": None, "versions": {}, "cuda_available": None,
        "torch_version": None, "error": result.get("error") if target.is_dir() else None,
    }


def status_all() -> dict:
    profiles = {name: status(name) for name in _VALID_PROFILES}
    return {
        "installed": all(item["installed"] for item in profiles.values()),
        "python_executable": sys.executable, "profiles": profiles,
        "versions": {key: value for item in profiles.values() for key, value in item["versions"].items()},
        "cuda_available": profiles["speaker"]["cuda_available"],
        "torch_version": profiles["speaker"]["torch_version"], "error": None,
    }


def _install_diart_optional(target: Path) -> None:
    """Add DIART without changing the existing NumPy/PyTorch/pyannote versions."""
    command = [
        sys.executable, "-m", "pip", "install", "--disable-pip-version-check",
        "--no-warn-script-location", "--no-deps", "--upgrade", "--target", str(target),
        *(f"{package}=={version}" for package, version in DIART_OPTIONAL_PACKAGES.items()),
    ]
    environment = os.environ.copy()
    environment["PIP_CACHE_DIR"] = str(runtime_root() / "pip-cache")
    environment["PIP_DISABLE_PIP_VERSION_CHECK"] = "1"
    completed = subprocess.run(
        command, capture_output=True, text=True, timeout=900, check=False,
        env=environment, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    )
    if completed.returncode != 0:
        details = (completed.stderr or completed.stdout)[-5000:]
        raise RuntimeError(f"Не удалось установить DIART {DIART_VERSION}: {details}")


def install(profile: str) -> dict:
    profile = _validate_profile(profile)
    current = status(profile)
    if current["installed"]:
        if profile != "speaker" or current.get("diart_installed", False):
            return current
        # Existing installations must receive the optional DIART extension too.
        # Add only the two small Python packages in place; do not reinstall or
        # resolve dependencies for the user's working CUDA/pyannote stack.
        marker = profile_install_marker(profile)
        marker.parent.mkdir(parents=True, exist_ok=True)
        try:
            with marker.open("x", encoding="utf-8") as marker_file:
                json.dump({"profile": profile, "started_at": time.time(),
                           "extension": "diart"}, marker_file)
        except FileExistsError as exc:
            raise RuntimeError(f"Профиль {profile} уже устанавливается.") from exc
        try:
            _install_diart_optional(Path(current["path"]))
        finally:
            marker.unlink(missing_ok=True)
        return _status_from_path(profile, Path(current["path"]), current["source"])
    if current.get("installing"):
        raise RuntimeError(f"Профиль {profile} уже устанавливается.")
    if os.name != "nt":
        raise RuntimeError("Установка зависимостей DayBell поддерживается только в Windows.")
    if sys.version_info[:2] != (3, 11):
        raise RuntimeError("Для зависимостей требуется приватный Python 3.11 DayBell.")

    root = profiles_root()
    root.mkdir(parents=True, exist_ok=True)
    marker = profile_install_marker(profile)
    try:
        with marker.open("x", encoding="utf-8") as marker_file:
            json.dump({"profile": profile, "started_at": time.time()}, marker_file)
    except FileExistsError as exc:
        raise RuntimeError(f"Профиль {profile} уже устанавливается.") from exc

    staging, target, backup = profile_staging_root(profile), profile_root(profile), profile_backup_root(profile)
    try:
        if staging.exists():
            shutil.rmtree(staging)
        staging.mkdir(parents=True)

        environment = os.environ.copy()
        environment["PIP_CACHE_DIR"] = str(runtime_root() / "pip-cache")
        environment["PIP_DISABLE_PIP_VERSION_CHECK"] = "1"
        command = [
            sys.executable, "-m", "pip", "install", "--disable-pip-version-check",
            "--no-warn-script-location", "--upgrade", "--target", str(staging),
            "--index-url", PYPI_INDEX,
        ]
        if profile == "speaker":
            command.extend(["--extra-index-url", CUDA_WHEEL_INDEX])
        # DIART 0.9.2 fixed NumPy 2 compatibility, but its wheel metadata still
        # declares numpy<2. Install its pure-Python wheel without dependency
        # resolution to reuse DayBell's existing CUDA/pyannote/NumPy stack.
        packages = PROFILES[profile]["packages"]
        command.extend(
            f"{package}=={version}" for package, version in packages.items()
            if not (profile == "speaker" and package == "diart")
        )
        completed = subprocess.run(
            command, capture_output=True, text=True, timeout=5400, check=False,
            env=environment, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
        if completed.returncode != 0:
            details = (completed.stderr or completed.stdout)[-7000:]
            raise RuntimeError(f"Не удалось установить профиль {profile} (код {completed.returncode}): {details}")

        if profile == "speaker":
            _install_diart_optional(staging)

        probe = _probe(profile, staging)
        versions = probe.get("versions", {})
        missing = [
            package for package, expected in PROFILES[profile]["packages"].items()
            if not _matches_expected_version(versions.get(package), expected)
        ]
        if not probe.get("imports_ok") or missing:
            raise RuntimeError(
                f"Профиль {profile} скачан, но проверка не пройдена: " +
                json.dumps(probe.get("import_errors") or probe.get("error") or {"missing": missing},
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
            "schema_version": 2, "profile": profile,
            "python_version": ".".join(map(str, sys.version_info[:3])),
            "packages": versions, "cuda_available": probe.get("cuda_available"),
            "gpu_name": probe.get("gpu_name"),
            "installed_at_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        }
        (target / "daybell-dependency-profile.json").write_text(
            json.dumps(manifest, ensure_ascii=False, indent=2), encoding="utf-8"
        )
    except Exception:
        if staging.exists():
            shutil.rmtree(staging, ignore_errors=True)
        raise
    finally:
        marker.unlink(missing_ok=True)

    return status(profile)


def remove(profile: str) -> dict:
    profile = _validate_profile(profile)
    if profile_install_marker(profile).exists():
        raise RuntimeError(f"Нельзя удалить профиль {profile} во время установки.")
    for path in (profile_root(profile), profile_staging_root(profile), profile_backup_root(profile)):
        if path.exists():
            shutil.rmtree(path)
    return {"profile": profile, "removed": True}


def install_all() -> dict:
    for profile in _VALID_PROFILES:
        install(profile)
    return status_all()


def remove_all() -> dict:
    for profile in _VALID_PROFILES:
        remove(profile)
    if packages_root().exists():
        shutil.rmtree(packages_root())
    return {"removed": True, "path": str(profiles_root())}


def configure_dll_search(profiles: tuple[str, ...] | list[str] = ()) -> None:
    """Expose requested profiles and their private DLL directories to this worker only."""
    selected = [_validate_profile(item) for item in profiles]
    legacy = packages_root()
    candidates = ([legacy] if legacy.is_dir() else []) + [
        profile_root(item) for item in selected if profile_root(item).is_dir()
    ]
    for path in candidates:
        value = str(path)
        if value not in sys.path:
            sys.path.insert(0, value)

    if "speaker" in selected:
        speaker_path = profile_root("speaker")
        if not speaker_path.is_dir() and legacy.is_dir():
            speaker_path = legacy
        directories = [
            speaker_path / "torch" / "lib", speaker_path / "nvidia" / "cublas" / "bin",
            speaker_path / "nvidia" / "cudnn" / "bin", speaker_path / "nvidia" / "cuda_runtime" / "bin",
            speaker_path / "nvidia" / "cuda_nvrtc" / "bin",
        ]
        if os.name == "nt" and hasattr(os, "add_dll_directory"):
            for directory in directories:
                if directory.is_dir():
                    try:
                        _DLL_HANDLES.append(os.add_dll_directory(str(directory)))
                    except OSError:
                        pass
        try:
            import torchcodec_ffmpeg
            torchcodec_ffmpeg.install()
        except ImportError:
            pass
        except Exception:
            pass
