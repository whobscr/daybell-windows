using System.IO;
using System.Text;
using DayBell.Windows.Runtime;
using Xunit;

namespace DayBell.Core.Tests;

public sealed class LiveAudioWavRecorderTests
{
    [Fact]
    public async Task WritesCrashReadableMono16KhzPcm16Waveform()
    {
        var path = Path.Combine(Path.GetTempPath(), $"daybell-live-{Guid.NewGuid():N}.wav");
        try
        {
            await using (var recorder = new LiveAudioWavRecorder(path))
            {
                recorder.Write([-1f, 0f, 1f]);
                Assert.Equal(6, recorder.BytesWritten);
                using var reader = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                Assert.Equal("RIFF", Encoding.ASCII.GetString(reader.ReadBytes(4)));
                Assert.Equal(42, reader.ReadInt32());
                Assert.Equal("WAVE", Encoding.ASCII.GetString(reader.ReadBytes(4)));
                Assert.Equal("fmt ", Encoding.ASCII.GetString(reader.ReadBytes(4)));
                _ = reader.ReadInt32();
                _ = reader.ReadInt16();
                Assert.Equal((short)1, reader.ReadInt16());
                Assert.Equal(16000, reader.ReadInt32());
                _ = reader.ReadInt32();
                Assert.Equal((short)2, reader.ReadInt16());
                Assert.Equal((short)16, reader.ReadInt16());
                Assert.Equal("data", Encoding.ASCII.GetString(reader.ReadBytes(4)));
                Assert.Equal(6, reader.ReadInt32());
                Assert.Equal(short.MinValue, reader.ReadInt16());
                Assert.Equal((short)0, reader.ReadInt16());
                Assert.Equal(short.MaxValue, reader.ReadInt16());
            }
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async Task RepairsStaleHeaderAndDropsOnlyIncompleteTrailingSample()
    {
        var path = Path.Combine(Path.GetTempPath(), $"daybell-live-recovery-{Guid.NewGuid():N}.wav");
        try
        {
            await using (var recorder = new LiveAudioWavRecorder(path)) recorder.Write([0.25f, -0.25f]);
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                stream.SetLength(stream.Length + 1);
                stream.Position = 4;
                Span<byte> zero = stackalloc byte[4];
                stream.Write(zero);
                stream.Position = 40;
                stream.Write(zero);
            }
            Assert.Equal(4, LiveAudioWavRecorder.RecoverInterruptedRecording(path));
            using var reader = new BinaryReader(File.OpenRead(path));
            reader.BaseStream.Position = 4;
            Assert.Equal(40u, reader.ReadUInt32());
            reader.BaseStream.Position = 40;
            Assert.Equal(4u, reader.ReadUInt32());
            Assert.Equal(48, reader.BaseStream.Length);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
}
