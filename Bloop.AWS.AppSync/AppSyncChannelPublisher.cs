using Amazon.Runtime;
using Amazon.Runtime.Credentials;
using Bloop.Realtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Bloop.AWS.AppSync;

// Publishes to the channels of an AppSync event API, which takes one channel to a request.
public sealed class AppSyncChannelPublisher(
    HttpClient httpClient,
    Func<CancellationToken, Task<ImmutableCredentials>> credentials,
    string host,
    string region,
    TimeProvider timeProvider) : IChannelPublisher
{
    public const int MaxRequestsAtOnce = 8;

    private readonly AwsRequestSigner _signer = new("appsync", region);
    private readonly Uri _address = new($"https://{host}/event");

    public async Task PublishAsync(
        IReadOnlyCollection<string> channels, string message, CancellationToken cancellationToken = default)
    {
        if (channels.Count == 0)
            return;

        var signWith = await credentials(cancellationToken);
        var failures = new List<Exception>();

        await Parallel.ForEachAsync(
            channels,
            new ParallelOptions { MaxDegreeOfParallelism = MaxRequestsAtOnce, CancellationToken = cancellationToken },
            async (channel, cancellation) =>
            {
                try
                {
                    await PublishAsync(channel, message, signWith, cancellation);
                }
                catch (Exception ex) when (!cancellation.IsCancellationRequested)
                {
                    lock (failures)
                        failures.Add(ex);
                }
            });

        if (failures.Count > 0)
        {
            throw new ChannelPublishException(
                $"{failures.Count} of {channels.Count} channels could not be published to: {failures[0].Message}", failures[0]);
        }
    }

    private async Task PublishAsync(
        string channel, string message, ImmutableCredentials signWith, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new { channel, events = new[] { message } });

        using var request = new HttpRequestMessage(HttpMethod.Post, _address) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        _signer.Sign(request, body, signWith, timeProvider.GetUtcNow());

        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new ChannelPublishException($"AppSync answered {(int)response.StatusCode}");
    }
}

public static class AppSyncServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        // Publishes to the event API whose HTTP host name host gives, read once, when it is
        // first needed, as the role the host runs as. A publisher registered first is kept.
        public IServiceCollection AddAppSyncChannels(Func<IServiceProvider, string> host)
        {
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<IChannelPublisher>(provider => new AppSyncChannelPublisher(
                new HttpClient(),
                async _ => await (await DefaultAWSCredentialsIdentityResolver.GetCredentialsAsync()).GetCredentialsAsync(),
                host(provider),
                FallbackRegionFactory.GetRegionEndpoint()?.SystemName
                    ?? throw new InvalidOperationException("The AWS region is not known"),
                provider.GetRequiredService<TimeProvider>()));
            return services;
        }
    }
}
