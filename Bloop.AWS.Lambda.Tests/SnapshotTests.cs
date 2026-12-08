using Amazon.Lambda.CloudWatchEvents.ScheduledEvents;
using Bloop.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Bloop.AWS.Lambda.Tests;

public class SnapshotTests
{
    private sealed class Probe
    {
        public int ContainersBuilt;
        public int WarmUps;
        public int Runs;
    }

    private sealed class WarmUp(Probe probe) : ISnapshotWarmUp
    {
        public ValueTask WarmUpAsync(CancellationToken cancellationToken)
        {
            probe.WarmUps++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class WarmedHandler : ScheduledHandler
    {
        public static readonly Probe Probe = new();

        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration)
        {
            Probe.ContainersBuilt++;
            services.AddSingleton(Probe);
            services.AddScoped<ISnapshotWarmUp, WarmUp>();
        }

        protected override Task RunAsync(IServiceProvider services, CancellationToken cancellationToken)
        {
            services.GetRequiredService<Probe>().Runs++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Snapshot_WarmsUpOnce_AndARestoredProcessBuildsItsServicesAgain()
    {
        var handler = new WarmedHandler();

        await handler.WarmUpForSnapshotAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, WarmedHandler.Probe.WarmUps);
        Assert.Equal(1, WarmedHandler.Probe.ContainersBuilt);

        await handler.Handle(new ScheduledEvent(), new TestLambdaContext());

        Assert.Equal(1, WarmedHandler.Probe.ContainersBuilt);

        await handler.DiscardOwnedServicesAsync();
        await handler.Handle(new ScheduledEvent(), new TestLambdaContext());

        Assert.Equal(2, WarmedHandler.Probe.ContainersBuilt);
        Assert.Equal(2, WarmedHandler.Probe.Runs);
        Assert.Equal(1, WarmedHandler.Probe.WarmUps);
    }

    [Fact]
    public async Task Discard_BeforeAnythingWasBuilt_DoesNothing()
    {
        await new UnusedHandler().DiscardOwnedServicesAsync();
    }

    private sealed class UnusedHandler : ScheduledHandler
    {
        protected override Task RunAsync(IServiceProvider services, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
