using System.IO;
using DayBell.Windows.Runtime;
using Xunit;

namespace DayBell.Core.Tests;

public sealed class LiveAudioWavRecorderTests
{
    [Fact]
    public async Task WritesMono16KhzPcm16Waveform()
    {
        var path = Path.Combine(Path.GetTempPath(), $"daybell-live-{Guid.NewGuid():N}.wav");
        try
        {
            await using (var recorder = new LiveAudioWavRecorder(path))
                recorder.Write([-1f, 0f, 1f]);

            using var reader = new BinaryReader(File.OpenRead(path));
            Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(reader.ReadBytes(4)));
            _ = reader.ReadInt32();
            Assert.Equal("WAVE", System.Text.Encoding.ASCII.GetString(reader.ReadBytes(4)));
            Assert.Equal("fmt ", System.Text.Encoding.ASCII.GetString(reader.ReadBytes(4)));
            _ = reader.ReadInt32();
            _ = reader.ReadInt16();
            Assert.Equal((short)1, reader.ReadInt16());
            Assert.Equal(16000, reader.ReadInt32());
            _ = reader.ReadInt32();
            Assert.Equal((short)2, reader.ReadInt16());
            Assert.Equal((short)16, reader.ReadInt16());
            Assert.Equal("data", System.Text.Encoding.ASCII.GetString(reader.ReadBytes(4)));
            Assert.Equal(6, reader.ReadInt32());
            Assert.Equal(short.MinValue, reader.ReadInt16());
            Assert.Equal((short)0, reader.ReadInt16());
            Assert.Equal(short.MaxValue, reader.ReadInt16());
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}