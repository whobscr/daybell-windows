namespace DayBell.Windows.Runtime;

/// <summary>Bounded proportional controller that compensates independent WASAPI endpoint clocks.</summary>
public sealed class AudioClockDriftCorrector
{
    public const double MaximumCorrection = 0.005;
    private const double ProportionalGain = 0.01;
    private double _correction;

    public double CurrentCorrection => _correction;

    public int GetInputSampleCount(int outputSamples, int bufferedSamples, int targetBufferedSamples)
    {
        if (outputSamples <= 0) throw new ArgumentOutOfRangeException(nameof(outputSamples));
        if (targetBufferedSamples <= 0) throw new ArgumentOutOfRangeException(nameof(targetBufferedSamples));

        var error = bufferedSamples - targetBufferedSamples;
        var desired = Math.Clamp(error / (double)targetBufferedSamples * ProportionalGain,
            -MaximumCorrection, MaximumCorrection);
        _correction += (desired - _correction) * 0.1;
        return Math.Max(1, (int)Math.Round(outputSamples * (1d + _correction)));
    }
}
