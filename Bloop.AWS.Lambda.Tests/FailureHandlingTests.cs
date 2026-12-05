using Amazon.Lambda.CloudWatchEvents.ScheduledEvents;
using Amazon.Lambda.SQSEvents;
using Bloop.AWS.Lambda.Routing;
using Bloop.Hosting;
using Bloop.WebApi;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Net;
using Xunit;

namespace Bloop.AWS.Lambda.Tests;

public class FailureHandlingTests
{
    private sealed class CapturedErrors : ILoggerProvider, ILogger
    {
        public List<Exception?> Exceptions { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
                Exceptions.Add(exception);
        }

        public void Dispose()
        {
        }
    }

    private sealed class RefusedJob : ScheduledHandler
    {
        public static readonly CapturedErrors Errors = new();

        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration) =>
            services.AddLogging(logging => logging.AddProvider(Errors));

        protected override Task RunAsync(IServiceProvider services, CancellationToken cancellationToken) =>
            throw new WebApiException(HttpStatusCode.Conflict, "Already done");
    }

    private sealed class RefusedMessages : QueueHandler<string>
    {
        public static readonly CapturedErrors Errors = new();

        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration) =>
            services.AddLogging(logging => logging.AddProvider(Errors));

        protected override Task HandleMessageAsync(
            IServiceProvider services, string message, CancellationToken cancellationToken) =>
            throw new WebApiException(HttpStatusCode.NotFound, "No such thing");
    }

    private sealed class RefusingApi : RoutedHandler
    {
        public static readonly CapturedErrors Errors = new();

        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration) =>
            services.AddLogging(logging => logging.AddProvider(Errors));

        protected override void MapRoutes(RouteBuilder routes)
        {
            routes.Get("/refused", _ => throw new WebApiException(HttpStatusCode.Conflict, "Already done"));
            routes.Get("/broken", _ => throw new InvalidOperationException("broken"));
        }
    }

    [Fact]
    public async Task ScheduledWork_RefusedByBusinessRules_IsLogged_BecauseNobodyIsThereToBeTold()
    {
        await Assert.ThrowsAsync<WebApiException>(
            () => new RefusedJob().Handle(new ScheduledEvent(), new TestLambdaContext()));

        Assert.IsType<WebApiException>(Assert.Single(RefusedJob.Errors.Exceptions));
    }

    [Fact]
    public async Task QueuedWork_RefusedByBusinessRules_IsLoggedAndReportedAsFailed()
    {
        var batch = new SQSEvent { Records = [new SQSEvent.SQSMessage { MessageId = "1", Body = "\"x\"" }] };

        var response = await new RefusedMessages().Handle(batch, new TestLambdaContext());

        Assert.Equal("1", Assert.Single(response.BatchItemFailures).ItemIdentifier);
        Assert.IsType<WebApiException>(Assert.Single(RefusedMessages.Errors.Exceptions));
    }

    [Fact]
    public async Task ApiRequest_RefusedByBusinessRules_IsAnsweredAndNotLoggedAsAFault()
    {
        var handler = new RefusingApi();

        var refused = await handler.Handle(RoutedHandlerTests.Event("GET", "/refused"), new TestLambdaContext());
        Assert.Equal(409, refused.StatusCode);
        Assert.Empty(RefusingApi.Errors.Exceptions);

        var broken = await handler.Handle(RoutedHandlerTests.Event("GET", "/broken"), new TestLambdaContext());
        Assert.Equal(500, broken.StatusCode);
        Assert.IsType<InvalidOperationException>(Assert.Single(RefusingApi.Errors.Exceptions));
    }

    private sealed class PasswordRotated() : Exception("password authentication failed");

    private sealed class RotationDetector : IStaleSettingsDetector
    {
        public bool IndicatesStaleSettings(Exception exception) => exception.InnerException is PasswordRotated;
    }

    private sealed class Database
    {
        public static int Built;
        public static bool RefusesConnections;
    }

    private sealed class DatabaseJob : ScheduledHandler
    {
        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration)
        {
            Database.Built++;
            services.AddSingleton<IStaleSettingsDetector, RotationDetector>();
        }

        protected override Task RunAsync(IServiceProvider services, CancellationToken cancellationToken) =>
            Database.RefusesConnections
                ? throw new InvalidOperationException("Query failed", new PasswordRotated())
                : Task.CompletedTask;
    }

    private static Task RunAsync(DatabaseJob job) => job.Handle(new ScheduledEvent(), new TestLambdaContext());

    [Fact]
    public async Task SettingsRefusedSinceStartUp_AreReadAgainForTheNextInvocation_ButNotOnEveryFailure()
    {
        var interval = LambdaHost.StaleDiscardInterval;
        var job = new DatabaseJob();

        try
        {
            await RunAsync(job);
            await RunAsync(job);
            Assert.Equal(1, Database.Built);

            Database.RefusesConnections = true;
            var context = new TestLambdaContext();
            await Assert.ThrowsAsync<InvalidOperationException>(() => job.Handle(new ScheduledEvent(), context));
            Assert.Contains(context.Errors, line => line.Contains("will read them again"));

            Database.RefusesConnections = false;
            await RunAsync(job);
            Assert.Equal(2, Database.Built);

            Database.RefusesConnections = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(job));
            Database.RefusesConnections = false;
            await RunAsync(job);
            Assert.Equal(2, Database.Built);

            LambdaHost.StaleDiscardInterval = TimeSpan.Zero;
            Database.RefusesConnections = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(job));
            Database.RefusesConnections = false;
            await RunAsync(job);
            Assert.Equal(3, Database.Built);
        }
        finally
        {
            LambdaHost.StaleDiscardInterval = interval;
            Database.RefusesConnections = false;
        }
    }

    private sealed class OrdinaryFailure : ScheduledHandler
    {
        public static int Built;

        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration)
        {
            Built++;
            services.AddSingleton<IStaleSettingsDetector, RotationDetector>();
        }

        protected override Task RunAsync(IServiceProvider services, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Query failed");
    }

    [Fact]
    public async Task AnyOtherFailure_KeepsTheServicesItHas()
    {
        var job = new OrdinaryFailure();

        for (var i = 0; i < 3; i++)
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => job.Handle(new ScheduledEvent(), new TestLambdaContext()));

        Assert.Equal(1, OrdinaryFailure.Built);
    }
}
