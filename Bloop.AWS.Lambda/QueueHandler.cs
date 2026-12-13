using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;
using Amazon.Lambda.SQSEvents;
using Bloop.Queues;

namespace Bloop.AWS.Lambda;

// Work done for each message a queue delivers. In AWS an SQS event source invokes Handle
// with a batch; each message is processed in a scope of its own, and only those that fail
// are handed back to be delivered again, which needs ReportBatchItemFailures on the event
// source. Other hosts call ProcessAsync with each message they take.
public abstract class QueueHandler<TMessage> : LambdaHost
{
    // Messages left when the invocation has less than this to run are handed back to be
    // delivered again rather than started with too little time to finish.
    protected virtual TimeSpan TimeToStartAMessage => TimeSpan.FromSeconds(5);

    protected abstract Task ProcessAsync(IServiceProvider services, TMessage message, CancellationToken cancellationToken);

    [LambdaSerializer(typeof(DefaultLambdaJsonSerializer))]
    public async Task<SQSBatchResponse> Handle(SQSEvent queueEvent, ILambdaContext context)
    {
        var failures = new List<SQSBatchResponse.BatchItemFailure>();

        foreach (var record in queueEvent.Records ?? [])
        {
            if (context.RemainingTime < TimeToStartAMessage)
            {
                failures.Add(new SQSBatchResponse.BatchItemFailure { ItemIdentifier = record.MessageId });
                continue;
            }

            try
            {
                await ProcessAsync(context, () => QueueMessages.Read<TMessage>(record.Body), CancellationToken.None);
            }
            catch (Exception)
            {
                // Already logged with the invocation.
                failures.Add(new SQSBatchResponse.BatchItemFailure { ItemIdentifier = record.MessageId });
            }
        }

        return new SQSBatchResponse { BatchItemFailures = failures };
    }

    public Task ProcessAsync(TMessage message, ILambdaContext context, CancellationToken cancellationToken) =>
        ProcessAsync(context, () => message, cancellationToken);

    // A message that cannot be read fails inside the invocation, so it is logged like any
    // other failure.
    private Task ProcessAsync(ILambdaContext context, Func<TMessage> read, CancellationToken cancellationToken) =>
        InvokeAsync(context, cancellationToken, describeRequest: null, async (services, invocationCancelled) =>
        {
            await ProcessAsync(services, read(), invocationCancelled);
            return true;
        });
}
