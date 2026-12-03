"""Allowlisted DayBell model downloads into a private, app-owned directory."""
from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path

CATALOG = {
    "faster-whisper-small": {
        "name": "Whisper small",
        "repository": "Systran/faster-whisper-small",
        "estimated_size_gb": 0.5,
        "requires_token": False,
        "required_files": ("model.bin", "config.json", "tokenizer.json"),
        "language": "multilingual",
        "provider": "CTranslate2",
        "compute_type": "int8_float16",
    },
    "faster-whisper-medium": {
        "name": "Whisper medium",
        "repository": "Systran/faster-whisper-medium",
        "estimated_size_gb": 1.5,
        "requires_token": False,
        "required_files": ("model.bin", "config.json", "tokenizer.json"),
        "language": "multilingual",
        "provider": "CTranslate2",
        "compute_type": "int8_float16",
    },
    "faster-whisper-large-v3-turbo": {
        "name": "Whisper large-v3-turbo",
        "repository": "mobiuslabsgmbh/faster-whisper-large-v3-turbo",
        "estimated_size_gb": 1.6,
        "requires_token": False,
        "required_files": ("model.bin", "config.json", "tokenizer.json"),
        "language": "multilingual",
        "provider": "CTranslate2",
        "compute_type": "int8_float16",
    },
    "pyannote-speaker-diarization-community-1": {
        "name": "pyannote Community-1",
        "repository": "pyannote/speaker-diarization-community-1",
        "estimated_size_gb": 0.04,
        "requires_token": True,
        "required_files": (
            "config.yaml", "segmentation/pytorch_model.bin",
            "embedding/pytorch_model.bin", "plda/plda.npz", "plda/xvec_transform.npz",
        ),
        "language": "multilingual",
        "provider": "pyannote.audio",
        "compute_type": "auto",
    },
    "speechbrain-spkrec-ecapa-voxceleb": {
        "name": "SpeechBrain ECAPA-TDNN",
        "repository": "speechbrain/spkrec-ecapa-voxceleb",
        "estimated_size_gb": 0.09,
        "requires_token": False,
        "required_files": (
            "hyperparams.yaml", "embedding_model.ckpt", "mean_var_norm_emb.ckpt",
            "classifier.ckpt", "label_encoder.txt",
        ),
        "language": "speaker embeddings",
        "provider": "SpeechBrain",
        "compute_type": "auto",
    },
}
HF_HUB_VERSION = "0.34.4"


def data_root() -> Path:
    root = Path(os.environ.get("LOCALAPPDATA") or (Path.home() / "AppData" / "Local"))
    return root / "DayBell"


def models_root() -> Path:
    return data_root() / "models"


def packages_root() -> Path:
    return data_root() / "runtime" / "ml-packages"


def _catalog_entry(model_id: str) -> dict:
    if model_id not in CATALOG:
        raise ValueError("Unknown or unsupported model id")
    return CATALOG[model_id]


def _model_path(model_id: str) -> Path:
    root = models_root().resolve()
    target = (root / model_id).resolve()
    if target.parent != root:
        raise ValueError("Invalid model path")
    return target


def _is_installed(model_id: str) -> bool:
    target = _model_path(model_id)
    entry = _catalog_entry(model_id)
    return target.is_dir() and all(
        (target / filename).is_file() and (target / filename).stat().st_size > 0
        for filename in entry["required_files"]
    )


def model_status(model_id: str) -> dict:
    entry = _catalog_entry(model_id)
    target = _model_path(model_id)
    return {
        "id": model_id,
        "name": entry["name"],
        "repository": entry["repository"],
        "installed": _is_installed(model_id),
        "path": str(target),
        "estimated_size_gb": entry["estimated_size_gb"],
        "requires_token": entry["requires_token"],
        "language": entry["language"],
        "provider": entry["provider"],
        "compute_type": entry["compute_type"],
    }


def list_models() -> list[dict]:
    return [model_status(model_id) for model_id in CATALOG]


def _ensure_huggingface_hub() -> None:
    package_dir = packages_root()
    package_dir.mkdir(parents=True, exist_ok=True)
    package_path = str(package_dir)
    if package_path not in sys.path:
        sys.path.insert(0, package_path)
    try:
        import huggingface_hub  # noqa: F401
        return
    except ImportError:
        pass

    command = [
        sys.executable, "-m", "pip", "install", "--disable-pip-version-check",
        "--upgrade", "--target", package_path, f"huggingface_hub=={HF_HUB_VERSION}", "hf_xet>=1.1.0",
    ]
    environment = os.environ.copy()
    environment["PYTHONPATH"] = package_path + os.pathsep + environment.get("PYTHONPATH", "")
    completed = subprocess.run(
        command, capture_output=True, text=True, timeout=900, check=False, env=environment,
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    )
    if completed.returncode != 0:
        details = (completed.stderr or completed.stdout)[-5000:]
        raise RuntimeError(f"Не удалось подготовить загрузчик Hugging Face: {details}")
    import importlib
    importlib.invalidate_caches()
    if package_path not in sys.path:
        sys.path.insert(0, package_path)
    import huggingface_hub  # noqa: F401


def install_model(model_id: str, token: str | None = None) -> dict:
    entry = _catalog_entry(model_id)
    if entry["requires_token"] and not token:
        raise ValueError("Для pyannote Community-1 нужен Hugging Face token с доступом к модели")
    if _is_installed(model_id):
        return model_status(model_id)

    _ensure_huggingface_hub()
    from huggingface_hub import snapshot_download

    root = models_root()
    root.mkdir(parents=True, exist_ok=True)
    target = _model_path(model_id)
    staging = root / (model_id + ".installing")
    backup = root / (model_id + ".backup")
    # Keep an interrupted staging directory so Hugging Face can resume partial files.
    staging.mkdir(parents=True, exist_ok=True)
    try:
        snapshot_download(
            repo_id=entry["repository"],
            local_dir=str(staging),
            token=token or None,
            max_workers=4,
        )
        for filename in entry["required_files"]:
            required = staging / filename
            if not required.is_file() or required.stat().st_size == 0:
                raise RuntimeError(f"В репозитории модели отсутствует обязательный файл: {filename}")
        metadata = {
            "id": model_id,
            "repository": entry["repository"],
            "installed_at_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
            "required_files": list(entry["required_files"]),
        }
        (staging / "daybell-install.json").write_text(
            json.dumps(metadata, ensure_ascii=False, indent=2), encoding="utf-8"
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
    except Exception:
        # Keep partial downloads; snapshot_download can resume them on the next attempt.
        raise
    return model_status(model_id)


def remove_model(model_id: str) -> dict:
    target = _model_path(model_id)
    root = models_root()
    staging = root / (model_id + ".installing")
    backup = root / (model_id + ".backup")
    if target.exists():
        shutil.rmtree(target)
    if staging.exists():
        shutil.rmtree(staging)
    if backup.exists():
        shutil.rmtree(backup)
    return {"id": model_id, "removed": True, "path": str(target)}
