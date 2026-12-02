"""Conservative, cross-process GPU arbitration for DayBell's local audio worker.

The manager never assumes that the GPU has the advertised VRAM free: it queries
PyTorch at acquisition time and serializes CUDA model leases across worker processes.
"""
from __future__ import annotations

import contextlib
import gc
import os
import threading
import time
from dataclasses import dataclass
from pathlib import Path
from typing import Iterator

_DEFAULT_VRAM_MB = {
    "whisper": 2048,
    "diarization": 1536,
    "speaker_embedding": 768,
    "streaming_asr": 512,
}
_HEADROOM_MB = 512
_MAX_GPU_FRACTION = 0.75
_LOCK = threading.Lock()


@dataclass(frozen=True)
class GpuSnapshot:
    available: bool
    name: str | None = None
    total_vram_mb: int | None = None
    free_vram_mb: int | None = None
    used_vram_mb: int | None = None
    cuda_version: str | None = None
    error: str | None = None

    def to_dict(self) -> dict:
        return {
            "available": self.available,
            "name": self.name,
            "total_vram_mb": self.total_vram_mb,
            "free_vram_mb": self.free_vram_mb,
            "used_vram_mb": self.used_vram_mb,
            "cuda_version": self.cuda_version,
            "error": self.error,
        }


@dataclass(frozen=True)
class GpuPlan:
    device: str
    model_role: str
    estimated_vram_mb: int
    available_budget_mb: int
    reason: str


@dataclass(frozen=True)
class GpuLease:
    device: str
    model_role: str
    estimated_vram_mb: int
    snapshot: GpuSnapshot


def _runtime_root() -> Path:
    local = Path(os.environ.get("LOCALAPPDATA") or (Path.home() / "AppData" / "Local"))
    root = (local / "DayBell" / "runtime").resolve()
    expected = (local / "DayBell").resolve()
    if root.parent != expected:
        raise ValueError("Invalid DayBell GPU lock directory")
    return root


def get_gpu_snapshot() -> GpuSnapshot:
    try:
        import torch
        if not torch.cuda.is_available():
            return GpuSnapshot(False, cuda_version=getattr(torch.version, "cuda", None),
                               error="CUDA is not available in the installed PyTorch runtime")
        free_bytes, total_bytes = torch.cuda.mem_get_info(0)
        total = int(total_bytes // (1024 * 1024))
        free = int(free_bytes // (1024 * 1024))
        return GpuSnapshot(
            True, name=torch.cuda.get_device_name(0), total_vram_mb=total,
            free_vram_mb=free, used_vram_mb=max(0, total - free),
            cuda_version=getattr(torch.version, "cuda", None))
    except ImportError:
        return GpuSnapshot(False, error="PyTorch is not installed in the selected runtime")
    except Exception as exc:
        return GpuSnapshot(False, error=f"{type(exc).__name__}: {exc}")


def create_gpu_plan(model_role: str, snapshot: GpuSnapshot | None = None,
                    required_vram_mb: int | None = None,
                    prefer_gpu: bool = True, allow_cpu_fallback: bool = True) -> GpuPlan:
    current = snapshot or get_gpu_snapshot()
    if model_role not in _DEFAULT_VRAM_MB:
        raise ValueError(f"Unknown local audio model role: {model_role}")
    required = required_vram_mb if required_vram_mb is not None else _DEFAULT_VRAM_MB[model_role]
    if isinstance(required, bool) or not isinstance(required, int) or required <= 0 or required > 65536:
        raise ValueError("required_vram_mb must be an integer between 1 and 65536")
    if not prefer_gpu:
        if not allow_cpu_fallback:
            raise RuntimeError("GPU was disabled and CPU fallback is not allowed")
        return GpuPlan("cpu", model_role, required, 0, "GPU use was not requested")
    if current.available and current.total_vram_mb is not None and current.free_vram_mb is not None:
        budget = min(max(0, current.free_vram_mb - _HEADROOM_MB),
                     int(current.total_vram_mb * _MAX_GPU_FRACTION))
        if required <= budget:
            return GpuPlan("cuda:0", model_role, required, budget,
                           "CUDA is available and the requested model fits the current VRAM budget")
        reason = (f"Insufficient safe VRAM budget: need {required} MB, "
                  f"available budget is {budget} MB")
    else:
        budget = 0
        reason = current.error or "CUDA is unavailable"
    if allow_cpu_fallback:
        return GpuPlan("cpu", model_role, required, budget, reason + "; using CPU fallback")
    raise RuntimeError(reason)


@contextlib.contextmanager
def _cross_process_gpu_lock(timeout_seconds: float) -> Iterator[None]:
    if timeout_seconds < 0 or timeout_seconds > 86400:
        raise ValueError("timeout_seconds must be between 0 and 86400")
    root = _runtime_root()
    root.mkdir(parents=True, exist_ok=True)
    lock_path = root / "gpu-resource.lock"
    if lock_path.parent.resolve() != root:
        raise ValueError("Invalid GPU lock path")
    deadline = time.monotonic() + timeout_seconds
    if not _LOCK.acquire(timeout=timeout_seconds):
        raise TimeoutError("Timed out waiting for the in-process DayBell GPU lease")
    try:
        handle = lock_path.open("a+b")
        try:
            if os.name == "nt":
                import msvcrt
                handle.seek(0)
                if lock_path.stat().st_size == 0:
                    handle.write(b"0")
                    handle.flush()
                while True:
                    try:
                        handle.seek(0)
                        msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
                        break
                    except OSError:
                        if time.monotonic() >= deadline:
                            raise TimeoutError("Timed out waiting for the DayBell GPU lease")
                        time.sleep(0.1)
                try:
                    yield
                finally:
                    handle.seek(0)
                    msvcrt.locking(handle.fileno(), msvcrt.LK_UNLCK, 1)
            else:
                import fcntl
                while True:
                    try:
                        fcntl.flock(handle.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
                        break
                    except BlockingIOError:
                        if time.monotonic() >= deadline:
                            raise TimeoutError("Timed out waiting for the DayBell GPU lease")
                        time.sleep(0.1)
                try:
                    yield
                finally:
                    fcntl.flock(handle.fileno(), fcntl.LOCK_UN)
        finally:
            handle.close()
    finally:
        _LOCK.release()


class GpuResourceManager:
    """Serializes CUDA inference across DayBell worker processes."""

    def status(self) -> dict:
        return get_gpu_snapshot().to_dict()

    def plan(self, model_role: str, required_vram_mb: int | None = None,
             prefer_gpu: bool = True, allow_cpu_fallback: bool = True) -> dict:
        snapshot = get_gpu_snapshot()
        plan = create_gpu_plan(model_role, snapshot, required_vram_mb,
                               prefer_gpu, allow_cpu_fallback)
        return {
            "device": plan.device, "model_role": plan.model_role,
            "estimated_vram_mb": plan.estimated_vram_mb,
            "available_budget_mb": plan.available_budget_mb,
            "reason": plan.reason, "gpu": snapshot.to_dict(),
        }

    @contextlib.contextmanager
    def acquire(self, model_role: str, required_vram_mb: int | None = None,
                prefer_gpu: bool = True, allow_cpu_fallback: bool = True,
                timeout_seconds: float = 900) -> Iterator[GpuLease]:
        # CPU inference does not reserve the GPU and may run concurrently.
        initial = create_gpu_plan(model_role, required_vram_mb=required_vram_mb,
                                  prefer_gpu=prefer_gpu,
                                  allow_cpu_fallback=allow_cpu_fallback)
        if initial.device == "cpu":
            snapshot = get_gpu_snapshot()
            yield GpuLease("cpu", model_role, initial.estimated_vram_mb, snapshot)
            return

        cpu_lease = None
        with _cross_process_gpu_lock(timeout_seconds):
            # Recheck after acquiring the global lock: another process may have
            # allocated VRAM while this process was waiting.
            snapshot = get_gpu_snapshot()
            plan = create_gpu_plan(model_role, snapshot, required_vram_mb,
                                   prefer_gpu=True, allow_cpu_fallback=allow_cpu_fallback)
            if plan.device == "cpu":
                cpu_lease = GpuLease("cpu", model_role, plan.estimated_vram_mb, snapshot)
            else:
                try:
                    yield GpuLease("cuda:0", model_role, plan.estimated_vram_mb, snapshot)
                finally:
                    try:
                        import torch
                        if torch.cuda.is_available():
                            torch.cuda.empty_cache()
                    except Exception:
                        pass
                    gc.collect()
        if cpu_lease is not None:
            yield cpu_lease
