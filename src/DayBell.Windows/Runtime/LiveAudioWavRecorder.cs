using System.Buffers.Binary;
using System.IO;

namespace DayBell.Windows.Runtime;

/// <summary>
/// Writes a crash-readable stereo 16 kHz PCM16 WAV: left is the raw microphone and right is system loopback.
/// RIFF/data lengths are checkpointed after every capture frame, so abrupt termination preserves flushed audio.
/// </summary>
public sealed class LiveAudioWavRecorder : IAsyncDisposable
{
    private const int HeaderSize = 44;
    private const uint MaxRiffPayload = uint.MaxValue - 36;
    private readonly FileStream _stream;
    private readonly object _gate = new();
    private uint _dataBytes;
    private uint _lastCheckpointBytes;
    private bool _disposed;

    public LiveAudioWavRecorder(string path)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        _stream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.SequentialScan);
        WriteInitialHeader();
        _stream.Flush(flushToDisk: true);
    }

    public long BytesWritten { get { lock (_gate) return _dataBytes; } }
    public double DurationSeconds => BytesWritten / (4d * WasapiLiveAudioCapture.OutputSampleRate);

    public void Write(float[] samples) => WriteFrame(samples, samples);

    public void Write(LiveAudioFrame frame) => WriteFrame(frame.Microphone, frame.SystemAudio);

    private void WriteFrame(float[] microphone, float[] systemAudio)
    {
        var sampleCount = Math.Max(microphone.Length, systemAudio.Length);
        if (sampleCount == 0) return;
        var bytes = new byte[sampleCount * sizeof(short) * 2];
        for (var index = 0; index < sampleCount; index++)
        {
            var microphoneSample = index < microphone.Length && float.IsFinite(microphone[index])
                ? Math.Clamp(microphone[index], -1f, 1f) : 0f;
            var systemSample = index < systemAudio.Length && float.IsFinite(systemAudio[index])
                ? Math.Clamp(systemAudio[index], -1f, 1f) : 0f;
            var microphonePcm = (short)Math.Round(microphoneSample * (microphoneSample < 0 ? 32768d : 32767d));
            var systemPcm = (short)Math.Round(systemSample * (systemSample < 0 ? 32768d : 32767d));
            var offset = index * sizeof(short) * 2;
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(offset, sizeof(short)), microphonePcm);
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(offset + sizeof(short), sizeof(short)), systemPcm);
        }
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if ((ulong)_dataBytes + (uint)bytes.Length > MaxRiffPayload)
                throw new IOException("Live recording exceeded the WAV RIFF size limit.");
            _stream.Position = HeaderSize + _dataBytes;
            _stream.Write(bytes);
            _dataBytes += (uint)bytes.Length;
            // Keep the OS cache flowing per frame, but perform durable disk flushes
            // periodically rather than twice for every 100 ms frame. Recovery uses
            // the actual file length, so uncheckpointed payload remains recoverable.
            _stream.Flush(flushToDisk: false);
            if (_dataBytes - _lastCheckpointBytes >= WasapiLiveAudioCapture.OutputSampleRate * 4)
            {
                WriteLengthFields(_stream, _dataBytes);
                _stream.Flush(flushToDisk: true);
                _lastCheckpointBytes = _dataBytes;
            }
        }
    }

    /// <summary>Repairs a WAV left behind by a crash and returns its usable PCM payload size.</summary>
    public static long RecoverInterruptedRecording(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (stream.Length < HeaderSize) throw new InvalidDataException("Live recording is shorter than a WAV header.");
        Span<byte> header = stackalloc byte[HeaderSize];
        stream.Position = 0;
        stream.ReadExactly(header);
        if (!header[..4].SequenceEqual("RIFF"u8) || !header[8..12].SequenceEqual("WAVE"u8) ||
            !header[12..16].SequenceEqual("fmt "u8) || !header[36..40].SequenceEqual("data"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[16..20]) != 16 ||
            BinaryPrimitives.ReadUInt16LittleEndian(header[20..22]) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(header[22..24]) is not (1 or 2) ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[24..28]) != WasapiLiveAudioCapture.OutputSampleRate ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[28..32]) != WasapiLiveAudioCapture.OutputSampleRate *
                BinaryPrimitives.ReadUInt16LittleEndian(header[22..24]) * 2 ||
            BinaryPrimitives.ReadUInt16LittleEndian(header[32..34]) !=
                BinaryPrimitives.ReadUInt16LittleEndian(header[22..24]) * 2 ||
            BinaryPrimitives.ReadUInt16LittleEndian(header[34..36]) != 16)
            throw new InvalidDataException("Live recording has an unsupported or corrupt WAV header.");

        var blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(header[32..34]);
        var payloadLength = stream.Length - HeaderSize;
        payloadLength -= payloadLength % blockAlign;
        if (stream.Length != HeaderSize + payloadLength)
            stream.SetLength(HeaderSize + payloadLength);
        if (payloadLength <= 0 || payloadLength > MaxRiffPayload)
            throw new InvalidDataException("Live recording contains no recoverable audio or exceeds the WAV size limit.");
        WriteLengthFields(stream, checked((uint)payloadLength));
        stream.Flush(flushToDisk: true);
        return payloadLength;
    }

    private void WriteInitialHeader()
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        "RIFF"u8.CopyTo(header);
        "WAVE"u8.CopyTo(header[8..12]);
        "fmt "u8.CopyTo(header[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..20], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..22], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..24], 2);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..28], WasapiLiveAudioCapture.OutputSampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..32], checked((uint)WasapiLiveAudioCapture.OutputSampleRate * 4u));
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..34], 4);
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..36], 16);
        "data"u8.CopyTo(header[36..40]);
        _stream.Position = 0;
        _stream.Write(header);
        WriteLengthFields(_stream, 0);
    }

    private static void WriteLengthFields(Stream stream, uint dataBytes)
    {
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(size, checked(dataBytes + 36));
        stream.Position = 4;
        stream.Write(size);
        BinaryPrimitives.WriteUInt32LittleEndian(size, dataBytes);
        stream.Position = 40;
        stream.Write(size);
        stream.Position = HeaderSize + dataBytes;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return ValueTask.CompletedTask;
            _disposed = true;
            WriteLengthFields(_stream, _dataBytes);
            _stream.Flush(flushToDisk: true);
            _stream.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}
