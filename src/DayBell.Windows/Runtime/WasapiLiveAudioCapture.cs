using System.Collections.Concurrent;
using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DayBell.Windows.Runtime;

public sealed record AudioEndpointInfo(string Id, string Name);

/// <summary>Captures selected WASAPI endpoints and corrects independent source clock drift before mixing.</summary>
public sealed class WasapiLiveAudioCapture : IAsyncDisposable
{
    public const int OutputSampleRate = 16000;
    private const int FrameSamples = OutputSampleRate / 10;
    private const int TargetBufferSamples = OutputSampleRate / 5;
    private readonly bool _captureMicrophone;
    private readonly bool _captureSystemAudio;
    private readonly string? _microphoneDeviceId;
    private readonly string? _systemDeviceId;
    private readonly ConcurrentQueue<float[]> _microphoneChunks = new();
    private readonly ConcurrentQueue<float[]> _systemChunks = new();
    private readonly Channel<float[]> _frames = Channel.CreateBounded<float[]>(
        new BoundedChannelOptions(30) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true });
    private readonly List<float> _microphoneBuffer = [];
    private readonly List<float> _systemBuffer = [];
    private readonly AudioClockDriftCorrector _microphoneClock = new();
    private readonly AudioClockDriftCorrector _systemClock = new();
    private MMDeviceEnumerator? _devices;
    private WasapiCapture? _microphone;
    private WasapiLoopbackCapture? _system;
    private CancellationTokenSource? _mixCancellation;
    private Task? _mixTask;
    private bool _started;

    public WasapiLiveAudioCapture(bool captureMicrophone, bool captureSystemAudio,
        string? microphoneDeviceId = null, string? systemDeviceId = null)
    {
        if (!captureMicrophone && !captureSystemAudio) throw new ArgumentException("Выберите микрофон и/или системный звук.");
        _captureMicrophone = captureMicrophone;
        _captureSystemAudio = captureSystemAudio;
        _microphoneDeviceId = microphoneDeviceId;
        _systemDeviceId = systemDeviceId;
    }

    public static string? GetDefaultCaptureDeviceId() => GetDefaultDeviceId(DataFlow.Capture, Role.Communications);
    public static string? GetDefaultRenderDeviceId() => GetDefaultDeviceId(DataFlow.Render, Role.Multimedia);

    private static string? GetDefaultDeviceId(DataFlow flow, Role role)
    {
        using var enumerator = new MMDeviceEnumerator();
        try { return enumerator.GetDefaultAudioEndpoint(flow, role).ID; }
        catch (NAudio.CoreAudioApi.Exceptions.MmException) { return null; }
    }

    public static IReadOnlyList<AudioEndpointInfo> EnumerateCaptureDevices() => Enumerate(DataFlow.Capture);
    public static IReadOnlyList<AudioEndpointInfo> EnumerateRenderDevices() => Enumerate(DataFlow.Render);

    private static IReadOnlyList<AudioEndpointInfo> Enumerate(DataFlow flow)
    {
        using var enumerator = new MMDeviceEnumerator();
        return enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active)
            .Select(device => new AudioEndpointInfo(device.ID, device.FriendlyName))
            .OrderBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public ChannelReader<float[]> Frames => _frames.Reader;
    public event Action<Exception>? CaptureError;

    public async Task StartAsync()
    {
        if (_started) throw new InvalidOperationException("Захват уже запущен.");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("WASAPI доступен только в Windows.");
        _devices = new MMDeviceEnumerator();
        try
        {
            if (_captureMicrophone)
            {
                var endpoint = _microphoneDeviceId is null
                    ? _devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)
                    : _devices.GetDevice(_microphoneDeviceId);
                var microphone = new WasapiCapture(endpoint, true, 100);
                microphone.WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(OutputSampleRate, 1);
                _microphone = microphone;
                microphone.DataAvailable += (_, args) => EnqueueConverted(args.Buffer, args.BytesRecorded, microphone.WaveFormat, _microphoneChunks);
                microphone.RecordingStopped += (_, args) => { if (args.Exception is not null) CaptureError?.Invoke(args.Exception); };
                microphone.StartRecording();
            }
            if (_captureSystemAudio)
            {
                var endpoint = _systemDeviceId is null
                    ? _devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                    : _devices.GetDevice(_systemDeviceId);
                var system = new WasapiLoopbackCapture(endpoint);
                system.WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(OutputSampleRate, 1);
                _system = system;
                system.DataAvailable += (_, args) => EnqueueConverted(args.Buffer, args.BytesRecorded, system.WaveFormat, _systemChunks);
                system.RecordingStopped += (_, args) => { if (args.Exception is not null) CaptureError?.Invoke(args.Exception); };
                system.StartRecording();
            }
            // Let both endpoint callbacks establish their initial queue depth before
            // starting the common output clock. This avoids beginning one stream at
            // an empty-buffer correction extreme while the other is already buffered.
            await Task.Delay(250).ConfigureAwait(false);
            Drain(_microphoneChunks, _microphoneBuffer);
            Drain(_systemChunks, _systemBuffer);
            _mixCancellation = new CancellationTokenSource();
            _mixTask = MixLoopAsync(_mixCancellation.Token);
            _started = true;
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
        catch { /* Do not tear down native WASAPI callback threads for a malformed packet. */ }
    }

    internal static float[] ConvertToMono16K(byte[] bytes, int length, WaveFormat format)
    {
        var bytesPerSample = format.BitsPerSample / 8;
        if (bytesPerSample is not (2 or 3 or 4) || format.Channels < 1 || format.SampleRate < 8000)
            throw new NotSupportedException($"Неподдерживаемый WASAPI формат: {format}");
        var frameSize = bytesPerSample * format.Channels;
        var frames = length / frameSize;
        if (frames == 0) return [];
        var mono = new float[frames];
        var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat ||
            (format.Encoding == WaveFormatEncoding.Extensible && format is WaveFormatExtensible extensible &&
             extensible.SubFormat == Guid.Parse("00000003-0000-0010-8000-00aa00389b71"));
        for (var frame = 0; frame < frames; frame++)
        {
            double sum = 0;
            for (var channel = 0; channel < format.Channels; channel++)
            {
                var offset = frame * frameSize + channel * bytesPerSample;
                float value;
                if (isFloat && bytesPerSample == 4) value = BitConverter.ToSingle(bytes, offset);
                else if (bytesPerSample == 2) value = BitConverter.ToInt16(bytes, offset) / 32768f;
                else if (bytesPerSample == 3)
                {
                    var sample = bytes[offset] | (bytes[offset + 1] << 8) | (bytes[offset + 2] << 16);
                    if ((sample & 0x800000) != 0) sample |= unchecked((int)0xff000000);
                    value = sample / 8388608f;
                }
                else value = BitConverter.ToInt32(bytes, offset) / 2147483648f;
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
            output[i] = Math.Clamp(mono[left] + (mono[right] - mono[left]) * (float)(position - left), -1f, 1f);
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
                var mic = _captureMicrophone ? TakeResampledFrame(_microphoneBuffer, _microphoneClock) : null;
                var system = _captureSystemAudio ? TakeResampledFrame(_systemBuffer, _systemClock) : null;
                var frame = new float[FrameSamples];
                for (var i = 0; i < FrameSamples; i++)
                {
                    var activeSources = (mic is null ? 0 : 1) + (system is null ? 0 : 1);
                    var sum = (mic?[i] ?? 0f) + (system?[i] ?? 0f);
                    frame[i] = activeSources == 0 ? 0f : Math.Clamp(sum / activeSources, -1f, 1f);
                }
                await _frames.Writer.WriteAsync(frame, cancellationToken);
                await Task.Delay(100, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { CaptureError?.Invoke(exception); }
    }

    private static float[]? TakeResampledFrame(List<float> buffer, AudioClockDriftCorrector clock)
    {
        if (buffer.Count == 0) return null;
        var inputCount = clock.GetInputSampleCount(FrameSamples, buffer.Count, TargetBufferSamples);
        var output = new float[FrameSamples];
        var available = Math.Min(inputCount, buffer.Count);
        if (available == 0) return null;
        var step = inputCount / (double)FrameSamples;
        for (var i = 0; i < FrameSamples; i++)
        {
            var position = i * step;
            if (position >= available) break;
            var left = (int)position;
            var right = Math.Min(left + 1, available - 1);
            output[i] = buffer[left] + (buffer[right] - buffer[left]) * (float)(position - left);
        }
        buffer.RemoveRange(0, available);
        return output;
    }

    private static void Drain(ConcurrentQueue<float[]> queue, List<float> target)
    {
        while (queue.TryDequeue(out var chunk)) target.AddRange(chunk);
        if (target.Count > OutputSampleRate * 3) target.RemoveRange(0, target.Count - OutputSampleRate * 2);
    }

    public async Task StopAsync()
    {
        if (!_started) return;
        _mixCancellation?.Cancel();
        StopDevices();
        if (_mixTask is not null) { try { await _mixTask.ConfigureAwait(false); } catch (OperationCanceledException) { } }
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
