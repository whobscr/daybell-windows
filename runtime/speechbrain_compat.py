"""SpeechBrain compatibility fixes for Python's inspect module on Windows."""
from __future__ import annotations

import importlib
import os
import sys

_import_module = importlib.import_module


def apply_speechbrain_compat() -> None:
    """Avoid recursive inspect calls in SpeechBrain's LazyModule on Windows.

    SpeechBrain checks whether a lazy import was triggered by inspect.py by
    calling inspect.getframeinfo(). That function itself probes sys.modules and
    can access another SpeechBrain LazyModule, recursively entering this method.
    Inspect the caller's code filename directly instead; this also handles
    Windows backslashes without invoking inspect at all.
    """
    importutils = _import_module("speechbrain.utils.importutils")
    lazy_module_type = importutils.LazyModule
    if getattr(lazy_module_type, "_daybell_compat_patched", False):
        return

    def ensure_module(self, stacklevel: int):
        try:
            caller_filename = sys._getframe(stacklevel + 1).f_code.co_filename
        except (AttributeError, ValueError):
            caller_filename = ""

        normalized_filename = caller_filename.replace("\\", "/")
        if os.path.basename(normalized_filename) == "inspect.py":
            raise AttributeError()

        if self.lazy_module is None:
            try:
                if self.package is None:
                    self.lazy_module = _import_module(self.target)
                else:
                    self.lazy_module = _import_module(
                        f".{self.target}", self.package
                    )
            except Exception as exc:
                raise ImportError(f"Lazy import of {self!r} failed") from exc

        return self.lazy_module

    lazy_module_type.ensure_module = ensure_module
    lazy_module_type._daybell_compat_patched = True
