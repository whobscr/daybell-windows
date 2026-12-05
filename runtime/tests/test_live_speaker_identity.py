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
        self.assertIsNone(result)

    def test_unmatched_voice_does_not_create_anonymous_identity(self):
        registry = LiveSpeakerIdentityRegistry(None, None)
        registry._encode = lambda _samples: unit_vector()
        self.assertIsNone(registry.resolve([0.1] * 24000))

    def test_does_not_run_ecapa_when_no_profiles_are_cached(self):
        registry = LiveSpeakerIdentityRegistry(None, None)
        registry._encode = lambda _samples: self.fail("ECAPA should not run without profiles")
        self.assertIsNone(registry.resolve([0.1] * 24000))

    def test_profile_matching_is_only_an_enrichment_layer(self):
        cache = profile_cache(("profile-1", "Алиса", unit_vector()))
        registry = LiveSpeakerIdentityRegistry(None, cache)
        registry._encode = lambda _samples: unit_vector()
        result = registry.resolve([0.1] * 24000, source_id="microphone")
        self.assertEqual(result["identity_kind"], "personalhub_profile")
        self.assertEqual(result["speaker_id"], "profile:profile-1")

if __name__ == "__main__":
    unittest.main()
