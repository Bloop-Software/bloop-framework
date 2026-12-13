namespace Bloop.WebApi;

// What business logic may know about the caller of the current operation, whatever the
// transport. Both values are absent for work that no request started, such as a
// scheduled job.
public interface IRequestContext
{
    string? IpAddress { get; }

    string? UserAgent { get; }

    // True for a request that only reads and did not ask for the latest data, so it may be
    // answered from a copy of the data that is a moment behind. False for everything else,
    // work that no request started included.
    bool AcceptsStaleReads { get; }
}

// Scoped per operation and filled in by the host before the operation runs.
public sealed class RequestContext : IRequestContext
{
    public string? IpAddress { get; set; }

    public string? UserAgent { get; set; }

    public bool AcceptsStaleReads { get; set; }
}
