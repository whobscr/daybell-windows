using System.Buffers.Binary;
using DayBell.Windows.Runtime;
using Xunit;

namespace DayBell.Core.Tests;

public sealed class LiveAudioReliabilityTests
{
    [Fact]
    public void DriftCorrector_StaysWithinConfiguredCorrectionBound()
    {
        var corrector = new AudioClockDriftCorrector();

        for (var index = 0; index < 2_000; index++)
            corrector.GetInputSampleCount(1_600, index % 2 == 0 ? 4_000 : 1_000, 3_200);

        Assert.InRange(corrector.CurrentCorrection,
            -AudioClockDriftCorrector.MaximumCorrection,
            AudioClockDriftCorrector.MaximumCorrection);
    }

    [Fact]
    public async Task WavRecorder_DurationUsesStereoSampleCount()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"daybell-live-duration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "recording.wav");
        try
        {
            await using var recorder = new LiveAudioWavRecorder(path);
            recorder.Write(new float[1_600]);
            Assert.Equal(0.1, recorder.DurationSeconds, precision: 6);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task WavRecorder_WritesMicrophoneAndSystemAudioAsStereoPcm()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"daybell-live-mixed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "recording.wav");
        try
        {
            await using (var recorder = new LiveAudioWavRecorder(path))
            {
                recorder.Write(new LiveAudioFrame(
                    [0.5f, -0.5f],
                    [0.25f, -0.25f],
                    [0.375f, -0.375f]));
            }

            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(22, 2)));
            Assert.Equal((ushort)4, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(32, 2)));
            Assert.Equal(8u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(40, 4)));
            Assert.Equal((short)16384, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(44, 2)));
            Assert.Equal((short)8192, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(46, 2)));
            Assert.Equal((short)-16384, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(48, 2)));
            Assert.Equal((short)-8192, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(50, 2)));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task WavRecorder_WritesRecoverableStereo16KhzPcm()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"daybell-live-audio-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "recording.wav");
        try
        {
            await using (var recorder = new LiveAudioWavRecorder(path))
            {
                recorder.Write([0f, 0.5f, -0.5f, 1f, -1f]);
                Assert.Equal(20, recorder.BytesWritten);
            }

            var recoveredBytes = LiveAudioWavRecorder.RecoverInterruptedRecording(path);
            var bytes = await File.ReadAllBytesAsync(path);

            Assert.Equal(20, recoveredBytes);
            Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
            Assert.Equal("WAVE", System.Text.Encoding.ASCII.GetString(bytes, 8, 4));
            Assert.Equal(46u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4)));
            Assert.Equal(20u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(40, 4)));
            Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(22, 2)));
            Assert.Equal((ushort)4, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(32, 2)));
            Assert.Equal(16_000u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(24, 4)));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
