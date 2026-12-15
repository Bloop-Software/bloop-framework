namespace Bloop.Client;

// Collects garbage when an app that has been busy goes quiet. In a browser the runtime sees
// only the managed side of what was drawn and let go, a small part of it, and collects too
// seldom to keep the rest from filling the page's memory, which does not come back.
public sealed class QuietTimeCollector(TimeProvider timeProvider, Func<int> youngCollections, Action collect)
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    // What was drawn is let go in layers: finalizing one is what frees the next.
    public const int Passes = 4;

    // An app that never goes quiet is collected after this many of the runtime's own
    // collections of young objects.
    public const int BusyLimit = 60;

    private int _seen = youngCollections();
    private int _collectedAt = youngCollections();
    private int _passesLeft;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(Interval, timeProvider);
        while (await timer.WaitForNextTickAsync(cancellationToken))
            Tick();
    }

    public void Tick()
    {
        var count = youngCollections();
        var busy = count != _seen;
        _seen = count;
        if (busy)
            _passesLeft = Passes;

        if (_passesLeft == 0 || (busy && count - _collectedAt < BusyLimit))
            return;

        collect();
        _passesLeft--;

        // A forced collection may count as one of its own.
        _seen = _collectedAt = youngCollections();
    }
}
