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
// from environment variables. Run inside another host, such as a test, the host
// composes one container from all its handlers and attaches it with UseServices.
public abstract class LambdaHost
{
    private static readonly TimeSpan DeadlineMargin = TimeSpan.FromSeconds(1);

    // What is kept back from telemetry at the end of an invocation, to return the answer in.
    private static readonly TimeSpan FlushMargin = TimeSpan.FromMilliseconds(200);

    // Keyed by handler type, as Lambda may construct the handler more than once. A failed
    // build is not cached, so a transient start-up failure does not poison the instance.
    private static readonly ConcurrentDictionary<Type, Lazy<ServiceProvider>> OwnedProviders = new();

    private static readonly ConcurrentDictionary<Type, bool> SnapshotHooked = new();

    private static readonly ConcurrentDictionary<Type, long> StaleDiscards = new();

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

    public void UseServices(IServiceProvider services)
    {
        _hostServices = services;
        Prepare();
    }

    // Checks what the handler kind can check before its first invocation, once it is
    // given or builds its services.
    private protected virtual void Prepare()
    {
    }

    protected IServiceProvider RootServices =>
        _hostServices
        ?? OwnedProviders.GetOrAdd(
            GetType(),
            _ => new Lazy<ServiceProvider>(BuildOwnedProvider, LazyThreadSafetyMode.PublicationOnly)).Value;

    private bool OwnsServices => _hostServices == null;

    // How soon after dropping its services over stale settings a function may do so
    // again. A setting that is simply wrong then costs a rebuild now and again instead
    // of one per invocation.
    internal static TimeSpan StaleDiscardInterval { get; set; } = TimeSpan.FromSeconds(10);

    // A failure this kind of handler turns into an answer for its caller. It describes
    // the caller's mistake, not a fault here, so it is not logged as one.
    protected virtual bool IsAnswerForTheCaller(Exception exception) => false;

    // Runs one invocation in its own scope. Failures are logged here with the full
    // exception and rethrown for the handler kind to translate.
    protected async Task<TResult> InvokeAsync<TResult>(
        ILambdaContext context,
        CancellationToken cancellationToken,
        Action<RequestContext>? describeRequest,
        Func<IServiceProvider, CancellationToken, Task<TResult>> invocation,
        bool flushTelemetry = true)
    {
        ILogger? logger = null;

        try
        {
            await using var scope = RootServices.CreateAsyncScope();
            logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(GetType());
            describeRequest?.Invoke(scope.ServiceProvider.GetRequiredService<RequestContext>());

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeUntilCancelled(context.RemainingTime));

            return await invocation(scope.ServiceProvider, deadline.Token);
        }
        catch (Exception ex) when (!IsAnswerForTheCaller(ex))
        {
            if (logger != null)
                logger.LogError(ex, "Invocation {RequestId} of {Handler} failed", context.AwsRequestId, GetType().Name);
            else
                context.Logger.LogError($"Invocation {context.AwsRequestId} of {GetType().Name} failed: {ex}");

            if (await DiscardStaleServicesAsync(ex))
                context.Logger.LogWarning(
                    $"{GetType().Name} was refused with the settings it started with and will read them again");

            throw;
        }
        finally
        {
            if (flushTelemetry)
                await FlushTelemetryAsync(context);
        }
    }

    // For a handler that runs several invocations before it answers and passes
    // flushTelemetry: false to each: one flush at the end covers them all.
    protected async Task FlushTelemetryAsync(ILambdaContext context)
    {
        if (OwnsServices && OwnedProviders.TryGetValue(GetType(), out var provider) && provider.IsValueCreated
            && provider.Value.GetService<LambdaTelemetry>() is { } telemetry)
            await telemetry.FlushAsync(context.RemainingTime - FlushMargin);
    }

    // A second is kept back to answer in, or half of what is left when that is less than
    // two seconds, so even an invocation that starts short of time is cancelled before
    // Lambda stops it.
    internal static TimeSpan TimeUntilCancelled(TimeSpan remaining) =>
        remaining > DeadlineMargin + DeadlineMargin ? remaining - DeadlineMargin
        : remaining > TimeSpan.Zero ? remaining / 2
        : TimeSpan.Zero;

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

    // A function keeps the settings it read when it started, and some of them change
    // underneath it: a database password is rotated without anything being deployed.
    // When a failure says so, the container is dropped and the next invocation builds
    // one from current settings. The invocation that found out has still failed.
    private async ValueTask<bool> DiscardStaleServicesAsync(Exception exception)
    {
        if (!OwnsServices || !OwnedProviders.TryGetValue(GetType(), out var provider) || !provider.IsValueCreated)
            return false;

        if (!provider.Value.GetServices<IStaleSettingsDetector>().Any(d => d.IndicatesStaleSettings(exception)))
            return false;

        var now = Environment.TickCount64;
        if (StaleDiscards.TryGetValue(GetType(), out var last) && now - last < StaleDiscardInterval.TotalMilliseconds)
            return false;

        StaleDiscards[GetType()] = now;
        await DiscardOwnedServicesAsync();
        return true;
    }

    private ServiceProvider BuildOwnedProvider()
    {
        Prepare();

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
            services.AddOriginOptions();
            return services;
        }
    }
}
