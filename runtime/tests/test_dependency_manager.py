import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from runtime import dependency_manager


class DependencyManagerTests(unittest.TestCase):
    def test_status_is_not_installed_without_private_environment(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            dependency_manager, "runtime_root", return_value=Path(temporary) / "runtime"
        ):
            result = dependency_manager.status()
            self.assertFalse(result["installed"])
            self.assertEqual(result["versions"], {})

    def test_environment_is_owned_by_daybell_runtime(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            dependency_manager, "runtime_root", return_value=Path(temporary) / "runtime"
        ):
            expected = Path(temporary) / "runtime" / "inference-packages" / "inference-packages"
            self.assertEqual(dependency_manager.environment_python(), expected)

    def test_remove_only_deletes_managed_environment(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            dependency_manager, "runtime_root", return_value=Path(temporary) / "runtime"
        ):
            root = Path(temporary) / "runtime"
            env = root / "inference-packages"
            env.mkdir(parents=True)
            marker = env / "marker.txt"
            marker.write_text("managed", encoding="utf-8")
            unrelated = root / "python311"
            unrelated.mkdir()
            (unrelated / "python.exe").write_text("private base runtime", encoding="utf-8")
            result = dependency_manager.remove()
            self.assertTrue(result["removed"])
            self.assertFalse(env.exists())
            self.assertTrue(unrelated.exists())


if __name__ == "__main__":
    unittest.main()
