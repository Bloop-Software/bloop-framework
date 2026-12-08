using Bloop.Queues;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Threading.Channels;

namespace Bloop.AWS.Lambda.LocalHost;

public static class LocalQueueExtensions
{
    extension(IServiceCollection services)
    {
        // Stands in for an SQS queue and its event source: messages sent to TMessage's
        // queue are handed to the handler in this process, one at a time. A message that
        // fails is tried again a few times and then dropped, and what is still waiting
        // when the process stops is lost, so this suits work that is a courtesy.
        public IServiceCollection AddQueuedLambda<TMessage>(
            QueueHandler<TMessage> handler, IConfiguration configuration, string name)
        {
            services.AddLambdaHandler(handler, configuration);

            var queue = new LocalMessageQueue<TMessage>();
            services.Replace(ServiceDescriptor.Singleton<IMessageQueue<TMessage>>(queue));
            services.AddSingleton<IHostedService>(provider => new LocalQueueService<TMessage>(
                handler, queue, name, provider, provider.GetRequiredService<ILoggerFactory>().CreateLogger(name)));
            return services;
        }
    }
}

internal sealed class LocalMessageQueue<TMessage> : IMessageQueue<TMessage>
{
    private readonly Channel<TMessage> _channel = Channel.CreateUnbounded<TMessage>(new UnboundedChannelOptions { SingleReader = true });

    public ChannelReader<TMessage> Reader => _channel.Reader;

    public Task SendAsync(IReadOnlyCollection<TMessage> messages, CancellationToken cancellationToken = default)
    {
        foreach (var message in messages)
            _channel.Writer.TryWrite(message);

        return Task.CompletedTask;
    }
}

internal sealed class LocalQueueService<TMessage>(
    QueueHandler<TMessage> handler, LocalMessageQueue<TMessage> queue, string name, IServiceProvider services, ILogger logger)
    : BackgroundService
{
    internal const int Attempts = 3;

    internal static TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        handler.UseServices(services);

        try
        {
            await foreach (var message in queue.Reader.ReadAllAsync(stoppingToken))
                await ProcessAsync(message, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task ProcessAsync(TMessage message, CancellationToken stoppingToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await handler.ProcessAsync(message, new LocalLambdaContext(name, Guid.NewGuid().ToString("N"), logger), stoppingToken);
                return;
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested && attempt < Attempts)
            {
                // Already logged by the handler.
                await Task.Delay(RetryDelay, stoppingToken);
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("{Queue} dropped a message after {Attempts} failed attempts", name, Attempts);
                return;
            }
        }
    }
}
