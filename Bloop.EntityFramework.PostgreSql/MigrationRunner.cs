using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Bloop.EntityFramework.PostgreSql;

// Applies an initializer's migrations that have not yet been recorded for its schema.
public static class MigrationRunner
{
    internal const string HistoryTable = "_schema_migrations";

    public static async Task<int> RunAsync(
        DbContext context, IDatabaseInitializer initializer, ILogger logger, CancellationToken cancellationToken = default)
    {
        var strategy = context.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

            await using var history = MigrationHistory.For(context, initializer.Schema, transaction);

            // Two processes starting together must not both apply the same migration.
            await history.LockAsync(cancellationToken);
            await history.EnsureTableAsync(context, cancellationToken);

            var applied = (await history.Migrations.Select(m => m.MigrationId).ToListAsync(cancellationToken)).ToHashSet();
            var count = 0;

            foreach (var migration in initializer.Migrations)
            {
                if (applied.Contains(migration.Id))
                    continue;

                logger.LogInformation("Applying migration '{MigrationId}' to schema '{Schema}'",
                    migration.Id, initializer.Schema);

                await migration.Apply(context);
                history.Migrations.Add(new AppliedMigration { MigrationId = migration.Id });
                await history.SaveChangesAsync(cancellationToken);

                count++;
            }

            // A table is created as the model is when the step runs, so a column, index
            // or foreign key added to an entity later, without a step of its own, is in
            // every new database and in none that was upgraded. Tests only build new
            // ones. An upgraded one finds out here, before anything is kept.
            var missing = await context.FindMissingAsync(initializer.Schema, cancellationToken);
            if (missing.Count > 0)
                throw new SchemaMismatchException(initializer.Schema, missing);

            await transaction.CommitAsync(cancellationToken);
            return count;
        });
    }
}

public sealed class SchemaMismatchException(string schema, IReadOnlyList<string> missing)
    : Exception($"Schema '{schema}' lacks what its model declares after every migration ran: {string.Join("; ", missing)}")
{
    public string Schema { get; } = schema;

    public IReadOnlyList<string> Missing { get; } = missing;
}

internal sealed class AppliedMigration
{
    public string MigrationId { get; set; } = null!;

    public DateTime AppliedAt { get; set; }
}

internal sealed class AdvisoryLockResult;

internal sealed class MigrationHistory : DbContext
{
    private readonly string _schema;

    private MigrationHistory(DbContextOptions<MigrationHistory> options, string schema) : base(options)
    {
        _schema = schema;
    }

    public DbSet<AppliedMigration> Migrations => Set<AppliedMigration>();

    public static MigrationHistory For(DbContext context, string schema, IDbContextTransaction transaction)
    {
        var history = new MigrationHistory(
            new DbContextOptionsBuilder<MigrationHistory>()
                .UseNpgsql(context.Database.GetDbConnection())
                .ReplaceService<IModelCacheKeyFactory, SchemaModelCacheKeyFactory>()
                .Options,
            schema);

        history.Database.UseTransaction(transaction.GetDbTransaction());
        return history;
    }

    // The advisory lock is held until the surrounding transaction ends. The function
    // returns nothing, so the query only counts the single row it produces.
    public Task LockAsync(CancellationToken cancellationToken)
    {
        var key = BinaryPrimitives.ReadInt64BigEndian(
            SHA256.HashData(Encoding.UTF8.GetBytes($"bloop-migrations:{_schema}")));

        return AdvisoryLock(key).CountAsync(cancellationToken);
    }

    public IQueryable<AdvisoryLockResult> AdvisoryLock(long key) => FromExpression(() => AdvisoryLock(key));

    public async Task EnsureTableAsync(DbContext context, CancellationToken cancellationToken)
    {
        if (await context.TableExistsAsync(_schema, MigrationRunner.HistoryTable, cancellationToken))
            return;

        await ModelSchemaExtensions.ExecuteAsync(
            this,
            ModelSchemaExtensions.CreateOperations(this)
                .Where(o => o is EnsureSchemaOperation or CreateTableOperation)
                .ToList(),
            cancellationToken);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AppliedMigration>(entity =>
        {
            entity.ToTable(MigrationRunner.HistoryTable, _schema);
            entity.HasKey(e => e.MigrationId);
            entity.Property(e => e.MigrationId).HasColumnName("migration_id");
            entity.Property(e => e.AppliedAt).HasColumnName("applied_at").HasDefaultValueSql("now()");
        });

        modelBuilder.Entity<AdvisoryLockResult>().HasNoKey().ToTable((string?)null);
        modelBuilder
            .HasDbFunction(typeof(MigrationHistory).GetMethod(nameof(AdvisoryLock))!)
            .HasName("pg_advisory_xact_lock");
    }

    // The table lives in a different schema for each initializer, so each schema needs
    // its own cached model.
    private sealed class SchemaModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) =>
            (context.GetType(), ((MigrationHistory)context)._schema, designTime);
    }
}
