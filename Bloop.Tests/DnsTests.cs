using Bloop.Dns;
using System.Diagnostics;
using Xunit;

namespace Bloop.Tests;

public class DnsTxtRecordLookupTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FindAsync_GivesWhatTheResolverAnswers()
    {
        var lookup = new DnsTxtRecordLookup(
            (name, _) => Task.FromResult<IReadOnlyList<string>>([$"record of {name}"]), TimeSpan.FromSeconds(5));

        Assert.Equal(["record of _proof.example.com"], await lookup.FindAsync("_proof.example.com", Cancellation));
    }

    [Fact]
    public async Task FindAsync_AResolverThatNeverAnswers_GivesUpAtTheDeadline()
    {
        var lookup = new DnsTxtRecordLookup(
            async (_, cancellationToken) =>
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return [];
            },
            TimeSpan.FromMilliseconds(100));
        var started = Stopwatch.GetTimestamp();

        var failure = await Assert.ThrowsAsync<DnsLookupException>(() => lookup.FindAsync("_proof.example.com", Cancellation));

        Assert.Contains("took too long", failure.Message);
        Assert.InRange(Stopwatch.GetElapsedTime(started), TimeSpan.Zero, TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task FindAsync_AResolverThatIgnoresBeingStopped_StillGivesUpAtTheDeadline()
    {
        var never = new TaskCompletionSource<IReadOnlyList<string>>();
        var lookup = new DnsTxtRecordLookup((_, _) => never.Task, TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAsync<DnsLookupException>(() => lookup.FindAsync("_proof.example.com", Cancellation));
    }

    [Fact]
    public async Task FindAsync_StoppedByItsCaller_IsNotReportedAsAFailedLookup()
    {
        using var stopped = new CancellationTokenSource();
        var lookup = new DnsTxtRecordLookup(
            async (_, cancellationToken) =>
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return [];
            },
            TimeSpan.FromSeconds(30));

        var finding = lookup.FindAsync("_proof.example.com", stopped.Token);
        await stopped.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => finding);
    }

    [Fact]
    public void TheLookup_AsksEachResolverBriefly_AndHasADeadlineShortEnoughForARequest()
    {
        Assert.InRange(DnsTxtRecordLookup.QueryTimeout, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3));
        Assert.InRange(DnsTxtRecordLookup.Deadline, DnsTxtRecordLookup.QueryTimeout, TimeSpan.FromSeconds(6));
    }
}
