using System.Collections.Concurrent;
using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DayBell.Windows.Runtime;

/// <summary>
/// Captures the default microphone and/or default render endpoint loopback,
/// converts each source to mono float32/16 kHz, and emits mixed 100 ms frames.
/// </summary>
public sealed class WasapiLiveAudioCapture : IAsyncDisposable
{
    public const int OutputSampleRate = 16000;
    private const int FrameSamples = OutputSampleRate / 10;
    private readonly bool _captureMicrophone;
    private readonly bool _captureSystemAudio;
    private readonly ConcurrentQueue<float[]> _microphoneChunks = new();
    private readonly ConcurrentQueue<float[]> _systemChunks = new();
    private readonly Channel<float[]> _frames = Channel.CreateBounded<float[]>(
        new BoundedChannelOptions(30) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true });
    private readonly List<float> _microphoneBuffer = [];
    private readonly List<float> _systemBuffer = [];
    private MMDeviceEnumerator? _devices;
    private WasapiCapture? _microphone;
    private WasapiLoopbackCapture? _system;
    private CancellationTokenSource? _mixCancellation;
    private Task? _mixTask;
    private bool _started;

    public WasapiLiveAudioCapture(bool captureMicrophone, bool captureSystemAudio)
    {
        if (!captureMicrophone && !captureSystemAudio)
            throw new ArgumentException("Выберите микрофон и/или системный звук.");
        _captureMicrophone = captureMicrophone;
        _captureSystemAudio = captureSystemAudio;
    }

    public ChannelReader<float[]> Frames => _frames.Reader;
    public event Action<Exception>? CaptureError;

    public Task StartAsync()
    {
        if (_started) throw new InvalidOperationException("Захват уже запущен.");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("WASAPI доступен только в Windows.");
        _devices = new MMDeviceEnumerator();
        try
        {
            if (_captureMicrophone)
            {
                var endpoint = _devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                var microphone = new WasapiCapture(endpoint, true, 100);
                microphone.WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(OutputSampleRate, 1);
                _microphone = microphone;
                microphone.DataAvailable += (_, args) => EnqueueConverted(args.Buffer, args.BytesRecorded, microphone.WaveFormat, _microphoneChunks);
                microphone.RecordingStopped += (_, args) => { if (args.Exception is not null) CaptureError?.Invoke(args.Exception); };
                microphone.StartRecording();
            }

            if (_captureSystemAudio)
            {
                var endpoint = _devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                var system = new WasapiLoopbackCapture(endpoint);
                system.WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(OutputSampleRate, 1);
                _system = system;
                system.DataAvailable += (_, args) => EnqueueConverted(args.Buffer, args.BytesRecorded, system.WaveFormat, _systemChunks);
                system.RecordingStopped += (_, args) => { if (args.Exception is not null) CaptureError?.Invoke(args.Exception); };
                system.StartRecording();
            }

            _mixCancellation = new CancellationTokenSource();
            _mixTask = MixLoopAsync(_mixCancellation.Token);
            _started = true;
            return Task.CompletedTask;
        }
        catch
        {
            StopDevices();
            _devices?.Dispose();
            _devices = null;
            throw;
        }
    }

    private static void EnqueueConverted(byte[] bytes, int length, WaveFormat format, ConcurrentQueue<float[]> queue)
    {
        try
        {
            var samples = ConvertToMono16K(bytes, length, format);
            if (samples.Length > 0) queue.Enqueue(samples);
        }
        catch
        {
            // Device callback threads must not be torn down by malformed/unsupported device formats.
        }
    }

    private static float[] ConvertToMono16K(byte[] bytes, int length, WaveFormat format)
    {
        var bytesPerSample = format.BitsPerSample / 8;
        if (bytesPerSample is not (2 or 3 or 4) || format.Channels < 1 || format.SampleRate < 8000)
            throw new NotSupportedException($"Неподдерживаемый WASAPI формат: {format}");
        var frameSize = bytesPerSample * format.Channels;
        var frames = length / frameSize;
        if (frames == 0) return [];
        var mono = new float[frames];
        var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat ||
            (format.Encoding == WaveFormatEncoding.Extensible &&
             format is WaveFormatExtensible extensible &&
             extensible.SubFormat == Guid.Parse("00000003-0000-0010-8000-00aa00389b71"));

        for (var frame = 0; frame < frames; frame++)
        {
            double sum = 0;
            for (var channel = 0; channel < format.Channels; channel++)
            {
                var offset = frame * frameSize + channel * bytesPerSample;
                float value;
                if (isFloat && bytesPerSample == 4)
                    value = BitConverter.ToSingle(bytes, offset);
                else if (bytesPerSample == 2)
                    value = BitConverter.ToInt16(bytes, offset) / 32768f;
                else if (bytesPerSample == 3)
                {
                    var sample = bytes[offset] | (bytes[offset + 1] << 8) | (bytes[offset + 2] << 16);
                    if ((sample & 0x800000) != 0) sample |= unchecked((int)0xff000000);
                    value = sample / 8388608f;
                }
                else
                    value = BitConverter.ToInt32(bytes, offset) / 2147483648f;
                sum += float.IsFinite(value) ? value : 0f;
            }
            mono[frame] = (float)(sum / format.Channels);
        }

        var outputCount = Math.Max(1, (int)Math.Round(frames * (double)OutputSampleRate / format.SampleRate));
        var output = new float[outputCount];
        for (var i = 0; i < outputCount; i++)
        {
            var position = i * (double)format.SampleRate / OutputSampleRate;
            var left = Math.Min((int)position, frames - 1);
            var right = Math.Min(left + 1, frames - 1);
            var fraction = (float)(position - left);
            output[i] = Math.Clamp(mono[left] + (mono[right] - mono[left]) * fraction, -1f, 1f);
        }
        return output;
    }

    private async Task MixLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Drain(_microphoneChunks, _microphoneBuffer);
                Drain(_systemChunks, _systemBuffer);
                var microphoneCount = Math.Min(FrameSamples, _microphoneBuffer.Count);
                var systemCount = Math.Min(FrameSamples, _systemBuffer.Count);
                var frame = new float[FrameSamples];
                for (var i = 0; i < FrameSamples; i++)
                {
                    var micAvailable = i < microphoneCount;
                    var systemAvailable = i < systemCount;
                    var activeSources = (micAvailable ? 1 : 0) + (systemAvailable ? 1 : 0);
                    var sum = (micAvailable ? _microphoneBuffer[i] : 0f) +
                              (systemAvailable ? _systemBuffer[i] : 0f);
                    frame[i] = activeSources == 0 ? 0f : Math.Clamp(sum / activeSources, -1f, 1f);
                }
                if (microphoneCount > 0) _microphoneBuffer.RemoveRange(0, microphoneCount);
                if (systemCount > 0) _systemBuffer.RemoveRange(0, systemCount);
                // Keep feeding silence when loopback has no playback packets so the
                // streaming recognizer can detect utterance endpoints after pauses.
                await _frames.Writer.WriteAsync(frame, cancellationToken);
                await Task.Delay(100, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { CaptureError?.Invoke(exception); }
    }

    private static void Drain(ConcurrentQueue<float[]> queue, List<float> target)
    {
        while (queue.TryDequeue(out var chunk)) target.AddRange(chunk);
        // Bound memory if a device runs faster than the consumer.
        if (target.Count > OutputSampleRate * 3)
            target.RemoveRange(0, target.Count - OutputSampleRate * 2);
    }

    public async Task StopAsync()
    {
        if (!_started) return;
        _mixCancellation?.Cancel();
        StopDevices();
        if (_mixTask is not null)
        {
            try { await _mixTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        _mixCancellation?.Dispose();
        _mixCancellation = null;
        _mixTask = null;
        _devices?.Dispose();
        _devices = null;
        _started = false;
    }

    private void StopDevices()
    {
        try { _microphone?.StopRecording(); } catch { }
        try { _system?.StopRecording(); } catch { }
        _microphone?.Dispose();
        _system?.Dispose();
        _microphone = null;
        _system = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _frames.Writer.TryComplete();
    }
}
