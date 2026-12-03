namespace DayBell.Windows.Runtime;

/// <summary>
/// Limits simultaneous local transcription jobs across all processor instances.
/// A limit of one reserves both slots; a limit of two reserves one slot per job.
/// The short reservation lock makes each reservation atomic and prevents mixed
/// settings from allowing a second job into an exclusive (limit-one) run.
/// </summary>
internal static class LocalAudioProcessingConcurrencyGate
{
    private static readonly SemaphoreSlim ReservationLock = new(1, 1);
    private static readonly SemaphoreSlim Capacity = new(2, 2);

    public static async Task<IDisposable> AcquireAsync(
        int maxConcurrentModels,
        CancellationToken cancellationToken = default)
    {
        var limit = Math.Clamp(maxConcurrentModels, 1, 2);
        await ReservationLock.WaitAsync(cancellationToken);
        var reservedSlots = 0;
        try
        {
            await Capacity.WaitAsync(cancellationToken);
            reservedSlots++;
            if (limit == 1)
            {
                await Capacity.WaitAsync(cancellationToken);
                reservedSlots++;
            }

            return new CapacityLease(reservedSlots);
        }
        catch
        {
            if (reservedSlots > 0)
                Capacity.Release(reservedSlots);
            throw;
        }
        finally
        {
            ReservationLock.Release();
        }
    }

    private sealed class CapacityLease(int reservedSlots) : IDisposable
    {
        private int _reservedSlots = reservedSlots;

        public void Dispose()
        {
            var slots = Interlocked.Exchange(ref _reservedSlots, 0);
            if (slots > 0)
                Capacity.Release(slots);
        }
    }
}
