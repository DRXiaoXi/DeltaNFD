namespace DeltaNFD.Services;

/// <summary>Serialize the check + change of the same physical output (mode switches may reset its gamma table).</summary>
internal static class DisplayOutputGate
{
    private static readonly SemaphoreSlim One = new(1, 1);
    internal static IDisposable? TryEnter() => One.Wait(0) ? new Ticket() : null;
    internal static async Task<IDisposable> EnterAsync()
    {
        await One.WaitAsync().ConfigureAwait(false); return new Ticket();
    }
    private sealed class Ticket : IDisposable
    {
        private int _closed;
        public void Dispose() { if (Interlocked.Exchange(ref _closed, 1) == 0) One.Release(); }
    }
}
