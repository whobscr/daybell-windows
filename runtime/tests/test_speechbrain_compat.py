import sys
import types
import unittest
from unittest.mock import patch

from runtime.speechbrain_compat import apply_speechbrain_compat


class FakeLazyModule:
    def __init__(self, target="json", package=None):
        self.target = target
        self.package = package
        self.lazy_module = None


class SpeechBrainCompatTests(unittest.TestCase):
    def setUp(self):
        self.importutils = types.SimpleNamespace(LazyModule=FakeLazyModule)
        self.importer = patch(
            "runtime.speechbrain_compat.importlib.import_module",
            return_value=self.importutils,
        )
        self.importer.start()
        self.addCleanup(self.importer.stop)
        FakeLazyModule.__dict__.pop("_unused", None)
        if hasattr(FakeLazyModule, "_daybell_compat_patched"):
            delattr(FakeLazyModule, "_daybell_compat_patched")
        apply_speechbrain_compat()

    def test_inspect_caller_is_rejected_without_using_inspect(self):
        frame = types.SimpleNamespace(
            f_code=types.SimpleNamespace(
                co_filename=r"C:\\Python311\\Lib\\inspect.py"
            )
        )
        with patch("runtime.speechbrain_compat.sys._getframe", return_value=frame):
            with self.assertRaises(AttributeError):
                FakeLazyModule().ensure_module(1)

    def test_lazy_import_uses_importlib_for_regular_callers(self):
        frame = types.SimpleNamespace(
            f_code=types.SimpleNamespace(co_filename="test_speechbrain_compat.py")
        )
        expected = types.ModuleType("json")
        with (
            patch("runtime.speechbrain_compat.sys._getframe", return_value=frame),
            patch("runtime.speechbrain_compat.importlib.import_module",
                  side_effect=[self.importutils, expected]),
        ):
            # Re-apply against the fake importutils module, then load the target.
            apply_speechbrain_compat()
            lazy = FakeLazyModule("json")
            self.assertIs(lazy.ensure_module(1), expected)
            self.assertIs(lazy.lazy_module, expected)


if __name__ == "__main__":
    unittest.main()
