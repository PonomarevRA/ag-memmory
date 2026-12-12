using AgMemory.Contracts;

namespace AgMemory.McpServer;

/// <summary>Shares overlapping read-only candidate queries before LanceDB serializes them. One owner per MCP runtime.</summary>
internal sealed class CompactRecallFlights
{
    // While queued, callers wait for the same future snapshot. Once acquired, the primary lease
    // excludes writers. Its sequence advances before unlock, even when the index falls back to a scan.
    internal readonly record struct Key(string Query, int Limit, long LeaseSequence);

    private sealed class Flight
    {
        internal readonly CancellationTokenSource Stop = new();
        internal readonly TaskCompletionSource<MemoryLexicalRecallPage> Result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Waiters;
        internal Task? Cancellation;
    }

    private readonly Dictionary<Key, Flight> _pending = [];
    private long _started;
    private long _joined;

    /// <summary>Counts reads and joins without retaining query text or exposing profile details.</summary>
    internal (long Started, long Joined, int Pending) Statistics
    {
        get { lock (_pending) return (_started, _joined, _pending.Count); }
    }

    /// <summary>Start outside the lock. Each caller may cancel its own wait, including the first caller.</summary>
    internal Task<MemoryLexicalRecallPage> ReadAsync(Key key, MemorySearchEligibility eligibility,
        Func<MemorySearchEligibility, string, int, CancellationToken, Task<MemoryLexicalRecallPage>> read,
        CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.FromCanceled<MemoryLexicalRecallPage>(token);
        Flight flight;
        bool start;
        lock (_pending)
        {
            if (_pending.TryGetValue(key, out var existing))
            {
                flight = existing;
                _joined++;
            }
            else
            {
                flight = new();
                _pending.Add(key, flight);
                _started++;
            }
            start = flight.Waiters++ == 0;
        }
        // The provider can run synchronously. Register cancellation before it can complete.
        var waiter = WaitForResultAsync(key, flight, token);
        if (start) _ = ProduceAsync(key, eligibility, read, flight);
        return waiter;
    }

    /// <summary>Cancel the shared provider only when its last observer has left.</summary>
    private async Task<MemoryLexicalRecallPage> WaitForResultAsync(Key key, Flight flight, CancellationToken token)
    {
        try { return await flight.Result.Task.WaitAsync(token).ConfigureAwait(false); }
        finally
        {
            lock (_pending)
            {
                if (--flight.Waiters == 0 && !flight.Result.Task.IsCompleted)
                {
                    // A retry can start immediately. Never invoke provider callbacks under the lock.
                    _pending.Remove(key);
                    flight.Cancellation = flight.Stop.CancelAsync();
                }
            }
        }
    }

    /// <summary>Remove before publishing success or failure. An abandoned read must not evict its replacement.</summary>
    private async Task ProduceAsync(Key key, MemorySearchEligibility eligibility,
        Func<MemorySearchEligibility, string, int, CancellationToken, Task<MemoryLexicalRecallPage>> read, Flight flight)
    {
        using var stop = flight.Stop;
        MemoryLexicalRecallPage? page = null;
        Exception? failure = null;
        try { page = await read(eligibility, key.Query, key.Limit, stop.Token).ConfigureAwait(false); }
        catch (Exception error) { failure = error; }

        lock (_pending)
        {
            if (flight.Cancellation is null)
            {
                _pending.Remove(key);
                if (failure is OperationCanceledException cancelled) flight.Result.SetCanceled(cancelled.CancellationToken);
                else if (failure is not null)
                {
                    flight.Result.SetException(failure);
                    // Every caller's WaitAsync can lose the race to cancellation before its finally runs.
                    _ = flight.Result.Task.Exception;
                }
                else flight.Result.SetResult(page!);
                return;
            }
        }

        // Every waiter has already cancelled. Observe callback faults before disposing the source
        // without leaving a fault on this detached producer task.
        await flight.Cancellation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
