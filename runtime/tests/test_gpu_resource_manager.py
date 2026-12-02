import importlib.util
import tempfile
import unittest
import sys
from contextlib import nullcontext
from pathlib import Path
from unittest.mock import patch

MODULE = Path(__file__).resolve().parents[1] / "gpu_resource_manager.py"
SPEC = importlib.util.spec_from_file_location("daybell_gpu_resource_manager", MODULE)
gpu = importlib.util.module_from_spec(SPEC)
assert SPEC.loader is not None
sys.modules[SPEC.name] = gpu
SPEC.loader.exec_module(gpu)


class GpuPlanningTests(unittest.TestCase):
    def test_selects_cuda_when_estimate_fits_safe_budget(self):
        snapshot = gpu.GpuSnapshot(True, "Test GPU", 4096, 3500, 596, "12.6")
        plan = gpu.create_gpu_plan("diarization", snapshot)
        self.assertEqual(plan.device, "cuda:0")
        self.assertGreaterEqual(plan.available_budget_mb, plan.estimated_vram_mb)

    def test_selects_cpu_when_estimate_exceeds_safe_budget(self):
        snapshot = gpu.GpuSnapshot(True, "Test GPU", 4096, 1200, 2896, "12.6")
        plan = gpu.create_gpu_plan("whisper", snapshot)
        self.assertEqual(plan.device, "cpu")
        self.assertIn("Insufficient safe VRAM", plan.reason)

    def test_cuda_unavailable_uses_cpu_fallback(self):
        snapshot = gpu.GpuSnapshot(False, error="driver unavailable")
        plan = gpu.create_gpu_plan("speaker_embedding", snapshot)
        self.assertEqual(plan.device, "cpu")
        self.assertIn("driver unavailable", plan.reason)

    def test_cuda_unavailable_can_be_configured_as_error(self):
        snapshot = gpu.GpuSnapshot(False, error="driver unavailable")
        with self.assertRaises(RuntimeError):
            gpu.create_gpu_plan("whisper", snapshot, allow_cpu_fallback=False)

    def test_unknown_model_role_is_rejected(self):
        with self.assertRaises(ValueError):
            gpu.create_gpu_plan("unknown", gpu.GpuSnapshot(False))

    def test_invalid_vram_estimate_is_rejected(self):
        with self.assertRaises(ValueError):
            gpu.create_gpu_plan("whisper", gpu.GpuSnapshot(False), True)

    def test_cpu_lease_does_not_create_gpu_lock(self):
        with tempfile.TemporaryDirectory() as temporary, patch.dict(
            "os.environ", {"LOCALAPPDATA": temporary}
        ), patch.object(gpu, "get_gpu_snapshot", return_value=gpu.GpuSnapshot(False)):
            with gpu.GpuResourceManager().acquire("whisper") as lease:
                self.assertEqual(lease.device, "cpu")
            self.assertFalse((Path(temporary) / "DayBell" / "runtime" /
                              "gpu-resource.lock").exists())

    def test_gpu_lease_rechecks_memory_after_lock(self):
        snapshot = gpu.GpuSnapshot(True, "Test GPU", 4096, 3500, 596, "12.6")
        manager = gpu.GpuResourceManager()
        with patch.object(gpu, "get_gpu_snapshot", return_value=snapshot), \
             patch.object(gpu, "_cross_process_gpu_lock", return_value=nullcontext()):
            with manager.acquire("diarization") as lease:
                self.assertEqual(lease.device, "cuda:0")
                self.assertEqual(lease.snapshot.free_vram_mb, 3500)

    def test_gpu_lock_is_daybell_scoped_and_released_after_exception(self):
        with tempfile.TemporaryDirectory() as temporary, patch.dict(
            "os.environ", {"LOCALAPPDATA": temporary}
        ):
            with self.assertRaisesRegex(RuntimeError, "test failure"):
                with gpu._cross_process_gpu_lock(1):
                    lock_file = Path(temporary) / "DayBell" / "runtime" / "gpu-resource.lock"
                    self.assertTrue(lock_file.is_file())
                    raise RuntimeError("test failure")
            # A second acquisition proves the first lease released both locks.
            with gpu._cross_process_gpu_lock(1):
                self.assertTrue(lock_file.is_file())

    def test_lock_timeout_is_bounded(self):
        with self.assertRaises(ValueError):
            with gpu._cross_process_gpu_lock(-1):
                pass


if __name__ == "__main__":
    unittest.main()
