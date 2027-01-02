using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Bloop.EntityFramework.PostgreSql;

// Read-only view of the database's own catalog, queried with LINQ on the caller's
// connection and inside the caller's transaction.
internal sealed class PgCatalog : DbContext
{
    private PgCatalog(DbContextOptions<PgCatalog> options) : base(options)
    {
    }

    public DbSet<CatalogTable> Tables => Set<CatalogTable>();

    public DbSet<CatalogColumn> Columns => Set<CatalogColumn>();

    public DbSet<CatalogConstraint> Constraints => Set<CatalogConstraint>();

    public DbSet<CatalogIndex> Indexes => Set<CatalogIndex>();

    public DbSet<CatalogKeyColumn> KeyColumns => Set<CatalogKeyColumn>();

    public DbSet<CatalogExtension> Extensions => Set<CatalogExtension>();

    public DbSet<CatalogRole> Roles => Set<CatalogRole>();

    public static async Task<PgCatalog> ForAsync(DbContext context, CancellationToken cancellationToken)
    {
        var catalog = new PgCatalog(new DbContextOptionsBuilder<PgCatalog>()
            .UseNpgsql(context.Database.GetDbConnection())
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .Options);

        var transaction = context.Database.CurrentTransaction;
        if (transaction != null)
            await catalog.Database.UseTransactionAsync(transaction.GetDbTransaction(), cancellationToken);

        return catalog;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CatalogTable>(entity =>
        {
            entity.HasNoKey().ToView("tables", "information_schema");
            entity.Property(e => e.Schema).HasColumnName("table_schema");
            entity.Property(e => e.Name).HasColumnName("table_name");
        });

        modelBuilder.Entity<CatalogColumn>(entity =>
        {
            entity.HasNoKey().ToView("columns", "information_schema");
            entity.Property(e => e.Schema).HasColumnName("table_schema");
            entity.Property(e => e.Table).HasColumnName("table_name");
            entity.Property(e => e.Name).HasColumnName("column_name");
        });

        modelBuilder.Entity<CatalogConstraint>(entity =>
        {
            entity.HasNoKey().ToView("table_constraints", "information_schema");
            entity.Property(e => e.Schema).HasColumnName("table_schema");
            entity.Property(e => e.Table).HasColumnName("table_name");
            entity.Property(e => e.Name).HasColumnName("constraint_name");
            entity.Property(e => e.Type).HasColumnName("constraint_type");
        });

        modelBuilder.Entity<CatalogKeyColumn>(entity =>
        {
            entity.HasNoKey().ToView("key_column_usage", "information_schema");
            entity.Property(e => e.Schema).HasColumnName("table_schema");
            entity.Property(e => e.Table).HasColumnName("table_name");
            entity.Property(e => e.Constraint).HasColumnName("constraint_name");
            entity.Property(e => e.Column).HasColumnName("column_name");
            entity.Property(e => e.Position).HasColumnName("ordinal_position");
        });

        modelBuilder.Entity<CatalogIndex>(entity =>
        {
            entity.HasNoKey().ToView("pg_indexes", "pg_catalog");
            entity.Property(e => e.Schema).HasColumnName("schemaname");
            entity.Property(e => e.Name).HasColumnName("indexname");
        });

        modelBuilder.Entity<CatalogExtension>(entity =>
        {
            entity.HasNoKey().ToView("pg_extension", "pg_catalog");
            entity.Property(e => e.Name).HasColumnName("extname");
        });

        modelBuilder.Entity<CatalogRole>(entity =>
        {
            entity.HasNoKey().ToView("pg_roles", "pg_catalog");
            entity.Property(e => e.Name).HasColumnName("rolname");
        });
    }
}

internal sealed class CatalogTable
{
    public string Schema { get; set; } = null!;

    public string Name { get; set; } = null!;
}

internal sealed class CatalogColumn
{
    public string Schema { get; set; } = null!;

    public string Table { get; set; } = null!;

    public string Name { get; set; } = null!;
}

internal sealed class CatalogConstraint
{
    public const string PrimaryKey = "PRIMARY KEY";

    public const string ForeignKey = "FOREIGN KEY";

    public string Schema { get; set; } = null!;

    public string Table { get; set; } = null!;

    public string Name { get; set; } = null!;

    public string Type { get; set; } = null!;
}

internal sealed class CatalogKeyColumn
{
    public string Schema { get; set; } = null!;

    public string Table { get; set; } = null!;

    public string Constraint { get; set; } = null!;

    public string Column { get; set; } = null!;

    public int Position { get; set; }
}

internal sealed class CatalogIndex
{
    public string Schema { get; set; } = null!;

    public string Name { get; set; } = null!;
}

internal sealed class CatalogExtension
{
    public string Name { get; set; } = null!;
}

internal sealed class CatalogRole
{
    public string Name { get; set; } = null!;
}
