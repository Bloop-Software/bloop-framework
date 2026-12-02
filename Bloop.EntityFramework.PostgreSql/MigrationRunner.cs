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

            // Two processes starting together must not both apply the same migration. The
            // lock is held until this transaction ends and there is no way to ask for it
            // through LINQ.
            var lockName = $"bloop-migrations:{initializer.Schema}";
            await context.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock(hashtext({lockName}))", cancellationToken);

            await using var history = MigrationHistory.For(context, initializer.Schema, transaction);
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

            await transaction.CommitAsync(cancellationToken);
            return count;
        });
    }
}

internal sealed class AppliedMigration
{
    public string MigrationId { get; set; } = null!;

    public DateTime AppliedAt { get; set; }
}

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
    }

    // The table lives in a different schema for each initializer, so each schema needs
    // its own cached model.
    private sealed class SchemaModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) =>
            (context.GetType(), ((MigrationHistory)context)._schema, designTime);
    }
}
