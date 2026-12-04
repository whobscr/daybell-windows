"""DayBell local audio sidecar. JSON-lines protocol; stdout is reserved for responses."""
from __future__ import annotations
import hashlib, json, os, platform, shutil, subprocess, sys, tarfile, tempfile, traceback, urllib.request
from pathlib import Path, PurePosixPath
sys.path.insert(0, str(Path(__file__).resolve().parent))
import model_manager
import dependency_manager
import audio_pipeline
from live_transcriber import LiveTranscriber
from live_diarizer import LiveDiarizer

LIVE_SESSIONS = {}
PROTOCOL_VERSION = "1"
RUNTIME_VERSION = "0.4.0"
MODEL_ID = "sherpa-onnx-streaming-t-one-russian-2025-09-08"
MODEL_URL = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/" + MODEL_ID + ".tar.bz2"
MAX_ARCHIVE_BYTES = 512 * 1024 * 1024
REQUIRED_MODEL_FILES = ("model.onnx", "tokens.txt")

def data_root():
    root = Path(os.environ.get("LOCALAPPDATA") or (Path.home() / "AppData" / "Local"))
    return root / "DayBell"

def model_directory():
    return data_root() / "models"

def safe_model_path(model_id):
    if model_id != MODEL_ID:
        raise ValueError("Unknown model id")
    root = model_directory().resolve()
    target = (root / MODEL_ID).resolve()
    if target.parent != root:
        raise ValueError("Invalid model path")
    return target

def gpu_diagnostics(include_torch=True):
    info = {"nvidia_smi": False, "gpu_name": None, "driver_version": None,
            "torch_cuda_available": None, "torch_version": None, "cuda_runtime_version": None}
    executable = shutil.which("nvidia-smi")
    if executable:
        try:
            completed = subprocess.run([executable, "--query-gpu=name,driver_version", "--format=csv,noheader"],
                capture_output=True, text=True, timeout=4, check=False,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            if completed.returncode == 0 and completed.stdout.strip():
                parts = completed.stdout.strip().splitlines()[0].split(",", 1)
                info.update(nvidia_smi=True, gpu_name=parts[0].strip(),
                    driver_version=parts[1].strip() if len(parts) > 1 else None)
        except (OSError, subprocess.SubprocessError):
            pass
    try:
        if not include_torch or not dependency_manager.status("speaker")["installed"]:
            return info
        dependency_manager.configure_dll_search(("speaker",))
        import torch
        info["torch_version"] = str(torch.__version__)
        info["torch_cuda_available"] = bool(torch.cuda.is_available())
        info["cuda_runtime_version"] = torch.version.cuda
        if info["torch_cuda_available"]:
            info["gpu_name"] = torch.cuda.get_device_name(0)
    except ImportError:
        pass
    except Exception as exc:
        info["torch_error"] = f"{type(exc).__name__}: {exc}"
    return info

def model_status():
    target = safe_model_path(MODEL_ID)
    installed = target.is_dir() and all((target / name).is_file() for name in REQUIRED_MODEL_FILES)
    files = {name: {"size_bytes": (target / name).stat().st_size} for name in REQUIRED_MODEL_FILES} if installed else {}
    return {"id": MODEL_ID, "installed": installed, "path": str(target), "files": files,
            "streaming": True, "language": "ru", "provider": "CPU", "sample_rate_hz": 16000}

def safe_extract(archive, destination):
    root = destination.resolve()
    members = archive.getmembers()
    if len(members) > 2000 or sum(max(0, item.size) for item in members) > MAX_ARCHIVE_BYTES:
        raise ValueError("Archive contains too many entries or expands beyond the size limit")
    for member in members:
        name = PurePosixPath(member.name)
        windows_parts = member.name.replace(chr(92), "/").split("/")
        if (name.is_absolute() or ".." in name.parts or ".." in windows_parts
                or chr(92) in member.name or ":" in member.name
                or not (member.isfile() or member.isdir())):
            raise ValueError("Archive contains an unsafe or unsupported entry")
        resolved = (root / Path(*name.parts)).resolve()
        if resolved != root and root not in resolved.parents:
            raise ValueError("Archive entry escapes extraction directory")
    archive.extractall(destination)

def install_model(model_id):
    if model_id != MODEL_ID:
        raise ValueError("Unknown model id")
    models_root = model_directory()
    models_root.mkdir(parents=True, exist_ok=True)
    target = safe_model_path(model_id)
    if target.exists() and all((target / name).is_file() for name in REQUIRED_MODEL_FILES):
        return model_status()
    with tempfile.TemporaryDirectory(prefix="daybell-model-", dir=models_root) as temporary:
        temp = Path(temporary)
        archive_path = temp / "model.tar.bz2"
        request = urllib.request.Request(MODEL_URL, headers={"User-Agent": "DayBell/0.1"})
        digest, size = hashlib.sha256(), 0
        with urllib.request.urlopen(request, timeout=30) as response, archive_path.open("wb") as output:
            while True:
                chunk = response.read(1024 * 1024)
                if not chunk: break
                size += len(chunk)
                if size > MAX_ARCHIVE_BYTES: raise ValueError("Model archive exceeds allowed size")
                digest.update(chunk)
                output.write(chunk)
        extracted = temp / "extracted"
        extracted.mkdir()
        with tarfile.open(archive_path, "r:bz2") as archive:
            safe_extract(archive, extracted)
        candidates = [p for p in extracted.rglob("model.onnx") if p.is_file()]
        if len(candidates) != 1: raise ValueError("Archive must contain exactly one model.onnx")
        source = candidates[0].parent
        for required in REQUIRED_MODEL_FILES:
            if not (source / required).is_file() or (source / required).stat().st_size == 0:
                raise ValueError(f"Downloaded model is missing {required}")
        staging = models_root / (MODEL_ID + ".installing")
        if staging.exists(): shutil.rmtree(staging)
        shutil.copytree(source, staging)
        (staging / "daybell-install.json").write_text(json.dumps({
            "id": MODEL_ID, "source_url": MODEL_URL, "archive_sha256": digest.hexdigest(),
            "archive_size_bytes": size,
            "installed_at": __import__("datetime").datetime.now(__import__("datetime").timezone.utc).isoformat()
        }, indent=2), encoding="utf-8")
        backup = models_root / (MODEL_ID + ".backup")
        if backup.exists(): shutil.rmtree(backup)
        if target.exists(): target.replace(backup)
        try:
            staging.replace(target)
        except Exception:
            if backup.exists() and not target.exists():
                backup.replace(target)
            raise
        if backup.exists(): shutil.rmtree(backup)
    return model_status()

def remove_model(model_id):
    target = safe_model_path(model_id)
    if target.exists(): shutil.rmtree(target)
    if model_id == MODEL_ID:
        for suffix in (".backup", ".installing"):
            leftover = target.parent / (model_id + suffix)
            if leftover.exists(): shutil.rmtree(leftover)
    return {"id": model_id, "removed": True, "path": str(target)}

def health():
    # Health is a lightweight readiness probe. Importing PyTorch and initializing
    # CUDA here can take tens of seconds and must not block local job startup.
    gpu = gpu_diagnostics(include_torch=False)
    return {"protocol_version": PROTOCOL_VERSION, "runtime_version": RUNTIME_VERSION,
        "python_version": platform.python_version(), "platform": platform.platform(),
        "cuda_available": gpu["torch_cuda_available"], "gpu": gpu, "model_directory": str(model_directory())}

def dispatch(message):
    request_id = message.get("id")
    if message.get("protocol_version") != PROTOCOL_VERSION:
        return {"id": request_id, "error": "Unsupported protocol version"}
    params = message.get("params") or {}
    try:
        method = message.get("method")
        if method == "health": result = health()
        elif method == "models.list": result = {"models": [model_status()]}
        elif method == "models.catalog": result = {"models": model_manager.list_models()}
        elif method == "models.install":
            model_id = str(params.get("model_id", ""))
            result = install_model(model_id) if model_id == MODEL_ID else model_manager.install_model(
                model_id, str(params.get("hf_token") or "") or None)
        elif method == "models.remove":
            model_id = str(params.get("model_id", ""))
            result = remove_model(model_id) if model_id == MODEL_ID else model_manager.remove_model(model_id)
        elif method == "whisper.status":
            model_id = str(params.get("model_id", "small"))
            if not model_id.startswith("faster-whisper-"): model_id = "faster-whisper-" + model_id
            result = model_manager.model_status(model_id)
        elif method == "whisper.install":
            model_id = str(params.get("model_id", "small"))
            if not model_id.startswith("faster-whisper-"): model_id = "faster-whisper-" + model_id
            result = model_manager.install_model(model_id)
        elif method == "whisper.remove":
            model_id = str(params.get("model_id", "small"))
            if not model_id.startswith("faster-whisper-"): model_id = "faster-whisper-" + model_id
            result = model_manager.remove_model(model_id)
        elif method == "live.start":
            enable_asr = bool(params.get("enable_asr", True))
            enable_diarization = bool(params.get("enable_diarization", True))
            enable_aec = bool(params.get("enable_aec", False))
            speaker_profile_cache = params.get("speaker_profile_cache") or None
            profiles_to_configure = ["live"] if (enable_asr or enable_aec) else []
            if enable_diarization:
                profiles_to_configure.append("speaker")
            if profiles_to_configure:
                dependency_manager.configure_dll_search(tuple(profiles_to_configure))
            if enable_diarization:
                # The dependency-profile probe runs in another process. Apply
                # the TorchAudio 2.11 shim here before importing torch/DIART.
                import torchaudio
                from torchaudio_compat import apply_torchaudio_compat
                apply_torchaudio_compat(torchaudio)
            if enable_asr or enable_aec:
                if not dependency_manager.status("live")["installed"]:
                    raise RuntimeError("Для live-режима установите профиль «Live»: NumPy, sherpa-onnx и WebRTC AEC.")
            if enable_asr:
                if not model_status()["installed"]:
                    raise RuntimeError("Russian streaming model is not installed")

            # DIART is optional and independent from CPU live ASR. A failure to
            # initialize it must never prevent T-one recognition or WAV recording.
            diarizer = None
            diarization_error = None
            diarization_provider = "не активна"
            if enable_diarization:
                try:
                    speaker_profile = dependency_manager.status("speaker")
                    community_model = model_manager.model_status(
                        "pyannote-speaker-diarization-community-1")
                    if not speaker_profile["installed"]:
                        raise RuntimeError("Не установлен профиль «Анализ спикеров».")
                    if not speaker_profile.get("diart_available", False):
                        raise RuntimeError("DIART недоступна в профиле «Анализ спикеров»: " +
                            str(speaker_profile.get("diart_error") or "проверка импорта не пройдена"))
                    if not community_model["installed"]:
                        raise RuntimeError("Не установлена модель pyannote Community-1.")
                    import torch
                    if not torch.cuda.is_available():
                        raise RuntimeError("PyTorch не обнаружил CUDA GPU.")
                    embedding_model = model_manager.model_status("speechbrain-spkrec-ecapa-voxceleb")
                    embedding_path = embedding_model["path"] if embedding_model["installed"] else None
                    diarizer = LiveDiarizer(
                        community_model["path"], device="cuda",
                        embedding_model_directory=embedding_path,
                        speaker_profiles=speaker_profile_cache)
                    diarization_provider = torch.cuda.get_device_name(0)
                except Exception as exc:
                    diarization_error = (f"{type(exc).__name__}: {exc}\n" + "".join(
                        traceback.format_exception(type(exc), exc, exc.__traceback__, limit=30)))

            from uuid import uuid4
            session_id = uuid4().hex
            LIVE_SESSIONS[session_id] = LiveTranscriber(
                str(safe_model_path(MODEL_ID)) if enable_asr else None,
                diarizer=diarizer, enable_asr=enable_asr, enable_aec=enable_aec,
                initial_offset_seconds=float(params.get("initial_offset_seconds") or 0.0))
            diarization_diagnostics = getattr(diarizer, "diagnostics", {}) if diarizer is not None else {}
            result = {"session_id": session_id, "sample_rate_hz": 16000,
                      "provider": "CPU" if enable_asr else "disabled",
                      "asr_enabled": enable_asr,
                      "diarization_enabled": diarizer is not None,
                      "diarization_provider": diarization_provider,
                      "diarization_error": diarization_error,
                      "speaker_identity_enabled": diarization_diagnostics.get("speaker_identity_enabled", False),
                      "speaker_identity_error": diarization_diagnostics.get("speaker_identity_error") or (
                          "Модель ECAPA не установлена; известные профили и устойчивые кластеры недоступны."
                          if diarizer is not None and not diarization_diagnostics.get("speaker_identity_enabled", False)
                          else None),
                      "speaker_profiles_loaded": diarization_diagnostics.get("speaker_profiles_loaded", 0)}
        elif method == "live.audio":
            session_id = str(params.get("session_id", ""))
            session = LIVE_SESSIONS.get(session_id)
            if session is None:
                raise ValueError("Unknown live transcription session")
            sample_rate_hz = int(params.get("sample_rate_hz", 0))
            if "microphone_samples_base64" in params or "system_samples_base64" in params:
                result = session.accept_sources_base64(
                    str(params.get("microphone_samples_base64") or "") or None,
                    str(params.get("system_samples_base64") or "") or None,
                    sample_rate_hz,
                    str(params.get("far_samples_base64") or "") or None,
                    int(params["start_sample"]) if params.get("start_sample") is not None else None)
            else:
                result = session.accept_base64(
                    str(params.get("samples_base64", "")),
                    sample_rate_hz,
                    str(params.get("far_samples_base64") or "") or None)
        elif method == "live.stop":
            session_id = str(params.get("session_id", ""))
            session = LIVE_SESSIONS.pop(session_id, None)
            result = session.finish() if session is not None else {"final_text": ""}
        elif method == "audio.inspect":
            dependency_manager.configure_dll_search(("asr",))
            if not dependency_manager.status("asr")["installed"]:
                raise RuntimeError("Для чтения аудио установите профиль «Распознавание аудио».")
            result = audio_pipeline.inspect_audio(str(params.get("source_path") or ""))
        elif method == "audio.transcribe":
            required_profiles = ["asr"]
            if bool(params.get("final_diarization_enabled", True)):
                required_profiles.append("speaker")
            dependency_manager.configure_dll_search(tuple(required_profiles))
            missing = [name for name in required_profiles if not dependency_manager.status(name)["installed"]]
            if missing:
                raise RuntimeError("Не установлены профили зависимостей: " + ", ".join(missing))
            result = audio_pipeline.transcribe(params)
        elif method == "gpu.diagnostics": result = gpu_diagnostics()
        elif method == "gpu.status":
            dependency_manager.configure_dll_search(("speaker",))
            result = audio_pipeline.gpu_status()
        elif method == "gpu.plan":
            dependency_manager.configure_dll_search(("speaker",))
            result = audio_pipeline.gpu_plan(params)
        elif method == "dependencies.profile.status":
            result = dependency_manager.status(str(params.get("profile") or ""))
        elif method == "dependencies.status": result = dependency_manager.status_all()
        elif method == "dependencies.install":
            result = dependency_manager.install(str(params.get("profile") or ""))
        elif method == "dependencies.remove":
            result = dependency_manager.remove(str(params.get("profile") or ""))
        elif method == "environment.status": result = dependency_manager.status_all()
        elif method == "environment.install": result = dependency_manager.install_all()
        elif method == "environment.remove": result = dependency_manager.remove_all()
        else: raise ValueError(f"Unknown method: {method}")
        return {"id": request_id, "result": result}
    except Exception as exc:
        return {"id": request_id, "error": f"{type(exc).__name__}: {exc}"}

def main():
    # The worker protocol is UTF-8 regardless of the Windows system ANSI code page.
    if hasattr(sys.stdin, "reconfigure"):
        sys.stdin.reconfigure(encoding="utf-8", errors="strict")
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="strict")
    if "--stdio" not in sys.argv:
        print("DayBell audio worker requires --stdio", file=sys.stderr); return 2
    for line in sys.stdin:
        try:
            request = json.loads(line)
            response = dispatch(request if isinstance(request, dict) else {})
        except Exception as exc:
            response = {"id": None, "error": f"{type(exc).__name__}: {exc}"}
        sys.stdout.write(json.dumps(response, ensure_ascii=False) + "\n")
        sys.stdout.flush()
    return 0

if __name__ == "__main__":
    raise SystemExit(main())
