using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Bloop.EntityFramework.PostgreSql.Tests;

// These run against a real server and are skipped unless BLOOP_TEST_PG is set.
public abstract class PostgresTestBase : IAsyncLifetime
{
    protected TemporaryDatabase Database { get; private set; } = null!;

    public virtual async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(TemporaryDatabase.ServerConnectionString == null, $"{TemporaryDatabase.ServerVariable} is not set");
        Database = await TemporaryDatabase.CreateAsync(TemporaryDatabase.ServerConnectionString!);

        await using var setup = new NpgsqlConnection(Database.ConnectionString);
        await setup.OpenAsync();
        await using var command = new NpgsqlCommand(
            "CREATE SCHEMA core; CREATE TABLE core.\"user\" (id uuid PRIMARY KEY); " +
            "INSERT INTO core.\"user\" VALUES ('11111111-1111-1111-1111-111111111111')", setup);
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (Database != null)
            await Database.DisposeAsync();
    }

    protected static readonly Guid Owner = Guid.Parse("11111111-1111-1111-1111-111111111111");

    protected ShopDbContext Context() =>
        new(new DbContextOptionsBuilder<ShopDbContext>().UseNpgsql(Database.ConnectionString).Options);

    protected sealed class ShopInitializer(params DatabaseMigration[] migrations) : IDatabaseInitializer
    {
        public string Schema => "shop";

        public IReadOnlyList<DatabaseMigration> Migrations => migrations;
    }

    protected static readonly DatabaseMigration CreateTables =
        new("001_tables", db => db.EnsureTablesAsync([typeof(OrderLine), typeof(Order)]));

    protected Task<int> MigrateAsync(ShopDbContext context, params DatabaseMigration[] migrations) =>
        MigrationRunner.RunAsync(context, new ShopInitializer(migrations), NullLogger.Instance);
}

public class MigrationTests : PostgresTestBase
{
    [Fact]
    public async Task RunAsync_AppliesEachMigrationOnce()
    {
        await using var context = Context();
        var second = new DatabaseMigration("002_noop", _ => Task.CompletedTask);

        Assert.Equal(1, await MigrateAsync(context, CreateTables));
        Assert.Equal(0, await MigrateAsync(context, CreateTables));
        Assert.Equal(1, await MigrateAsync(context, CreateTables, second));

        Assert.True(await context.TableExistsAsync("shop", "order"));
        Assert.True(await context.TableExistsAsync("shop", "order_line"));
        Assert.True(await context.TableExistsAsync("shop", "_schema_migrations"));
        Assert.True(await context.ConstraintExistsAsync("shop", "order", "order_owner_id_fkey"));
        Assert.True(await context.ConstraintExistsAsync("shop", "order", "order_reference_key"));
        Assert.True(await context.IndexExistsAsync("shop", "order_owner_notes_active_key"));
        Assert.False(await context.TableExistsAsync("shop", "missing"));
    }

    [Fact]
    public async Task RunAsync_FromSeveralProcessesAtOnce_AppliesEachMigrationOnce()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
        {
            await using var context = Context();
            return await MigrateAsync(context, CreateTables);
        }));

        Assert.Equal(1, results.Sum());
    }

    [Fact]
    public async Task RunAsync_FailingMigration_LeavesNothingBehind()
    {
        await using var context = Context();
        var broken = new DatabaseMigration("002_broken", _ => throw new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => MigrateAsync(context, CreateTables, broken));

        await using var check = Context();
        Assert.False(await check.TableExistsAsync("shop", "order"));
        Assert.Equal(1, await MigrateAsync(check, CreateTables));
    }

    [Fact]
    public async Task CreatedSchema_EnforcesFilteredIndexAlternateKeyAndDefaults()
    {
        await using var context = Context();
        await MigrateAsync(context, CreateTables);

        context.Orders.Add(new Order { Id = Guid.NewGuid(), OwnerId = Owner, Reference = "A", Notes = "same", Lines = [new OrderLine { Sku = "x" }] });
        context.Orders.Add(new Order { Id = Guid.NewGuid(), OwnerId = Owner, Reference = "B", Notes = "same", DeletedAt = DateTime.UtcNow });
        await context.SaveChangesAsync();

        // A second live order with the same owner and notes breaks the filtered unique index.
        context.Orders.Add(new Order { Id = Guid.NewGuid(), OwnerId = Owner, Reference = "C", Notes = "same" });
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        await using var check = Context();
        var stored = await check.Orders.Include(o => o.Lines).SingleAsync(o => o.Reference == "A");
        Assert.Equal("{}", stored.Attributes);
        Assert.Equal("A", stored.Lines.Single().OrderReference);
        Assert.True(stored.CreatedAt > DateTime.UtcNow.AddMinutes(-5));
    }

    // An older database: the order table without three columns, its indexes, its primary
    // key and its foreign key, and no table of order lines.
    private async Task CreateAnOlderDatabaseAsync()
    {
        await using var setup = new NpgsqlConnection(Database.ConnectionString);
        await setup.OpenAsync();
        await using var command = new NpgsqlCommand(
            "CREATE SCHEMA shop; CREATE TABLE shop.\"order\" (id uuid NOT NULL, owner_id uuid NOT NULL, " +
            "reference varchar(10) NOT NULL, notes text, created_at timestamptz NOT NULL DEFAULT now(), legacy text, " +
            "CONSTRAINT order_reference_key UNIQUE (reference)); " +
            $"INSERT INTO shop.\"order\" (id, owner_id, reference) VALUES (gen_random_uuid(), '{Owner}', 'OLD')", setup);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task EnsureOperations_ConvergeAnOlderDatabase_AndAreRepeatable()
    {
        await CreateAnOlderDatabaseAsync();

        var upgrade = new DatabaseMigration("002_upgrade", async db =>
        {
            for (var pass = 0; pass < 2; pass++)
            {
                await db.EnsurePrimaryKeyAsync<Order>();
                await db.EnsureColumnAsync<Order>(o => o.Quantity);
                await db.EnsureColumnAsync<Order>(o => o.DeletedAt);
                await db.EnsureColumnAsync<Order>(o => o.Attributes);
                await db.AlterColumnAsync<Order>(o => o.Reference);
                await db.EnsureIndexAsync<Order>("order_created_at_idx");
                await db.EnsureIndexAsync<Order>("order_owner_notes_active_key");
                await db.EnsureExtensionsAsync();
                await db.EnsureIndexAsync<Order>("order_notes_search_idx");
                await db.EnsureForeignKeyAsync<Order>("order_owner_id_fkey");
                await db.DropColumnIfExistsAsync<Order>("legacy");
                await db.EnsureTablesAsync([typeof(Order), typeof(OrderLine)]);
            }
        });

        await using var context = Context();
        Assert.Equal(1, await MigrateAsync(context, upgrade));
        Assert.Empty(await context.FindMissingAsync("shop"));

        Assert.True(await context.ConstraintExistsAsync("shop", "order", "order_pkey"));
        Assert.True(await context.ConstraintExistsAsync("shop", "order", "order_owner_id_fkey"));
        Assert.True(await context.ConstraintExistsAsync("shop", "order_line", "order_line_order_reference_fkey"));
        Assert.True(await context.IndexExistsAsync("shop", "order_created_at_idx"));
        Assert.True(await context.IndexExistsAsync("shop", "order_notes_search_idx"));
        Assert.False(await context.ColumnExistsAsync("shop", "order", "legacy"));

        var old = await context.Orders.SingleAsync();
        Assert.Equal(1, old.Quantity);
        Assert.Equal("{}", old.Attributes);
        Assert.Null(old.DeletedAt);

        // The reference column was 10 characters wide before the migration.
        context.Orders.Add(new Order { Id = Guid.NewGuid(), OwnerId = Owner, Reference = new string('R', 40) });
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task RunAsync_UpgradedDatabaseLacksWhatTheModelDeclares_IsRefused_NamingIt_AndKeepsNothing()
    {
        await CreateAnOlderDatabaseAsync();

        // What a forgotten step looks like: the model has moved on, the steps have not.
        var partial = new DatabaseMigration("002_partial", async db =>
        {
            await db.EnsurePrimaryKeyAsync<Order>();
            await db.EnsureColumnAsync<Order>(o => o.Quantity);
            await db.EnsureIndexAsync<Order>("order_created_at_idx");
        });

        await using var context = Context();
        var ex = await Assert.ThrowsAsync<SchemaMismatchException>(() => MigrateAsync(context, partial));

        Assert.Equal(
            [
                "column shop.order.attributes",
                "column shop.order.deleted_at",
                "foreign key order_owner_id_fkey on shop.order",
                "index order_notes_search_idx on shop.order",
                "index order_owner_notes_active_key on shop.order",
                "table shop.order_line",
            ],
            ex.Missing.Order());
        Assert.Contains("column shop.order.deleted_at", ex.Message);

        await using var check = Context();
        Assert.False(await check.ColumnExistsAsync("shop", "order", "quantity"));
        Assert.False(await check.TableExistsAsync("shop", "_schema_migrations"));
    }

    [Fact]
    public async Task EnsureForeignKey_UnknownName_IsAnError()
    {
        await using var context = Context();
        await MigrateAsync(context, CreateTables);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => context.EnsureForeignKeyAsync<Order>("nope"));

        Assert.Contains("'nope' is not defined on entity type 'Order'", ex.Message);
        await context.EnsureForeignKeyAsync<Order>("order_owner_id_fkey");
    }

    [Fact]
    public async Task EnsureExtensions_CreatesWhatTheModelDeclares_AndIsRepeatable()
    {
        await using var context = Context();
        Assert.False(await context.ExtensionExistsAsync("pg_trgm"));

        await context.EnsureExtensionsAsync();
        await context.EnsureExtensionsAsync();

        Assert.True(await context.ExtensionExistsAsync("pg_trgm"));
    }

    [Fact]
    public async Task NewTables_GetTheExtensionTheirIndexesNeed_AndTheIndexServesASearch()
    {
        await using var context = Context();
        await MigrateAsync(context, CreateTables);

        Assert.True(await context.ExtensionExistsAsync("pg_trgm"));
        Assert.True(await context.IndexExistsAsync("shop", "order_notes_search_idx"));

        context.Orders.Add(new Order { Id = Guid.NewGuid(), OwnerId = Owner, Reference = "A", Notes = "Quarterly Review notes" });
        context.Orders.Add(new Order { Id = Guid.NewGuid(), OwnerId = Owner, Reference = "B", Notes = "something else" });
        await context.SaveChangesAsync();

        var found = await context.Orders.Where(o => EF.Functions.ILike(o.Notes!, "%terly rev%")).Select(o => o.Reference).ToListAsync();
        Assert.Equal(["A"], found);
    }

    [Fact]
    public async Task DropTableIfExists_RemovesATableTheModelNoLongerMaps_AndIsRepeatable()
    {
        await using (var setup = new NpgsqlConnection(Database.ConnectionString))
        {
            await setup.OpenAsync();
            await using var command = new NpgsqlCommand("CREATE SCHEMA shop; CREATE TABLE shop.retired (id int)", setup);
            await command.ExecuteNonQueryAsync();
        }

        await using var context = Context();
        await context.DropTableIfExistsAsync("shop", "retired");
        await context.DropTableIfExistsAsync("shop", "retired");

        Assert.False(await context.TableExistsAsync("shop", "retired"));
    }

    private async Task SetUpAsync(string sql)
    {
        await using var setup = new NpgsqlConnection(Database.ConnectionString);
        await setup.OpenAsync();
        await using var command = new NpgsqlCommand(sql, setup);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task DropTableIfExists_TableStillReferred_IsNotCascaded()
    {
        await SetUpAsync(
            "CREATE SCHEMA shop; CREATE TABLE shop.parent (id int PRIMARY KEY); " +
            "CREATE TABLE shop.child (parent_id int REFERENCES shop.parent (id))");

        await using var context = Context();
        await Assert.ThrowsAsync<PostgresException>(() => context.DropTableIfExistsAsync("shop", "parent"));
        Assert.True(await context.TableExistsAsync("shop", "parent"));

        await context.DropTableIfExistsAsync("shop", "child");
        await context.DropTableIfExistsAsync("shop", "parent");
        Assert.False(await context.TableExistsAsync("shop", "parent"));
    }

    [Fact]
    public async Task EnsurePrimaryKey_TableKeyedOnTheSameColumnsUnderAnotherName_IsLeftAlone()
    {
        await SetUpAsync(
            "CREATE SCHEMA shop; CREATE TABLE shop.\"order\" (id uuid NOT NULL, owner_id uuid NOT NULL, " +
            "reference varchar(40) NOT NULL, CONSTRAINT legacy_order_id PRIMARY KEY (id))");

        await using var context = Context();
        await context.EnsurePrimaryKeyAsync<Order>();
        await context.EnsurePrimaryKeyAsync<Order>();

        Assert.True(await context.ConstraintExistsAsync("shop", "order", "legacy_order_id"));
        Assert.False(await context.ConstraintExistsAsync("shop", "order", "order_pkey"));
    }

    [Fact]
    public async Task EnsurePrimaryKey_TableKeyedOnOtherColumns_IsAnError()
    {
        await SetUpAsync(
            "CREATE SCHEMA shop; CREATE TABLE shop.\"order\" (id uuid NOT NULL, owner_id uuid NOT NULL, " +
            "reference varchar(40) NOT NULL, CONSTRAINT order_by_reference PRIMARY KEY (reference))");

        await using var context = Context();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => context.EnsurePrimaryKeyAsync<Order>());

        Assert.Contains("'order_by_reference' on (reference)", ex.Message);
        Assert.Contains("keys it on (id)", ex.Message);
    }

    [Fact]
    public async Task EnsureOperations_RejectTablesOwnedElsewhereAndUnknownMembers()
    {
        await using var context = Context();

        await Assert.ThrowsAsync<InvalidOperationException>(() => context.EnsureTablesAsync([typeof(OwnerReference)]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.EnsureColumnAsync<Order>(o => o.Lines));
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.EnsureIndexAsync<Order>("no_such_index"));
    }
}

public class SharedConnectionTests : PostgresTestBase
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var context = Context();
        await MigrateAsync(context, CreateTables);
    }

    private ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddSharedNpgsqlConnection(Database.ConnectionString);
        services.AddDbContext<ShopDbContext>((provider, options) => options.UseSharedNpgsqlConnection(provider));
        services.AddDbContext<AuditDbContext>((provider, options) => options.UseSharedNpgsqlConnection(provider));
        services.AddReadOnlyDbContext<ReadOnlyShopDbContext, ShopDbContext>(
            (provider, options) => options.UseSharedNpgsqlConnection(provider));
        services.AddUnitOfWorkContext<ShopDbContext>();
        services.AddUnitOfWorkContext<AuditDbContext>();
        return services.BuildServiceProvider();
    }

    private sealed class AuditDbContext(DbContextOptions<AuditDbContext> options) : DbContext(options)
    {
        public DbSet<OrderLine> Lines => Set<OrderLine>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<OrderLine>(entity =>
            {
                entity.ToTable("order_line", "shop");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Id).HasColumnName("id").UseIdentityAlwaysColumn();
                entity.Property(e => e.OrderReference).HasColumnName("order_reference");
                entity.Property(e => e.Sku).HasColumnName("sku");
            });
    }

    private static Order NewOrder(string reference) =>
        new() { Id = Guid.NewGuid(), OwnerId = Owner, Reference = reference };

    [Fact]
    public async Task UnitOfWork_CommitsAcrossContexts_AndReadOnlyContextSeesUncommittedRows()
    {
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var shop = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var audit = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var readOnly = scope.ServiceProvider.GetRequiredService<ReadOnlyShopDbContext>();
        var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        var seenInside = await unit.ExecuteAsync(async () =>
        {
            shop.Orders.Add(NewOrder("UOW-1"));
            await shop.SaveChangesAsync();
            audit.Lines.Add(new OrderLine { OrderReference = "UOW-1", Sku = "from-second-context" });

            return await readOnly.Orders.AnyAsync(o => o.Reference == "UOW-1");
        });

        Assert.True(seenInside);
        await using var check = Context();
        Assert.Equal("from-second-context", (await check.OrderLines.SingleAsync()).Sku);
    }

    // Each unit counts the orders and, finding room, adds one: neither sees the other's.
    [Fact]
    public async Task UnitOfWork_Serializable_OfTwoThatEachDecidedWithoutSeeingTheOther_OneFails()
    {
        await using var provider = BuildProvider();
        var bothHaveRead = new Barrier(2);

        async Task<Exception?> AddIfThereIsRoomAsync(string reference)
        {
            await using var scope = provider.CreateAsyncScope();
            var shop = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
            var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

            try
            {
                await unit.ExecuteSerializableAsync(async () =>
                {
                    var count = await shop.Orders.CountAsync();
                    await Task.Run(() => bothHaveRead.SignalAndWait(TimeSpan.FromSeconds(30)));

                    if (count == 0)
                        shop.Orders.Add(NewOrder(reference));
                });

                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        var outcomes = await Task.WhenAll(AddIfThereIsRoomAsync("FIRST"), AddIfThereIsRoomAsync("SECOND"));

        var failure = Assert.Single(outcomes, outcome => outcome != null);
        Assert.True(failure!.IsSerializationFailure);

        await using var check = Context();
        Assert.Equal(1, await check.Orders.CountAsync());
    }

    [Fact]
    public async Task UnitOfWork_Serializable_InsideAUnitAlreadyRunning_IsRefused()
    {
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            unit.ExecuteAsync(() => unit.ExecuteSerializableAsync(() => Task.CompletedTask)));
    }

    [Fact]
    public async Task UnitOfWork_Failure_RollsBackEveryContext()
    {
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var shop = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var audit = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        await Assert.ThrowsAsync<DbUpdateException>(() => unit.ExecuteAsync(async () =>
        {
            shop.Orders.Add(NewOrder("UOW-2"));
            await shop.SaveChangesAsync();
            audit.Lines.Add(new OrderLine { OrderReference = "no-such-order", Sku = "breaks the foreign key" });
        }));

        await using var check = Context();
        Assert.False(await check.Orders.AnyAsync());

        // The scope is still usable afterwards.
        await unit.ExecuteAsync(() =>
        {
            shop.Orders.Add(NewOrder("UOW-3"));
            return Task.CompletedTask;
        });
        Assert.Equal("UOW-3", (await check.Orders.SingleAsync()).Reference);
    }

    [Fact]
    public async Task UnitOfWork_WithRetryingTurnedOn_IsRefusedBeforeAnyWorkRuns()
    {
        await using var shop = new ShopDbContext(new DbContextOptionsBuilder<ShopDbContext>()
            .UseNpgsql(Database.ConnectionString, npgsql => npgsql.EnableRetryOnFailure()).Options);
        var unit = new UnitOfWork(shop);
        var ran = false;

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => unit.ExecuteAsync(() =>
        {
            ran = true;
            return Task.CompletedTask;
        }));

        Assert.Contains("cannot be retried", refused.Message);
        Assert.False(ran);
        Assert.False(unit.IsActive);
    }

    [Fact]
    public async Task UnitOfWork_WhoseCommitFails_ForgetsWhatItSaved()
    {
        await using var shop = Context();
        var unit = new UnitOfWork(shop);

        await Assert.ThrowsAnyAsync<Exception>(() => unit.ExecuteAsync(async () =>
        {
            shop.Orders.Add(NewOrder("UOW-5"));
            await shop.SaveChangesAsync();
            await shop.Database.CurrentTransaction!.RollbackAsync();
        }));

        Assert.Empty(shop.ChangeTracker.Entries());
        await using var check = Context();
        Assert.False(await check.Orders.AnyAsync(o => o.Reference == "UOW-5"));
    }

    [Fact]
    public async Task ReadOnlyContext_RefusesBulkWritesAndRawCommands()
    {
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var readOnly = scope.ServiceProvider.GetRequiredService<ReadOnlyShopDbContext>();

        await Assert.ThrowsAsync<NotSupportedException>(() => readOnly.Orders.ExecuteDeleteAsync());
        await Assert.ThrowsAsync<NotSupportedException>(
            () => readOnly.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.Quantity, 5)));
        await Assert.ThrowsAsync<NotSupportedException>(
            () => readOnly.Database.ExecuteSqlAsync($"DELETE FROM shop.\"order\""));
        Assert.Empty(await readOnly.Orders.ToListAsync());
    }
}

public class RotatedPasswordTests : PostgresTestBase
{
    [Fact]
    public async Task ServerRefusingThePassword_IsRecognisedAsStaleSettings()
    {
        var rotated = new NpgsqlConnectionStringBuilder(Database.ConnectionString)
        {
            Password = "not-the-password-any-more", Pooling = false,
        };
        await using var connection = new NpgsqlConnection(rotated.ConnectionString);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => connection.OpenAsync(TestContext.Current.CancellationToken));

        Assert.True(new RejectedCredentialsDetector().IndicatesStaleSettings(ex), ex.ToString());
    }
}
