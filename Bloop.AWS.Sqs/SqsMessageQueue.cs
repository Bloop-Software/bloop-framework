using Amazon.SQS;
using Amazon.SQS.Model;
using Bloop.Queues;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Globalization;

namespace Bloop.AWS.Sqs;

// An SQS queue, written to in batches of as many messages as one request may carry.
public sealed class SqsMessageQueue<TMessage>(IAmazonSQS sqs, string queueUrl) : IMessageQueue<TMessage>
{
    public const int MaxBatchSize = 10;

    public string QueueUrl { get; } = queueUrl;

    public async Task SendAsync(IReadOnlyCollection<TMessage> messages, CancellationToken cancellationToken = default)
    {
        foreach (var batch in messages.Chunk(MaxBatchSize))
        {
            SendMessageBatchResponse response;
            try
            {
                response = await sqs.SendMessageBatchAsync(new SendMessageBatchRequest
                {
                    QueueUrl = QueueUrl,
                    Entries = batch
                        .Select((message, index) => new SendMessageBatchRequestEntry(
                            index.ToString(CultureInfo.InvariantCulture), QueueMessages.Write(message)))
                        .ToList(),
                }, cancellationToken);
            }
            catch (AmazonSQSException ex)
            {
                throw new MessageQueueException($"The queue did not take {batch.Length} messages: {ex.Message}", ex);
            }

            if (response.Failed is { Count: > 0 } failed)
            {
                throw new MessageQueueException(
                    $"The queue did not take {failed.Count} of {batch.Length} messages: {failed[0].Code} {failed[0].Message}");
            }
        }
    }
}

public static class SqsQueueServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        // Sends TMessage to the queue at the address queueUrl gives, read once, when the
        // queue is first needed. A queue the host registered first is kept.
        public IServiceCollection AddSqsQueue<TMessage>(Func<IServiceProvider, string> queueUrl)
        {
            services.TryAddSingleton<IAmazonSQS>(_ => new AmazonSQSClient());
            services.TryAddSingleton<IMessageQueue<TMessage>>(provider =>
                new SqsMessageQueue<TMessage>(provider.GetRequiredService<IAmazonSQS>(), queueUrl(provider)));
            return services;
        }
    }
}
