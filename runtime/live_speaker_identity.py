"""ECAPA-based stable speaker identity for the live DIART pipeline.

The registry is recording-local unless a confirmed PersonalHub profile matches.
It never enrolls profiles or persists embeddings.
"""
from __future__ import annotations

import math
from pathlib import Path


PROFILE_MODEL = "speechbrain/spkrec-ecapa-voxceleb"
PROFILE_PREPROCESSING = "personalhub-ecapa-v1"
PROFILE_SAMPLE_RATE = 16000
PROFILE_DIMENSION = 192
PROFILE_THRESHOLD = 0.55
PROFILE_MARGIN = 0.08
CLUSTER_THRESHOLD = 0.65
CLUSTER_MARGIN = 0.08
MIN_SPEECH_SECONDS = 1.5
MIN_SEGMENT_SECONDS = 0.25
MAX_SPEECH_SECONDS = 30.0
EMBEDDING_CHUNK_SECONDS = 8.0


def _normalise(vector: list[float]) -> list[float]:
    norm = math.sqrt(sum(value * value for value in vector))
    if not math.isfinite(norm) or norm <= 1e-12:
        raise ValueError("ECAPA returned an invalid zero-norm embedding")
    return [value / norm for value in vector]


def _cosine(left: list[float], right: list[float]) -> float:
    if len(left) != len(right) or not left:
        return -1.0
    return sum(a * b for a, b in zip(left, right, strict=True))


def validate_profile_cache(cache: dict | None) -> tuple[list[dict], str | None]:
    if not cache:
        return [], None
    if cache.get("schema_version") != 1:
        return [], "Неподдерживаемая версия ECAPA profile cache"
    contract = cache.get("embedding_contract") or {}
    expected = {
        "model": PROFILE_MODEL,
        "model_version": PROFILE_MODEL,
        "preprocessing": PROFILE_PREPROCESSING,
        "sample_rate": PROFILE_SAMPLE_RATE,
        "channels": 1,
        "dimension": PROFILE_DIMENSION,
        "normalization": "l2",
    }
    mismatches = [key for key, value in expected.items() if contract.get(key) != value]
    if mismatches:
        return [], "Несовместимый контракт ECAPA PersonalHub: " + ", ".join(mismatches)
    profiles = []
    for item in cache.get("profiles") or []:
        try:
            embedding = [float(value) for value in item["embedding"]]
            if len(embedding) != PROFILE_DIMENSION or not all(math.isfinite(x) for x in embedding):
                continue
            norm = math.sqrt(sum(value * value for value in embedding))
            if not 0.98 <= norm <= 1.02:
                continue
            if item.get("embedding_model") != PROFILE_MODEL:
                continue
            if item.get("embedding_model_version") != PROFILE_MODEL:
                continue
            if item.get("embedding_preprocessing") != PROFILE_PREPROCESSING:
                continue
            profile_id = str(item["id"])
            profile_name = str(item["name"]).strip()
            if not profile_id or not profile_name:
                continue
            profiles.append({
                "id": profile_id,
                "name": profile_name,
                "embedding": _normalise(embedding),
            })
        except (KeyError, TypeError, ValueError):
            continue
    return profiles, None


class LiveSpeakerIdentityRegistry:
    """Maps short-window DIART labels to stable recording-local/profile identities."""

    def __init__(self, model_directory: str | None, profile_cache: dict | None = None,
                 encoder=None, encoder_factory=None):
        self._model_directory = Path(model_directory).resolve() if model_directory else None
        self._profiles, self._cache_error = validate_profile_cache(profile_cache)
        self._encoder = encoder
        self._encoder_factory = encoder_factory
        self._clusters: dict[str, list[dict]] = {}
        self._next_cluster: dict[str, int] = {}
        self._error: str | None = self._cache_error

    @property
    def enabled(self) -> bool:
        return self._model_directory is not None or self._encoder is not None

    @property
    def error(self) -> str | None:
        return self._error

    @property
    def profile_count(self) -> int:
        return len(self._profiles)

    @staticmethod
    def _speechbrain_encoder(model_directory: Path):
        import os
        from audio_pipeline import _load_speaker_encoder

        cache_root = Path(os.environ.get("HF_HOME", str(Path.home() / ".cache" / "huggingface")))
        savedir = cache_root / "speaker-embedding-ecapa-live"
        savedir.mkdir(parents=True, exist_ok=True)
        return _load_speaker_encoder(model_directory, savedir, "cpu")

    def _load_encoder(self):
        if self._encoder is not None:
            return self._encoder
        if self._encoder_factory is not None:
            self._encoder = self._encoder_factory()
        elif self._model_directory is not None:
            import torch
            # Keep live ECAPA on CPU so it does not compete with DIART for the
            # GTX 1650 / 4 GiB class of GPU used by the Windows client.
            torch.set_num_threads(max(1, min(2, torch.get_num_threads())))
            self._encoder = self._speechbrain_encoder(self._model_directory)
        else:
            raise RuntimeError("ECAPA model is not installed")
        return self._encoder

    def _encode(self, samples) -> list[float] | None:
        import numpy as np
        import torch

        audio = np.asarray(samples, dtype=np.float32).reshape(-1)
        if audio.size < int(MIN_SPEECH_SECONDS * PROFILE_SAMPLE_RATE):
            return None
        if audio.size > int(MAX_SPEECH_SECONDS * PROFILE_SAMPLE_RATE):
            audio = audio[:int(MAX_SPEECH_SECONDS * PROFILE_SAMPLE_RATE)]
        if not np.isfinite(audio).all():
            return None
        audio = np.clip(audio, -1.0, 1.0)
        encoder = self._load_encoder()
        chunk_size = int(EMBEDDING_CHUNK_SECONDS * PROFILE_SAMPLE_RATE)
        vectors = []
        for offset in range(0, audio.size, chunk_size):
            crop = audio[offset:offset + chunk_size]
            if crop.size < int(MIN_SPEECH_SECONDS * PROFILE_SAMPLE_RATE):
                continue
            waveform = torch.from_numpy(crop.copy()).to(dtype=torch.float32)
            with torch.inference_mode():
                encoded = encoder.encode_batch(waveform.unsqueeze(0))
            vector = [float(value) for value in encoded.detach().cpu().reshape(-1).tolist()]
            if len(vector) != PROFILE_DIMENSION:
                raise ValueError(f"ECAPA embedding dimension is {len(vector)}, expected {PROFILE_DIMENSION}")
            vectors.append(_normalise(vector))
        if not vectors:
            return None
        mean = [
            sum(vector[index] for vector in vectors) / len(vectors)
            for index in range(PROFILE_DIMENSION)
        ]
        return _normalise(mean)

    @staticmethod
    def _best_match(embedding: list[float], candidates: list[dict], threshold: float,
                    margin: float) -> tuple[dict | None, float]:
        ranked = sorted(
            ((_cosine(embedding, item["embedding"]), item) for item in candidates),
            key=lambda pair: pair[0], reverse=True,
        )
        if not ranked or ranked[0][0] < threshold:
            return None, ranked[0][0] if ranked else -1.0
        if len(ranked) > 1 and ranked[0][0] - ranked[1][0] < margin:
            return None, ranked[0][0]
        return ranked[0][1], ranked[0][0]

    def resolve(self, samples, source_id: str = "mixed") -> dict | None:
        """Return a stable identity scoped to one independent audio source."""
        try:
            embedding = self._encode(samples)
            if embedding is None:
                return None

            profile, score = self._best_match(
                embedding, self._profiles, PROFILE_THRESHOLD, PROFILE_MARGIN)
            if profile is not None:
                return {
                    "speaker_id": "profile:" + profile["id"],
                    "label": profile["name"],
                    "similarity": score,
                    "profile_id": profile["id"],
                    "identity_kind": "personalhub_profile",
                }

            source_id = str(source_id or "mixed")
            source_clusters = self._clusters.setdefault(source_id, [])
            cluster, score = self._best_match(
                embedding, source_clusters, CLUSTER_THRESHOLD, CLUSTER_MARGIN)
            if cluster is not None:
                count = cluster["sample_count"]
                cluster["embedding"] = _normalise([
                    (old * count + new) / (count + 1)
                    for old, new in zip(cluster["embedding"], embedding, strict=True)
                ])
                cluster["sample_count"] = count + 1
                return {
                    "speaker_id": cluster["speaker_id"],
                    "label": cluster["label"],
                    "similarity": score,
                    "profile_id": None,
                    "identity_kind": "recording_cluster",
                }

            cluster_number = self._next_cluster.get(source_id, 1)
            self._next_cluster[source_id] = cluster_number + 1
            cluster_id = f"local:{source_id}:{cluster_number:04d}"
            label = f"Говорящий {cluster_number}"
            cluster = {
                "speaker_id": cluster_id,
                "label": label,
                "embedding": embedding,
                "sample_count": 1,
            }
            source_clusters.append(cluster)
            return {
                "speaker_id": cluster_id,
                "label": label,
                "similarity": None,
                "profile_id": None,
                "identity_kind": "recording_cluster",
            }
        except Exception as exc:
            self._error = f"{type(exc).__name__}: {exc}"
            return None
