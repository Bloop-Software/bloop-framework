using Amazon.Lambda.Core;
using Bloop.AWS.Secrets;
using Bloop.Hosting;
using Bloop.WebApi;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;

namespace Bloop.AWS.Lambda;

// Common base of every handler kind. A handler declares the services it needs in
// ConfigureServices and gets a fresh scope per invocation.
//
// Deployed as a Lambda function, the handler builds and owns its container, configured
// from environment variables. Run inside another host, such as the Kestrel adapter, the
// host composes one container from all its handlers and attaches it with UseServices.
public abstract class LambdaHost
{
    private static readonly TimeSpan DeadlineMargin = TimeSpan.FromSeconds(1);

    // Keyed by handler type, as Lambda may construct the handler more than once. A failed
    // build is not cached, so a transient start-up failure does not poison the instance.
    private static readonly ConcurrentDictionary<Type, Lazy<ServiceProvider>> OwnedProviders = new();

    private static readonly ConcurrentDictionary<Type, bool> SnapshotHooked = new();

    private IServiceProvider? _hostServices;

    protected LambdaHost()
    {
        // SnapStart only honours hooks registered while Lambda constructs the handler.
        // Outside Lambda nothing ever takes a snapshot, so they would only pile up.
        if (Environment.GetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME") != null
            && SnapshotHooked.TryAdd(GetType(), true))
        {
            SnapshotRestore.RegisterBeforeSnapshot(() => WarmUpForSnapshotAsync(CancellationToken.None));
            SnapshotRestore.RegisterAfterRestore(DiscardOwnedServicesAsync);
        }
    }

    public virtual void ConfigureServices(IServiceCollection services, IConfiguration configuration) { }

    public void UseServices(IServiceProvider services) => _hostServices = services;

    protected IServiceProvider RootServices =>
        _hostServices
        ?? OwnedProviders.GetOrAdd(
            GetType(),
            _ => new Lazy<ServiceProvider>(BuildOwnedProvider, LazyThreadSafetyMode.PublicationOnly)).Value;

    private bool OwnsServices => _hostServices == null;

    // Runs one invocation in its own scope. Failures are logged here with the full
    // exception and rethrown for the handler kind to translate.
    protected async Task<TResult> InvokeAsync<TResult>(
        ILambdaContext context,
        CancellationToken cancellationToken,
        Action<RequestContext>? describeRequest,
        Func<IServiceProvider, CancellationToken, Task<TResult>> invocation)
    {
        ILogger? logger = null;

        try
        {
            await using var scope = RootServices.CreateAsyncScope();
            logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(GetType());
            describeRequest?.Invoke(scope.ServiceProvider.GetRequiredService<RequestContext>());

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (context.RemainingTime > DeadlineMargin + DeadlineMargin)
                deadline.CancelAfter(context.RemainingTime - DeadlineMargin);

            return await invocation(scope.ServiceProvider, deadline.Token);
        }
        catch (Exception ex) when (ex is not WebApiException)
        {
            if (logger != null)
                logger.LogError(ex, "Invocation {RequestId} of {Handler} failed", context.AwsRequestId, GetType().Name);
            else
                context.Logger.LogError($"Invocation {context.AwsRequestId} of {GetType().Name} failed: {ex}");

            throw;
        }
        finally
        {
            if (OwnsServices && OwnedProviders.TryGetValue(GetType(), out var provider) && provider.IsValueCreated)
                provider.Value.GetService<LambdaTelemetry>()?.Flush();
        }
    }

    internal async ValueTask WarmUpForSnapshotAsync(CancellationToken cancellationToken)
    {
        await using var scope = RootServices.CreateAsyncScope();

        foreach (var warmUp in scope.ServiceProvider.GetServices<ISnapshotWarmUp>())
            await warmUp.WarmUpAsync(cancellationToken);
    }

    // A process resumed from a snapshot still holds what the snapshot read: secrets that
    // may have rotated since, and connections that no longer exist. Dropping the
    // container makes the first invocation build a new one from current settings, which
    // is quick because the code is already loaded and compiled.
    internal async ValueTask DiscardOwnedServicesAsync()
    {
        if (OwnedProviders.TryRemove(GetType(), out var provider) && provider.IsValueCreated)
            await provider.Value.DisposeAsync();
    }

    private ServiceProvider BuildOwnedProvider()
    {
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().AddSecretsManager().Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLambdaTelemetry(configuration);
        services.AddLambdaHostServices();
        ConfigureServices(services, configuration);

        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        // Options validation does no I/O, so waiting on it here cannot stall the thread.
        provider.GetService<IAsyncStartupValidator>()?.ValidateAsync(CancellationToken.None).GetAwaiter().GetResult();
        provider.GetRequiredService<LambdaTelemetry>().Start();
        return provider;
    }
}

public static class LambdaHostServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        // The services every handler relies on regardless of who builds the container.
        public IServiceCollection AddLambdaHostServices()
        {
            services.TryAddScoped<RequestContext>();
            services.TryAddScoped<IRequestContext>(provider => provider.GetRequiredService<RequestContext>());
            services.TryAddSingleton(TimeProvider.System);
            return services;
        }
    }
}
