using System.IO;
using NAudio.Wave;

namespace DayBell.Windows.Runtime;

/// <summary>Persists the exact mono 16 kHz stream used by live ASR as a local PCM16 WAV.</summary>
public sealed class LiveAudioWavRecorder : IAsyncDisposable
{
    private readonly WaveFileWriter _writer;
    private readonly object _gate = new();
    private bool _disposed;

    public LiveAudioWavRecorder(string path)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        _writer = new WaveFileWriter(fullPath, new WaveFormat(WasapiLiveAudioCapture.OutputSampleRate, 16, 1));
    }

    public void Write(float[] samples)
    {
        if (samples.Length == 0) return;
        var bytes = new byte[samples.Length * sizeof(short)];
        for (var index = 0; index < samples.Length; index++)
        {
            var sample = float.IsFinite(samples[index]) ? Math.Clamp(samples[index], -1f, 1f) : 0f;
            var pcm = (short)Math.Round(sample * (sample < 0 ? 32768d : 32767d));
            BitConverter.TryWriteBytes(bytes.AsSpan(index * sizeof(short), sizeof(short)), pcm);
        }
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _writer.Write(bytes, 0, bytes.Length);
            _writer.Flush();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return ValueTask.CompletedTask;
            _disposed = true;
            _writer.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}