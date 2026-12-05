namespace Bloop.Hosting;

// Work worth doing once before a host snapshots its process, as AWS Lambda SnapStart
// does, so that every process resumed from the snapshot starts with it already done.
// It runs before any request and must not open connections or read anything that can
// go stale, because the snapshot outlives both.
public interface ISnapshotWarmUp
{
    ValueTask WarmUpAsync(CancellationToken cancellationToken);
}
