"""Compatibility shims for SpeechBrain releases using legacy TorchAudio APIs.

TorchAudio's dispatcher no longer supports selecting a global backend. These
legacy methods are retained as no-ops/adapters only for dependencies that
still call them; actual audio I/O continues through TorchAudio's dispatcher.
"""
from __future__ import annotations


def apply_torchaudio_compat(module=None):
    """Provide removed backend-selection helpers expected by older SpeechBrain."""
    if module is None:
        import torchaudio as module

    if not hasattr(module, "set_audio_backend"):
        module.set_audio_backend = lambda backend: None
    if not hasattr(module, "list_audio_backends"):
        module.list_audio_backends = lambda: ["soundfile"]
    if not hasattr(module, "get_audio_backend"):
        module.get_audio_backend = lambda: None
    return module
