using Amazon.Lambda.CloudWatchEvents.ScheduledEvents;
using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;

namespace Bloop.AWS.Lambda;

// Work that runs on a timer rather than in answer to a request. In AWS an EventBridge
// schedule invokes Handle; other hosts call RunAsync from their own timer.
public abstract class ScheduledHandler : LambdaHost
{
    protected abstract Task RunAsync(IServiceProvider services, CancellationToken cancellationToken);

    [LambdaSerializer(typeof(DefaultLambdaJsonSerializer))]
    public Task Handle(ScheduledEvent scheduledEvent, ILambdaContext context) =>
        RunAsync(context, CancellationToken.None);

    public Task RunAsync(ILambdaContext context, CancellationToken cancellationToken) =>
        InvokeAsync(context, cancellationToken, describeRequest: null, async (services, invocationCancelled) =>
        {
            await RunAsync(services, invocationCancelled);
            return true;
        });
}
