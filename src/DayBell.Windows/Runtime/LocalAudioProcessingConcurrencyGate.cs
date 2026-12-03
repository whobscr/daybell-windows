namespace DayBell.Windows.Runtime;

/// <summary>
/// Coordinates local transcription jobs using the user-configured concurrency limit.
/// Zero means unlimited. There is deliberately no application-defined upper ceiling.
/// </summary>
internal static class LocalAudioProcessingConcurrencyGate
{
    private static readonly object Sync = new();
    private static int _activeJobs;
    private static TaskCompletionSource _capacityChanged = CreateSignal();

    public static async Task<IDisposable> AcquireAsync(
        int maxConcurrentJobs,
        CancellationToken cancellationToken = default)
    {
        if (maxConcurrentJobs < 0)
            throw new ArgumentOutOfRangeException(nameof(maxConcurrentJobs));

        while (true)
        {
            Task waitTask;
            lock (Sync)
            {
                if (maxConcurrentJobs == 0 || _activeJobs < maxConcurrentJobs)
                {
                    checked { _activeJobs++; }
                    return new CapacityLease();
                }

                waitTask = _capacityChanged.Task;
            }

            await waitTask.WaitAsync(cancellationToken);
        }
    }

    private static TaskCompletionSource CreateSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class CapacityLease : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;

            TaskCompletionSource changed;
            lock (Sync)
            {
                if (_activeJobs <= 0)
                    throw new InvalidOperationException("Local processing concurrency counter is unbalanced.");

                _activeJobs--;
                changed = _capacityChanged;
                _capacityChanged = CreateSignal();
            }

            changed.TrySetResult();
        }
    }
}
