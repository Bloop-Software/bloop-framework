using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Data;
using Xunit;

namespace Bloop.EntityFramework.PostgreSql.Tests;

// What the scope under test is doing, as a host would know it from its request.
public sealed class Operation
{
    public bool OnlyReads { get; set; }
}

public sealed class ReadOnlyCatalogueDbContext(DbContextOptions<ReadOnlyCatalogueDbContext> options)
    : DbContext(options), IReadOnlyDbContext;

internal static class ReaderTestServices
{
    public static ServiceProvider Build(string writer, string? reader)
    {
        var services = new ServiceCollection();
        services.AddScoped<Operation>();
        services.AddSharedNpgsqlConnection(writer);
        services.AddReaderNpgsqlConnection(_ => reader, provider => provider.GetRequiredService<Operation>().OnlyReads);
        services.AddDbContext<ShopDbContext>((provider, options) => options.UseSharedNpgsqlConnection(provider));
        services.AddReadOnlyDbContext<ReadOnlyShopDbContext, ShopDbContext>(
            (provider, options) => options.UseReaderNpgsqlConnection(provider));
        services.AddReadOnlyDbContext<ReadOnlyCatalogueDbContext, DbContext>(
            (provider, options) => options.UseReaderNpgsqlConnection(provider));
        services.AddUnitOfWorkContext<ShopDbContext>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    public static AsyncServiceScope Scope(this ServiceProvider provider, bool onlyReads)
    {
        var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<Operation>().OnlyReads = onlyReads;
        return scope;
    }

    public static NpgsqlConnection ConnectionOf<TContext>(this AsyncServiceScope scope) where TContext : DbContext =>
        (NpgsqlConnection)scope.ServiceProvider.GetRequiredService<TContext>().Database.GetDbConnection();

    // Where the connection would go: one that has not been opened has no host of its own yet.
    public static string? HostOf<TContext>(this AsyncServiceScope scope) where TContext : DbContext =>
        new NpgsqlConnectionStringBuilder(scope.ConnectionOf<TContext>().ConnectionString).Host;
}

// No connection is opened here, so these need no server.
public class ReaderRoutingTests
{
    private const string Writer = "Host=writer.invalid;Database=shop;Username=app";
    private const string Reader = "Host=reader.invalid;Database=shop;Username=app";

    [Fact]
    public async Task ScopeThatOnlyReads_HasItsReadOnlyContextsOnOneConnectionToTheReader()
    {
        await using var provider = ReaderTestServices.Build(Writer, Reader);
        await using var scope = provider.Scope(onlyReads: true);

        Assert.True(scope.ServiceProvider.GetRequiredService<DatabaseRoute>().ReadsFromReader);
        Assert.Equal("reader.invalid", scope.HostOf<ReadOnlyShopDbContext>());
        Assert.Same(scope.ConnectionOf<ReadOnlyShopDbContext>(), scope.ConnectionOf<ReadOnlyCatalogueDbContext>());
        Assert.Equal("writer.invalid", scope.HostOf<ShopDbContext>());
    }

    [Fact]
    public async Task AnyOtherScope_KeepsEveryContextOnTheWritersConnection()
    {
        await using var provider = ReaderTestServices.Build(Writer, Reader);
        await using var scope = provider.Scope(onlyReads: false);

        var writer = scope.ConnectionOf<ShopDbContext>();

        Assert.False(scope.ServiceProvider.GetRequiredService<DatabaseRoute>().ReadsFromReader);
        Assert.Equal("writer.invalid", scope.HostOf<ShopDbContext>());
        Assert.Same(writer, scope.ConnectionOf<ReadOnlyShopDbContext>());
        Assert.Same(writer, scope.ConnectionOf<ReadOnlyCatalogueDbContext>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task WithoutAReader_AScopeThatOnlyReadsUsesTheWritersConnection_AndNoSecondPoolIsMade(string? reader)
    {
        await using var provider = ReaderTestServices.Build(Writer, reader);
        await using var scope = provider.Scope(onlyReads: true);

        Assert.Null(provider.GetRequiredService<NpgsqlReaderDataSource>().DataSource);
        Assert.False(scope.ServiceProvider.GetRequiredService<DatabaseRoute>().ReadsFromReader);
        Assert.Same(scope.ConnectionOf<ShopDbContext>(), scope.ConnectionOf<ReadOnlyShopDbContext>());
    }

    [Fact]
    public async Task TheRoute_IsSettledWhenTheScopeFirstAsks_AndHoldsForEveryContextAfterThat()
    {
        await using var provider = ReaderTestServices.Build(Writer, Reader);
        await using var scope = provider.Scope(onlyReads: true);

        var first = scope.ConnectionOf<ReadOnlyShopDbContext>();
        scope.ServiceProvider.GetRequiredService<Operation>().OnlyReads = false;

        Assert.Same(first, scope.ConnectionOf<ReadOnlyCatalogueDbContext>());
        Assert.Equal("reader.invalid", scope.HostOf<ReadOnlyCatalogueDbContext>());
    }

    [Fact]
    public async Task EachScope_HasAReaderConnectionOfItsOwn_FromOnePool()
    {
        await using var provider = ReaderTestServices.Build(Writer, Reader);
        await using var one = provider.Scope(onlyReads: true);
        await using var other = provider.Scope(onlyReads: true);

        Assert.NotSame(one.ConnectionOf<ReadOnlyShopDbContext>(), other.ConnectionOf<ReadOnlyShopDbContext>());
        Assert.Same(
            one.ServiceProvider.GetRequiredService<NpgsqlReaderDataSource>(),
            other.ServiceProvider.GetRequiredService<NpgsqlReaderDataSource>());
    }

    [Fact]
    public async Task WhereNoReaderWasRegistered_ReadOnlyContextsUseTheWritersConnection()
    {
        var services = new ServiceCollection();
        services.AddSharedNpgsqlConnection(Writer);
        services.AddDbContext<ShopDbContext>((provider, options) => options.UseSharedNpgsqlConnection(provider));
        services.AddReadOnlyDbContext<ReadOnlyShopDbContext, ShopDbContext>(
            (provider, options) => options.UseReaderNpgsqlConnection(provider));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        Assert.Same(scope.ConnectionOf<ShopDbContext>(), scope.ConnectionOf<ReadOnlyShopDbContext>());
    }
}

// The reader here is a second connection to the same database, which is as far apart as
// the two can be without a second server: what one has not committed the other cannot see.
public class ReaderConnectionTests : PostgresTestBase
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var context = Context();
        await MigrateAsync(context, CreateTables);
    }

    private ServiceProvider BuildProvider() => ReaderTestServices.Build(Database.ConnectionString, Database.ConnectionString);

    private static Order NewOrder(string reference) =>
        new() { Id = Guid.NewGuid(), OwnerId = Owner, Reference = reference };

    private sealed class OpenCounter
    {
        public OpenCounter(NpgsqlConnection connection) =>
            connection.StateChange += (_, change) =>
            {
                if (change.CurrentState == ConnectionState.Open)
                    Count++;
            };

        public int Count { get; private set; }
    }

    [Fact]
    public async Task ScopeThatOnlyReads_ReadsOnTheReader_OutsideTheWritersTransaction()
    {
        await using var provider = BuildProvider();
        await using var scope = provider.Scope(onlyReads: true);
        var shop = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var readOnly = scope.ServiceProvider.GetRequiredService<ReadOnlyShopDbContext>();

        await using (var transaction = await shop.Database.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            shop.Orders.Add(NewOrder("READER-1"));
            await shop.SaveChangesAsync(TestContext.Current.CancellationToken);

            Assert.False(await readOnly.Orders.AnyAsync(TestContext.Current.CancellationToken));
            Assert.Null(readOnly.Database.CurrentTransaction);

            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal("READER-1", (await readOnly.Orders.SingleAsync(TestContext.Current.CancellationToken)).Reference);
    }

    [Fact]
    public async Task ScopeThatOnlyReads_NeverOpensTheWritersConnection()
    {
        await using (var seed = Context())
        {
            seed.Orders.Add(NewOrder("READER-2"));
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var provider = BuildProvider();
        await using var scope = provider.Scope(onlyReads: true);
        var writerOpens = new OpenCounter(scope.ConnectionOf<ShopDbContext>());
        var readerOpens = new OpenCounter(scope.ConnectionOf<ReadOnlyShopDbContext>());

        var found = await scope.ServiceProvider.GetRequiredService<ReadOnlyShopDbContext>().Orders
            .Select(o => o.Reference)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["READER-2"], found);
        Assert.Equal(0, writerOpens.Count);
        Assert.Equal(1, readerOpens.Count);
    }

    [Fact]
    public async Task AnyOtherScope_ReadsWhatItHasWrittenAndNotYetCommitted()
    {
        await using var provider = BuildProvider();
        await using var scope = provider.Scope(onlyReads: false);
        var shop = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var readOnly = scope.ServiceProvider.GetRequiredService<ReadOnlyShopDbContext>();
        var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        var seenInside = await unit.ExecuteAsync(async () =>
        {
            shop.Orders.Add(NewOrder("WRITER-1"));
            await shop.SaveChangesAsync(TestContext.Current.CancellationToken);
            return await readOnly.Orders.AnyAsync(o => o.Reference == "WRITER-1", TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);

        Assert.True(seenInside);
    }

    [Fact]
    public async Task ReadOnlyContextOnTheReader_StillRefusesToWrite()
    {
        await using var provider = BuildProvider();
        await using var scope = provider.Scope(onlyReads: true);
        var readOnly = scope.ServiceProvider.GetRequiredService<ReadOnlyShopDbContext>();

        readOnly.Orders.Add(NewOrder("READER-3"));

        await Assert.ThrowsAsync<NotSupportedException>(() => readOnly.SaveChangesAsync(TestContext.Current.CancellationToken));
    }
}
