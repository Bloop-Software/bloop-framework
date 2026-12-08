using Pulumi;
using System.Text.Json;
using Aws = Pulumi.Aws;

namespace Bloop.AWS.Deploy;

// A function whose consumer is this queue's: it is given messages in batches, and a
// message it fails on goes back on the queue on its own. MaximumConcurrency caps how many
// copies the queue runs at once; AWS allows no fewer than two.
public sealed record QueueSource(Output<string> QueueArn, int BatchSize = 10, int MaximumConcurrency = 2);

// A consumer's time limit has to be below VisibilityTimeoutSeconds, and AWS advises six
// times it, so a message is not handed out again while it is still being worked on.
public sealed record QueueArgs(
    string Prefix,
    string Name,
    int VisibilityTimeoutSeconds,
    int RetentionSeconds = 4 * 24 * 3600,
    int MaxReceiveCount = 5);

public sealed record QueueResult(Aws.Sqs.Queue Queue, Aws.Sqs.Queue DeadLetters);

public static class Queues
{
    public const int DeadLetterRetentionSeconds = 14 * 24 * 3600;

    // A message received MaxReceiveCount times without being dealt with is moved to the
    // dead-letter queue and kept there for two weeks, to be looked at and sent back.
    public static QueueResult Create(QueueArgs args, CustomResourceOptions? options = null)
    {
        var deadLetters = new Aws.Sqs.Queue($"{args.Name}-dead-letters", new Aws.Sqs.QueueArgs
        {
            Name = $"{args.Prefix}-{args.Name}-dead-letters",
            MessageRetentionSeconds = DeadLetterRetentionSeconds,
            SqsManagedSseEnabled = true,
        }, options);

        var queue = new Aws.Sqs.Queue($"{args.Name}-queue", new Aws.Sqs.QueueArgs
        {
            Name = $"{args.Prefix}-{args.Name}",
            VisibilityTimeoutSeconds = args.VisibilityTimeoutSeconds,
            MessageRetentionSeconds = args.RetentionSeconds,
            SqsManagedSseEnabled = true,
            RedrivePolicy = deadLetters.Arn.Apply(arn => RedrivePolicy(arn, args.MaxReceiveCount)),
        }, options);

        return new QueueResult(queue, deadLetters);
    }

    public static string RedrivePolicy(string deadLetterArn, int maxReceiveCount) => JsonSerializer.Serialize(new
    {
        deadLetterTargetArn = deadLetterArn,
        maxReceiveCount,
    });

    // What a function needs of the queue it consumes.
    public static IReadOnlyList<FunctionPermission> ConsumerPermissions(Output<string> queueArn) =>
    [
        new("sqs:ReceiveMessage", queueArn),
        new("sqs:DeleteMessage", queueArn),
        new("sqs:ChangeMessageVisibility", queueArn),
        new("sqs:GetQueueAttributes", queueArn),
    ];
}
