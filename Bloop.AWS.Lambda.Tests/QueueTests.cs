using Amazon.Lambda.SQSEvents;
using Amazon.SQS;
using Amazon.SQS.Model;
using Bloop.AWS.Sqs;
using Bloop.Queues;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Xunit;

namespace Bloop.AWS.Lambda.Tests;

public class QueueTests
{
    public sealed record Job(string Name);

    private sealed class Processed
    {
        public List<(string Name, int Scope)> Jobs { get; } = [];

        public Dictionary<string, int> Attempts { get; } = [];
    }

    private sealed class ScopeMarker
    {
        private static int _next;

        public int Id { get; } = Interlocked.Increment(ref _next);
    }

    private sealed class JobHandler(Processed processed) : QueueHandler<Job>
    {
        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration)
        {
            services.AddSingleton(processed);
            services.AddScoped<ScopeMarker>();
        }

        protected override Task ProcessAsync(IServiceProvider services, Job message, CancellationToken cancellationToken)
        {
            lock (processed)
            {
                processed.Attempts[message.Name] = processed.Attempts.GetValueOrDefault(message.Name) + 1;
                if (message.Name.StartsWith("fail", StringComparison.Ordinal))
                    throw new InvalidOperationException($"{message.Name} failed");

                processed.Jobs.Add((message.Name, services.GetRequiredService<ScopeMarker>().Id));
            }

            return Task.CompletedTask;
        }
    }

    private sealed class FlushCountingHandler : QueueHandler<Job>
    {
        private int _flushes;

        public FlushCountingHandler() =>
            RootServices.GetRequiredService<LambdaTelemetry>().Start(_ =>
            {
                Interlocked.Increment(ref _flushes);
                return true;
            });

        public int Flushes => _flushes;

        protected override Task ProcessAsync(IServiceProvider services, Job message, CancellationToken cancellationToken) =>
            message.Name.StartsWith("fail", StringComparison.Ordinal)
                ? throw new InvalidOperationException($"{message.Name} failed")
                : Task.CompletedTask;
    }

    private static SQSEvent.SQSMessage Record(string id, string body) => new() { MessageId = id, Body = body };

    [Fact]
    public async Task ABatch_FlushesItsTelemetryOnce_HoweverManyMessagesItHolds()
    {
        var handler = new FlushCountingHandler();

        await handler.Handle(new SQSEvent
        {
            Records =
            [
                Record("1", QueueMessages.Write(new Job("first"))),
                Record("2", QueueMessages.Write(new Job("fail-second"))),
                Record("3", QueueMessages.Write(new Job("third"))),
            ],
        }, new TestLambdaContext());

        Assert.Equal(1, handler.Flushes);

        await handler.ProcessAsync(new Job("alone"), new TestLambdaContext(), CancellationToken.None);

        Assert.Equal(2, handler.Flushes);
    }

    [Fact]
    public async Task ABatch_IsProcessedMessageByMessage_AndOnlyTheFailuresGoBack()
    {
        var processed = new Processed();

        var response = await new JobHandler(processed).Handle(new SQSEvent
        {
            Records =
            [
                Record("1", QueueMessages.Write(new Job("first"))),
                Record("2", QueueMessages.Write(new Job("fail-second"))),
                Record("3", "not json"),
                Record("4", QueueMessages.Write(new Job("fourth"))),
            ],
        }, new TestLambdaContext());

        Assert.Equal(["2", "3"], response.BatchItemFailures.Select(f => f.ItemIdentifier));
        Assert.Equal(["first", "fourth"], processed.Jobs.Select(j => j.Name));
        Assert.NotEqual(processed.Jobs[0].Scope, processed.Jobs[1].Scope);
    }

    [Fact]
    public async Task MessagesLeftWhenTimeIsShort_AreHandedBackUnstarted()
    {
        var processed = new Processed();

        var response = await new JobHandler(processed).Handle(new SQSEvent
        {
            Records = [Record("1", QueueMessages.Write(new Job("first"))), Record("2", QueueMessages.Write(new Job("second")))],
        }, new TestLambdaContext { RemainingTime = TimeSpan.FromSeconds(3) });

        Assert.Equal(["1", "2"], response.BatchItemFailures.Select(f => f.ItemIdentifier));
        Assert.Empty(processed.Attempts);
    }

    [Fact]
    public async Task AnEmptyEvent_HasNothingToHandBack()
    {
        var response = await new JobHandler(new Processed()).Handle(new SQSEvent(), new TestLambdaContext());

        Assert.Empty(response.BatchItemFailures);
    }

    [Fact]
    public void Messages_AreWrittenAsWebJson() =>
        Assert.Equal("""{"name":"a"}""", QueueMessages.Write(new Job("a")));

    [Fact]
    public async Task Sqs_SendsInBatchesOfTen_EachMessageAsJson()
    {
        var sqs = Substitute.For<IAmazonSQS>();
        var requests = new List<SendMessageBatchRequest>();
        sqs.SendMessageBatchAsync(Arg.Do<SendMessageBatchRequest>(requests.Add), Arg.Any<CancellationToken>())
            .Returns(new SendMessageBatchResponse());

        await new SqsMessageQueue<Job>(sqs, "https://sqs.eu-west-1.amazonaws.com/1/jobs").SendAsync(
            Enumerable.Range(0, 21).Select(i => new Job($"job-{i}")).ToList(), TestContext.Current.CancellationToken);

        Assert.Equal([10, 10, 1], requests.Select(r => r.Entries.Count));
        Assert.All(requests, r => Assert.Equal("https://sqs.eu-west-1.amazonaws.com/1/jobs", r.QueueUrl));
        Assert.Equal("""{"name":"job-20"}""", requests[2].Entries[0].MessageBody);
        Assert.Equal(10, requests[0].Entries.Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public async Task Sqs_AMessageTheQueueDidNotTake_IsAFailure()
    {
        var sqs = Substitute.For<IAmazonSQS>();
        sqs.SendMessageBatchAsync(Arg.Any<SendMessageBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(new SendMessageBatchResponse
            {
                Failed = [new BatchResultErrorEntry { Id = "0", Code = "InternalError", Message = "try later" }],
            });

        var failure = await Assert.ThrowsAsync<MessageQueueException>(() =>
            new SqsMessageQueue<Job>(sqs, "https://sqs.test/jobs").SendAsync([new Job("a")], TestContext.Current.CancellationToken));

        Assert.Contains("InternalError", failure.Message);
    }

    [Fact]
    public void Sqs_TakesItsAddressFromTheHost_AndGivesWayToAQueueTheHostBrought()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IAmazonSQS>());
        services.AddSqsQueue<Job>(_ => "https://sqs.test/jobs");
        using (var provider = services.BuildServiceProvider())
            Assert.Equal("https://sqs.test/jobs", Assert.IsType<SqsMessageQueue<Job>>(provider.GetRequiredService<IMessageQueue<Job>>()).QueueUrl);

        var own = Substitute.For<IMessageQueue<Job>>();
        var hosted = new ServiceCollection();
        hosted.AddSingleton(own);
        hosted.AddSqsQueue<Job>(_ => "https://sqs.test/jobs");
        using var hostedProvider = hosted.BuildServiceProvider();
        Assert.Same(own, hostedProvider.GetRequiredService<IMessageQueue<Job>>());
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The queue did not get through its messages");

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }
}
