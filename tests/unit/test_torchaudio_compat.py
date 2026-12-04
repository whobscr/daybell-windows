from types import SimpleNamespace

from runtime.torchaudio_compat import apply_torchaudio_compat


def test_adds_legacy_backend_api_when_removed():
    module = SimpleNamespace()

    result = apply_torchaudio_compat(module)

    assert result is module
    assert result.list_audio_backends() == ["soundfile"]
    assert result.get_audio_backend() is None
    assert result.set_audio_backend("soundfile") is None


def test_preserves_existing_backend_api():
    calls = []
    module = SimpleNamespace(
        set_audio_backend=lambda backend: calls.append(backend),
        list_audio_backends=lambda: ["custom"],
        get_audio_backend=lambda: "custom",
    )

    apply_torchaudio_compat(module)

    assert module.list_audio_backends() == ["custom"]
    assert module.get_audio_backend() == "custom"
    module.set_audio_backend("custom")
    assert calls == ["custom"]
