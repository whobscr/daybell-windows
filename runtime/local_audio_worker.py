"""DayBell local audio sidecar. JSON-lines protocol; stdout is reserved for responses."""
from __future__ import annotations
import hashlib, json, os, platform, shutil, subprocess, sys, tarfile, tempfile, urllib.request
from pathlib import Path, PurePosixPath
from gpu_resource_manager import GpuResourceManager
from whisper_transcriber import install_model as install_whisper_model, model_status as whisper_model_status, remove_model as remove_whisper_model, transcribe as transcribe_whisper
from speaker_pipeline import diarize_and_embed
from multitrack_audio import inspect_audio_streams, prepare_audio_streams
from live_transcriber import LiveTranscriber

GPU_MANAGER = GpuResourceManager()
PROTOCOL_VERSION = "1"
RUNTIME_VERSION = "0.10.0"
LIVE_SESSIONS = {}
MODEL_ID = "sherpa-onnx-streaming-t-one-russian-2025-09-08"
MODEL_URL = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/" + MODEL_ID + ".tar.bz2"
MAX_ARCHIVE_BYTES = 512 * 1024 * 1024
REQUIRED_MODEL_FILES = ("model.onnx", "tokens.txt")

def data_root():
    root = Path(os.environ.get("LOCALAPPDATA") or (Path.home() / "AppData" / "Local"))
    return root / "DayBell"

def model_directory():
    return data_root() / "models"

def ml_environment_directory():
    return data_root() / "runtime" / "ml-env"

def safe_ml_environment_path():
    root = (data_root() / "runtime").resolve()
    target = ml_environment_directory().resolve()
    if target.parent != root:
        raise ValueError("Invalid ML environment path")
    return target

def ml_environment_python():
    target = safe_ml_environment_path()
    return target / "Scripts" / "python.exe"

def ml_environment_status():
    executable = ml_environment_python()
    expected = {
        "torch": "2.11.0+cu126", "torchaudio": "2.11.0+cu126",
        "faster-whisper": "1.2.1", "av": "18.1.1", "sherpa-onnx": "2.0.3",
        "pyannote-audio": "4.1.1", "speechbrain": "1.1.2",
        "torchcodec": "0.17.0", "ctranslate2": "4.9.1",
        "numpy": "2.2.6", "soundfile": "0.13.1"
    }
    versions = {}
    missing = []
    if executable.is_file():
        try:
            from importlib.metadata import PackageNotFoundError, version
            for package, pinned in expected.items():
                try:
                    actual = version(package)
                    versions[package] = actual
                    if actual != pinned:
                        missing.append(package + " (expected " + pinned + ", found " + actual + ")")
                except PackageNotFoundError:
                    missing.append(package)
        except Exception as exc:
            missing.append("metadata check failed: " + type(exc).__name__)
    else:
        missing = list(expected)
    gpu = gpu_diagnostics() if executable.is_file() else {}
    return {"installed": executable.is_file() and not missing,
            "python_executable": str(executable), "versions": versions,
            "missing": missing, "cuda_available": gpu.get("torch_cuda_available"),
            "torch_version": gpu.get("torch_version"),
            "requirements_file": str(Path(__file__).with_name("requirements-ml.txt"))}

def safe_model_path(model_id):
    if model_id != MODEL_ID:
        raise ValueError("Unknown model id")
    root = model_directory().resolve()
    target = (root / MODEL_ID).resolve()
    if target.parent != root:
        raise ValueError("Invalid model path")
    return target

def gpu_diagnostics():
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
            "streaming": True, "language": "ru", "provider": "CPU", "sample_rate_hz": 8000}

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
        if target.exists(): shutil.rmtree(target)
        staging.replace(target)
    return model_status()

def remove_model(model_id):
    target = safe_model_path(model_id)
    if target.exists(): shutil.rmtree(target)
    return {"id": model_id, "removed": True, "path": str(target)}


def install_ml_environment():
    requirements = Path(__file__).with_name("requirements-ml.txt")
    if not requirements.is_file():
        raise FileNotFoundError("Pinned DayBell ML requirements file is missing")
    target = safe_ml_environment_path()
    target.parent.mkdir(parents=True, exist_ok=True)
    base_python = Path(getattr(sys, "_base_executable", sys.executable)).resolve()
    if not base_python.is_file():
        raise FileNotFoundError("Private base Python executable is missing")
    if not ml_environment_python().is_file():
        subprocess.run([str(base_python), "-m", "venv", str(target)],
                       check=True, capture_output=True, text=True, timeout=180)
    python = ml_environment_python()
    if not python.is_file():
        raise RuntimeError("Python venv creation did not produce Scripts/python.exe")
    def run_pip(arguments, timeout=3600):
        completed = subprocess.run([str(python), "-m", "pip", *arguments],
            check=False, capture_output=True, text=True, timeout=timeout,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        if completed.returncode != 0:
            detail = (completed.stderr or completed.stdout)[-6000:]
            raise RuntimeError("ML dependency installation failed: " + detail)
    run_pip(["install", "--upgrade", "pip==25.3"], timeout=600)
    # CUDA 12.6 PyTorch wheels include Windows CPython 3.11 builds and support Turing-class GPUs such as the GTX 1650 (compute capability 7.5).
    # CPU fallback remains available when the NVIDIA driver/runtime is unavailable.
    run_pip(["install", "--index-url", "https://download.pytorch.org/whl/cu126",
             "--extra-index-url", "https://pypi.org/simple",
             "torch==2.11.0+cu126", "torchaudio==2.11.0+cu126"], timeout=2400)
    run_pip(["install", "--requirement", str(requirements)], timeout=3600)
    run_pip(["check"], timeout=300)
    check = subprocess.run([str(python), "-c",
        "import torch, torchaudio, av, ctranslate2, faster_whisper, sherpa_onnx, speechbrain, pyannote.audio; "
        "print(torch.__version__); print(torch.cuda.is_available())"],
        check=False, capture_output=True, text=True, timeout=180,
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    if check.returncode != 0:
        raise RuntimeError("ML runtime smoke test failed: " + (check.stderr or check.stdout)[-6000:])
    versions = subprocess.run([str(python), "-c",
        "import importlib.metadata as m, json; "
        "names=['torch','torchaudio','faster-whisper','av','sherpa-onnx','pyannote-audio','speechbrain','torchcodec','ctranslate2']; "
        "print(json.dumps({n:m.version(n) for n in names}))"],
        check=True, capture_output=True, text=True, timeout=60,
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    return {"installed": True, "python_executable": str(python),
            "versions": json.loads(versions.stdout),
            "cuda_available": "True" in check.stdout.splitlines()[-1:],
            "torch_version": check.stdout.splitlines()[0] if check.stdout else None}

def remove_ml_environment():
    target = safe_ml_environment_path()
    if target.exists():
        shutil.rmtree(target)
    return {"removed": True, "path": str(target)}

def health():
    gpu = gpu_diagnostics()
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
        elif method == "models.install": result = install_model(str(params.get("model_id", "")))
        elif method == "models.remove": result = remove_model(str(params.get("model_id", "")))
        elif method == "environment.status": result = ml_environment_status()
        elif method == "environment.install": result = install_ml_environment()
        elif method == "environment.remove": result = remove_ml_environment()
        elif method == "whisper.status": result = whisper_model_status(str(params.get("model_id", "small")))
        elif method == "whisper.install": result = install_whisper_model(str(params.get("model_id", "small")))
        elif method == "whisper.remove": result = remove_whisper_model(str(params.get("model_id", "small")))
        elif method == "audio.inspect":
            result = inspect_audio_streams(str(params.get("source_path", "")))
        elif method == "audio.prepare":
            selected = params.get("stream_indices")
            if selected is not None and (not isinstance(selected, list) or not selected or any(not isinstance(item, int) or isinstance(item, bool) for item in selected)):
                raise ValueError("stream_indices must be a non-empty list of integer stream indices")
            output_path = str(params.get("output_path", ""))
            if not output_path:
                raise ValueError("output_path is required")
            result = prepare_audio_streams(str(params.get("source_path", "")), output_path, selected)
        elif method == "live.start":
            if not model_status()["installed"]:
                raise RuntimeError("Russian streaming model is not installed")
            from uuid import uuid4
            session_id = uuid4().hex
            selected_model = str(params.get("model_id", MODEL_ID))
            selected_device = str(params.get("device", "cpu")).lower()
            num_threads = params.get("num_threads", 2)
            if selected_model != MODEL_ID:
                raise ValueError("Unsupported live ASR model")
            if selected_device != "cpu":
                raise ValueError("T-one streaming ASR currently supports CPU only")
            if isinstance(num_threads, bool) or not isinstance(num_threads, int) or not 1 <= num_threads <= 32:
                raise ValueError("num_threads must be between 1 and 32")
            LIVE_SESSIONS[session_id] = LiveTranscriber(
                str(safe_model_path(MODEL_ID)), num_threads=num_threads)
            result = {"session_id": session_id, "sample_rate_hz": 16000, "provider": "CPU"}
        elif method == "live.audio":
            session_id = str(params.get("session_id", ""))
            session = LIVE_SESSIONS.get(session_id)
            if session is None:
                raise ValueError("Unknown live transcription session")
            result = session.accept_base64(
                str(params.get("samples_base64", "")),
                int(params.get("sample_rate_hz", 0)))
        elif method == "live.stop":
            session_id = str(params.get("session_id", ""))
            session = LIVE_SESSIONS.pop(session_id, None)
            result = session.finish() if session is not None else {"final_text": ""}
        elif method == "audio.transcribe":
            source_path = str(params.get("source_path", ""))
            hf_token = str(params.get("hf_token", "")).strip()
            if not hf_token:
                raise ValueError("A Hugging Face token is required for local speaker diarization")
            work_root = data_root() / "local-audio-work"
            work_root.mkdir(parents=True, exist_ok=True)
            with tempfile.TemporaryDirectory(prefix="recording-", dir=work_root) as temporary:
                selected_streams = params.get("stream_indices")
                if selected_streams is not None and (not isinstance(selected_streams, list) or not selected_streams or any(not isinstance(item, int) or isinstance(item, bool) for item in selected_streams)):
                    raise ValueError("stream_indices must be a non-empty list of integer stream indices")
                prepared_path = str(Path(temporary) / "prepared.wav")
                prepare_audio_streams(source_path, prepared_path, selected_streams)
                result = transcribe_whisper(
                    prepared_path,
                    str(params.get("model_id", "small")),
                    str(params.get("language", "ru")),
                    int(params.get("beam_size", 5)),
                    bool(params.get("word_timestamps", True)))
                result["source_name"] = Path(source_path).name
                speaker_result = diarize_and_embed(
                    prepared_path, hf_token,
                    params.get("profiles") if isinstance(params.get("profiles"), list) else [],
                    result.get("segments", []),
                    prefer_gpu=True)
                result.update(speaker_result)
        elif method == "gpu.status": result = GPU_MANAGER.status()
        elif method == "gpu.plan":
            result = GPU_MANAGER.plan(
                str(params.get("model_role", "")),
                params.get("required_vram_mb"),
                bool(params.get("prefer_gpu", True)),
                bool(params.get("allow_cpu_fallback", True)))
        else: raise ValueError(f"Unknown method: {method}")
        return {"id": request_id, "result": result}
    except Exception as exc:
        return {"id": request_id, "error": f"{type(exc).__name__}: {exc}"}

def main():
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
