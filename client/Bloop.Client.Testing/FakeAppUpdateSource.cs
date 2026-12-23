namespace Bloop.Client.Testing;

// A place an app learns of newer builds, which a test sets and reads.
public sealed class FakeAppUpdateSource(string name = "store", TimeSpan? every = null, TimeSpan? onReturnAfter = null) : IAppUpdateSource
{
    public string Name => name;

    public TimeSpan Every { get; } = every ?? TimeSpan.FromDays(1);

    public TimeSpan OnReturnAfter { get; } = onReturnAfter ?? every ?? TimeSpan.FromDays(1);

    public AppUpdate? Latest { get; set; }

    // It cannot tell, as with no connection.
    public bool Fails { get; set; }

    // The request ran out of time, which HttpClient reports as a cancellation.
    public bool TimesOut { get; set; }

    public int Checks { get; private set; }

    public List<AppUpdate> Applied { get; } = [];

    public Task<AppUpdate?> CheckAsync(CancellationToken cancellationToken = default)
    {
        Checks++;
        if (TimesOut)
            return Task.FromException<AppUpdate?>(new TaskCanceledException("The request timed out"));

        return Fails ? Task.FromException<AppUpdate?>(new HttpRequestException("No connection")) : Task.FromResult(Latest);
    }

    public Task ApplyAsync(AppUpdate update, CancellationToken cancellationToken = default)
    {
        Applied.Add(update);
        return Task.CompletedTask;
    }
}
