namespace TheWanderLustWebAPI.Services
{
    /// <summary>
    /// Wakes ChecklistReminderWorker when a reminder is set or moved, so it
    /// can sleep until the next one is due instead of polling the database.
    /// </summary>
    public class ChecklistReminderSignal
    {
        private readonly SemaphoreSlim _signal = new(0, 1);

        public void Wake()
        {
            try { _signal.Release(); }
            catch (SemaphoreFullException) { /* already awake */ }
        }

        public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
    }
}
