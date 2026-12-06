using Amazon.Lambda.CloudWatchEvents.ScheduledEvents;
using Amazon.Lambda.SQSEvents;
using Bloop.WebApi;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Xunit;

namespace Bloop.AWS.Lambda.Tests;

public class BackgroundHandlerTests
{
    private sealed class Counter
    {
        public int Runs;
        public List<string> Handled { get; } = [];
        public List<string?> CallerAddresses { get; } = [];
    }

    private sealed class NightlyHandler : ScheduledHandler
    {
        public static readonly Counter Counter = new();

        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration) =>
            services.AddSingleton(Counter);

        protected override Task RunAsync(IServiceProvider services, CancellationToken cancellationToken)
        {
            var counter = services.GetRequiredService<Counter>();
            counter.Runs++;
            counter.CallerAddresses.Add(services.GetRequiredService<IRequestContext>().IpAddress);
            return Task.CompletedTask;
        }
    }

    private sealed class FailingHandler : ScheduledHandler
    {
        protected override Task RunAsync(IServiceProvider services, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("job failed");
    }

    private sealed record Job(string Name);

    private sealed class JobHandler : QueueHandler<Job>
    {
        public static readonly Counter Counter = new();

        protected override Task HandleMessageAsync(IServiceProvider services, Job message, CancellationToken cancellationToken)
        {
            if (message.Name == "bad")
                throw new InvalidOperationException("cannot process");

            Counter.Handled.Add(message.Name);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ScheduledHandler_RunsInAScopeWithNoCaller()
    {
        await new NightlyHandler().Handle(new ScheduledEvent(), new TestLambdaContext());

        Assert.Equal(1, NightlyHandler.Counter.Runs);
        Assert.Null(NightlyHandler.Counter.CallerAddresses.Single());
    }

    [Fact]
    public async Task ScheduledHandler_Failure_IsRethrownSoTheInvocationIsMarkedFailed()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new FailingHandler().Handle(new ScheduledEvent(), new TestLambdaContext()));
    }

    [Fact]
    public async Task QueueHandler_ReportsOnlyTheMessagesThatFailed()
    {
        var batch = new SQSEvent
        {
            Records =
            [
                new SQSEvent.SQSMessage { MessageId = "1", Body = """{"name":"first"}""" },
                new SQSEvent.SQSMessage { MessageId = "2", Body = """{"name":"bad"}""" },
                new SQSEvent.SQSMessage { MessageId = "3", Body = "not json" },
                new SQSEvent.SQSMessage { MessageId = "4", Body = """{"name":"last"}""" },
            ],
        };

        var response = await new JobHandler().Handle(batch, new TestLambdaContext());

        Assert.Equal(["first", "last"], JobHandler.Counter.Handled);
        Assert.Equal(["2", "3"], response.BatchItemFailures.Select(f => f.ItemIdentifier));
    }
}

public class SensitiveDestructuringPolicyTests
{
    private sealed record Login(string Email, [property: Sensitive] string Password);

    private sealed record Plain(string Name);

    private sealed record ParameterMarked(string Name, [Sensitive] string Token);

    private static string Render(object value)
    {
        var output = new StringWriter();
        using (var logger = new LoggerConfiguration()
                   .Destructure.With<SensitiveDestructuringPolicy>()
                   .WriteTo.TextWriter(output, outputTemplate: "{Message:lj}")
                   .CreateLogger())
        {
            logger.Information("{@Value}", value);
        }

        return output.ToString();
    }

    [Fact]
    public void MarkedMembers_AreMasked()
    {
        var text = Render(new Login("dhiren@example.com", "hunter2"));

        Assert.Contains("dhiren@example.com", text);
        Assert.DoesNotContain("hunter2", text);
        Assert.Contains("***", text);
    }

    [Fact]
    public void ParametersMarkedWithoutAPropertyTarget_AreMaskedToo()
    {
        Assert.DoesNotContain("token-value", Render(new ParameterMarked("widget", "token-value")));
    }

    [Fact]
    public void TypesWithoutMarkedMembers_AreLeftToTheDefaultPolicy()
    {
        Assert.Contains("Widget", Render(new Plain("Widget")));
    }
}
