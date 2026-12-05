import unittest

from runtime.live_speaker_identity import (
    PROFILE_DIMENSION,
    PROFILE_MODEL,
    PROFILE_PREPROCESSING,
    LiveSpeakerIdentityRegistry,
    validate_profile_cache,
)


def unit_vector(first=1.0, second=0.0):
    vector = [0.0] * PROFILE_DIMENSION
    vector[0] = first
    vector[1] = second
    norm = sum(value * value for value in vector) ** 0.5
    return [value / norm for value in vector]


def profile_cache(*profiles):
    return {
        "schema_version": 1,
        "embedding_contract": {
            "model": PROFILE_MODEL,
            "model_version": PROFILE_MODEL,
            "preprocessing": PROFILE_PREPROCESSING,
            "sample_rate": 16000,
            "channels": 1,
            "dimension": PROFILE_DIMENSION,
            "normalization": "l2",
        },
        "profiles": [
            {
                "id": item[0],
                "name": item[1],
                "embedding": item[2],
                "embedding_model": PROFILE_MODEL,
                "embedding_model_version": PROFILE_MODEL,
                "embedding_preprocessing": PROFILE_PREPROCESSING,
            }
            for item in profiles
        ],
    }


class LiveSpeakerIdentityTests(unittest.TestCase):
    def test_rejects_incompatible_personalhub_embedding_contract(self):
        cache = profile_cache(("profile-1", "Алиса", unit_vector()))
        cache["embedding_contract"]["preprocessing"] = "other-preprocessing"
        profiles, error = validate_profile_cache(cache)
        self.assertEqual(profiles, [])
        self.assertIn("preprocessing", error)

    def test_matches_only_compatible_confirmed_personalhub_profiles(self):
        cache = profile_cache(("profile-1", "Алиса", unit_vector()))
        registry = LiveSpeakerIdentityRegistry(None, cache)
        registry._encode = lambda _samples: unit_vector()
        result = registry.resolve([0.1] * 24000)
        self.assertEqual(result["speaker_id"], "profile:profile-1")
        self.assertEqual(result["label"], "Алиса")
        self.assertEqual(result["identity_kind"], "personalhub_profile")
        self.assertGreaterEqual(result["similarity"], 0.55)

    def test_ambiguous_profile_match_does_not_assign_global_identity(self):
        cache = profile_cache(
            ("profile-1", "Алиса", unit_vector(1.0, 0.0)),
            ("profile-2", "Борис", unit_vector(0.999, 0.045)),
        )
        registry = LiveSpeakerIdentityRegistry(None, cache)
        registry._encode = lambda _samples: unit_vector(1.0, 0.02)
        result = registry.resolve([0.1] * 24000)
        self.assertEqual(result["identity_kind"], "recording_cluster")
        self.assertTrue(result["speaker_id"].startswith("local:"))

    def test_anonymous_cluster_identity_is_stable_across_windows(self):
        registry = LiveSpeakerIdentityRegistry(None, None)
        registry._encode = lambda _samples: unit_vector()
        first = registry.resolve([0.1] * 24000)
        second = registry.resolve([0.1] * 24000)
        self.assertEqual(first["speaker_id"], second["speaker_id"])
        self.assertEqual(first["label"], second["label"])

    def test_local_clusters_are_independent_per_audio_source(self):
        registry = LiveSpeakerIdentityRegistry(None, None)
        registry._encode = lambda _samples: unit_vector()
        microphone_first = registry.resolve([0.1] * 24000, source_id="microphone")
        microphone_second = registry.resolve([0.1] * 24000, source_id="microphone")
        system = registry.resolve([0.1] * 24000, source_id="system")
        self.assertEqual(microphone_first["speaker_id"], microphone_second["speaker_id"])
        self.assertNotEqual(microphone_first["speaker_id"], system["speaker_id"])
        self.assertIn("microphone", microphone_first["speaker_id"])
        self.assertIn("system", system["speaker_id"])

    def test_distinct_voice_embedding_gets_a_separate_local_cluster(self):
        vectors = iter([unit_vector(1.0, 0.0), unit_vector(0.0, 1.0)])
        registry = LiveSpeakerIdentityRegistry(None, None)
        registry._encode = lambda _samples: next(vectors)
        first = registry.resolve([0.1] * 24000)
        second = registry.resolve([0.1] * 24000)
        self.assertNotEqual(first["speaker_id"], second["speaker_id"])


if __name__ == "__main__":
    unittest.main()
