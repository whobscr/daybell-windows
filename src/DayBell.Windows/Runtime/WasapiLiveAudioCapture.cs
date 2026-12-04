using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DayBell.Windows.Runtime;

public sealed record AudioEndpointInfo(string Id, string Name);

/// <summary>One synchronized 100 ms slice from the original capture endpoints.</summary>
public sealed record LiveAudioFrame(float[] Microphone, float[] SystemAudio, float[] Mixed,
    bool MicrophoneEnabled = true, bool SystemAudioEnabled = true,
    long DroppedLiveFrames = 0, long CaptureStartSample = 0);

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
    // Live ASR is allowed to drop stale frames when it cannot keep up. Recording is not:
    // it has its own unbounded channel and consumer, independent of the inference queue.
    private readonly Channel<LiveAudioFrame> _frames = Channel.CreateBounded<LiveAudioFrame>(
        new BoundedChannelOptions(30) { FullMode = BoundedChannelFullMode.Wait, SingleReader = false, SingleWriter = true });
    private readonly Channel<LiveAudioFrame> _recordingFrames = Channel.CreateUnbounded<LiveAudioFrame>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly List<float> _microphoneBuffer = [];
    private readonly List<float> _systemBuffer = [];
    private readonly AudioClockDriftCorrector _microphoneClock = new();
    private readonly AudioClockDriftCorrector _systemClock = new();
    private MMDeviceEnumerator? _devices;
    private WasapiCapture? _microphone;
    private WasapiLoopbackCapture? _system;
    private CancellationTokenSource? _mixCancellation;
    private Task? _mixTask;
    private readonly SemaphoreSlim _stopLock = new(1, 1);
    private bool _started;
    private long _lastMicrophoneCallback;
    private long _lastSystemCallback;
    private long _droppedLiveFrames;
    private long _captureSamplePosition;

    public WasapiLiveAudioCapture(bool captureMicrophone, bool captureSystemAudio,
        string? microphoneDeviceId = null, string? systemDeviceId = null,
        long initialSampleOffset = 0)
    {
        if (!captureMicrophone && !captureSystemAudio) throw new ArgumentException("Выберите микрофон и/или системный звук.");
        _captureMicrophone = captureMicrophone;
        _captureSystemAudio = captureSystemAudio;
        _microphoneDeviceId = microphoneDeviceId;
        _systemDeviceId = systemDeviceId;
        _captureSamplePosition = Math.Max(0, initialSampleOffset);
    }

    public static string? GetDefaultCaptureDeviceId() => GetDefaultDeviceId(DataFlow.Capture, Role.Communications);
    public static string? GetDefaultRenderDeviceId() => GetDefaultDeviceId(DataFlow.Render, Role.Multimedia);

    private static string? GetDefaultDeviceId(DataFlow flow, Role role)
    {
        using var enumerator = new MMDeviceEnumerator();
        try { return enumerator.GetDefaultAudioEndpoint(flow, role).ID; }
        catch (Exception) { return null; }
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

    public ChannelReader<LiveAudioFrame> Frames => _frames.Reader;
    public ChannelReader<LiveAudioFrame> RecordingFrames => _recordingFrames.Reader;
    public long DroppedLiveFrames => Interlocked.Read(ref _droppedLiveFrames);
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
                microphone.DataAvailable += (_, args) =>
                {
                    EnqueueConverted(args.Buffer, args.BytesRecorded, microphone.WaveFormat, _microphoneChunks);
                    if (args.BytesRecorded > 0)
                        Interlocked.Exchange(ref _lastMicrophoneCallback, Stopwatch.GetTimestamp());
                };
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
                system.DataAvailable += (_, args) =>
                {
                    EnqueueConverted(args.Buffer, args.BytesRecorded, system.WaveFormat, _systemChunks);
                    if (args.BytesRecorded > 0)
                        Interlocked.Exchange(ref _lastSystemCallback, Stopwatch.GetTimestamp());
                };
                system.RecordingStopped += (_, args) => { if (args.Exception is not null) CaptureError?.Invoke(args.Exception); };
                system.StartRecording();
            }
            // A selected endpoint may not issue callbacks while it is silent (notably
            // WASAPI loopback). Start both starvation clocks now; one quiet endpoint
            // must never prevent the other endpoint from reaching the ASR/recorder.
            var startedAt = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref _lastMicrophoneCallback, startedAt);
            Interlocked.Exchange(ref _lastSystemCallback, startedAt);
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

                // WASAPI loopback can stop issuing callbacks when the output device is
                // silent. After a short grace period, treat that source as silence and
                // keep advancing the shared timeline using the source that is alive.
                // If a starved source has a short tail buffered, preserve that tail and
                // zero-pad the remainder of this frame instead of blocking the mixer.
                const double starvationGraceSeconds = 0.25;
                var now = Stopwatch.GetTimestamp();
                var microphoneStarved = !_captureMicrophone ||
                    (now - Interlocked.Read(ref _lastMicrophoneCallback)) / (double)Stopwatch.Frequency >= starvationGraceSeconds;
                var systemStarved = !_captureSystemAudio ||
                    (now - Interlocked.Read(ref _lastSystemCallback)) / (double)Stopwatch.Frequency >= starvationGraceSeconds;
                var enoughMicrophone = !_captureMicrophone || _microphoneBuffer.Count >= FrameSamples + 16 || microphoneStarved;
                var enoughSystem = !_captureSystemAudio || _systemBuffer.Count >= FrameSamples + 16 || systemStarved;
                // If every selected endpoint is starved and there is no buffered tail,
                // wait for real input instead of manufacturing an unlimited stream of
                // silent frames (which would inflate the WAV and spin the mixer).
                if (microphoneStarved && systemStarved &&
                    _microphoneBuffer.Count == 0 && _systemBuffer.Count == 0)
                {
                    await Task.Delay(5, cancellationToken);
                    continue;
                }
                if (!enoughMicrophone || !enoughSystem)
                {
                    await Task.Delay(5, cancellationToken);
                    continue;
                }

                var mic = !_captureMicrophone ? null : microphoneStarved && _microphoneBuffer.Count < FrameSamples + 16
                    ? TakePaddedFrame(_microphoneBuffer)
                    : TakeResampledFrame(_microphoneBuffer, _microphoneClock);
                var system = !_captureSystemAudio ? null : systemStarved && _systemBuffer.Count < FrameSamples + 16
                    ? TakePaddedFrame(_systemBuffer)
                    : TakeResampledFrame(_systemBuffer, _systemClock);
                var microphoneFrame = mic ?? new float[FrameSamples];
                var systemFrame = system ?? new float[FrameSamples];
                var activeSources = (mic is not null && mic.Any(sample => sample != 0f) ? 1 : 0) +
                    (system is not null && system.Any(sample => sample != 0f) ? 1 : 0);
                var mixed = new float[FrameSamples];
                for (var i = 0; i < FrameSamples; i++)
                {
                    var sum = microphoneFrame[i] + systemFrame[i];
                    mixed[i] = Math.Clamp(activeSources > 1 ? sum / activeSources : sum, -1f, 1f);
                }

                // Source samples share the mixer's corrected 16 kHz timeline. The
                // experimental path preserves them separately; default mode still
                // records and recognizes the legacy mono mix.
                var captureStartSample = Interlocked.Add(ref _captureSamplePosition, FrameSamples) - FrameSamples;
                var frame = new LiveAudioFrame(
                    microphoneFrame, systemFrame, mixed, _captureMicrophone, _captureSystemAudio,
                    Interlocked.Read(ref _droppedLiveFrames), captureStartSample);
                _recordingFrames.Writer.TryWrite(frame);
                if (!_frames.Writer.TryWrite(frame))
                {
                    // The live consumer is best-effort; discard the oldest queued
                    // preview frame so latency stays bounded. WAV recording has its
                    // own lossless queue and is never affected by this path.
                    if (_frames.Reader.TryRead(out _))
                        Interlocked.Increment(ref _droppedLiveFrames);
                    if (!_frames.Writer.TryWrite(frame))
                        Interlocked.Increment(ref _droppedLiveFrames);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { CaptureError?.Invoke(exception); }
    }

    private static float[] TakePaddedFrame(List<float> buffer)
    {
        var output = new float[FrameSamples];
        var count = Math.Min(FrameSamples, buffer.Count);
        if (count > 0) buffer.CopyTo(0, output, 0, count);
        // Discard the remainder of a stale partial buffer. Replaying it after a long
        // silence would shift the source out of alignment with the active endpoint.
        buffer.Clear();
        return output;
    }

    private static float[] TakeResampledFrame(List<float> buffer, AudioClockDriftCorrector clock)
    {
        var inputCount = clock.GetInputSampleCount(FrameSamples, buffer.Count, TargetBufferSamples);
        if (buffer.Count < inputCount)
            throw new InvalidOperationException("Audio source buffer became shorter than the requested synchronized frame.");
        var output = new float[FrameSamples];
        var step = inputCount / (double)FrameSamples;
        for (var i = 0; i < FrameSamples; i++)
        {
            var position = i * step;
            var left = (int)position;
            var right = Math.Min(left + 1, inputCount - 1);
            output[i] = buffer[left] + (buffer[right] - buffer[left]) * (float)(position - left);
        }
        buffer.RemoveRange(0, inputCount);
        return output;
    }

    private static void Drain(ConcurrentQueue<float[]> queue, List<float> target)
    {
        while (queue.TryDequeue(out var chunk)) target.AddRange(chunk);
        // Never silently trim captured samples. The common mixer waits for every
        // selected source and consumes buffers only when a complete frame is ready.
    }

    public async Task StopAsync()
    {
        await _stopLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_started)
            {
                _frames.Writer.TryComplete();
                _recordingFrames.Writer.TryComplete();
                return;
            }
            _mixCancellation?.Cancel();
            StopDevices();
            if (_mixTask is not null)
            {
                try { await _mixTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            _frames.Writer.TryComplete();
            _recordingFrames.Writer.TryComplete();
            _mixCancellation?.Dispose();
            _mixCancellation = null;
            _mixTask = null;
            _devices?.Dispose();
            _devices = null;
            _started = false;
        }
        finally { _stopLock.Release(); }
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
    }
}
