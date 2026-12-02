using System.Text.Json;
using DayBell.Windows.Sync;

namespace DayBell.Core.Tests;

public sealed class PersonalHubLocalProcessingContractTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void LocalResultRequestUsesThePersonalHubWireContract()
    {
        var request = new PersonalHubLocalProcessingResultRequest(
            SchemaVersion: 1,
            IdempotencyKey: "windows-run-12345678",
            ClientRunId: Guid.Parse("c1bde8a0-f2d4-48f8-a995-4f4b73e4e71a"),
            AsrModel: "faster-whisper-small",
            AsrModelVersion: "1.1",
            Language: "ru",
            FullText: "Привет",
            DiarizationModel: "pyannote-community-1",
            Speakers: [
                new PersonalHubLocalSpeakerResultDto(
                    "SPEAKER_00", null, false, false, null,
                    [1f, 0f], "speechbrain/spkrec-ecapa-voxceleb",
                    "speechbrain/spkrec-ecapa-voxceleb", "personalhub-ecapa-v1",
                    0, 1, 1)
            ],
            Turns: [new PersonalHubLocalSpeakerTurnDto("SPEAKER_00", 0, 1)],
            Segments: [new PersonalHubLocalTranscriptSegmentDto(0, 1, "Привет", "SPEAKER_00", 1)]);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(request, JsonOptions));
        var root = json.RootElement;

        Assert.Equal(1, root.GetProperty("schema_version").GetInt32());
        Assert.Equal("windows-run-12345678", root.GetProperty("idempotency_key").GetString());
        Assert.Equal("faster-whisper-small", root.GetProperty("asr_model").GetString());
        Assert.Equal("SPEAKER_00", root.GetProperty("speakers")[0].GetProperty("speaker_key").GetString());
        Assert.Equal("personalhub-ecapa-v1",
            root.GetProperty("speakers")[0].GetProperty("embedding_preprocessing").GetString());
        Assert.Equal("SPEAKER_00", root.GetProperty("segments")[0].GetProperty("speaker_key").GetString());
    }

    [Fact]
    public void SpeakerProfileCacheDeserializesEmbeddingMetadata()
    {
        const string payload = """
        {
          "schema_version": 1,
          "embedding_contract": {
            "model": "speechbrain/spkrec-ecapa-voxceleb",
            "model_version": "speechbrain/spkrec-ecapa-voxceleb",
            "preprocessing": "personalhub-ecapa-v1",
            "sample_rate": 16000,
            "channels": 1,
            "dimension": 192,
            "normalization": "l2"
          },
          "profiles": [{
            "id": "c1bde8a0-f2d4-48f8-a995-4f4b73e4e71a",
            "name": "Иван",
            "sample_count": 2,
            "embedding": [1.0, 0.0],
            "embedding_model": "speechbrain/spkrec-ecapa-voxceleb",
            "embedding_model_version": "speechbrain/spkrec-ecapa-voxceleb",
            "embedding_preprocessing": "personalhub-ecapa-v1",
            "updated_at": "2026-12-02T10:00:00Z"
          }]
        }
        """;

        var cache = JsonSerializer.Deserialize<PersonalHubSpeakerProfileCacheDto>(payload, JsonOptions);

        Assert.NotNull(cache);
        Assert.Equal(192, cache.EmbeddingContract.Dimension);
        Assert.Equal("personalhub-ecapa-v1", cache.Profiles[0].EmbeddingPreprocessing);
        Assert.Equal("Иван", cache.Profiles[0].Name);
    }
}
