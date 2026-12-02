using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;
using Amazon.Lambda.SQSEvents;
using System.Text.Json;

namespace Bloop.AWS.Lambda;

// Consumes messages from an SQS queue. Each message is handled in its own scope, and
// only the messages that failed are reported back, so the queue redelivers those alone.
// The event source mapping must have ReportBatchItemFailures enabled.
public abstract class QueueHandler<TMessage> : LambdaHost
{
    protected abstract Task HandleMessageAsync(
        IServiceProvider services, TMessage message, CancellationToken cancellationToken);

    [LambdaSerializer(typeof(DefaultLambdaJsonSerializer))]
    public async Task<SQSBatchResponse> Handle(SQSEvent queueEvent, ILambdaContext context)
    {
        var failures = new List<SQSBatchResponse.BatchItemFailure>();

        foreach (var record in queueEvent.Records)
        {
            try
            {
                await InvokeAsync(context, CancellationToken.None, describeRequest: null, async (services, cancelled) =>
                {
                    var message = JsonSerializer.Deserialize<TMessage>(record.Body, GatewayResponses.JsonOptions)
                        ?? throw new JsonException("The message body is empty");

                    await HandleMessageAsync(services, message, cancelled);
                    return true;
                });
            }
            catch (Exception)
            {
                failures.Add(new SQSBatchResponse.BatchItemFailure { ItemIdentifier = record.MessageId });
            }
        }

        return new SQSBatchResponse(failures);
    }
}
