using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bloop.EntityFramework;

// One atomic piece of work across every writable context in the scope. Everything done
// inside commits together or not at all.
public interface IUnitOfWork
{
    bool IsActive { get; }

    Task<T> ExecuteAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken = default);

    Task ExecuteAsync(Func<Task> work, CancellationToken cancellationToken = default);
}

public sealed class UnitOfWorkContext(DbContext context)
{
    public DbContext Context { get; } = context;
}

// The contexts must share one database connection; the first one begins the transaction
// and the rest enlist in it. A call made while a unit is already running joins that unit,
// so an operation can be used on its own or as a step of a larger one. Whatever the work
// leaves unsaved is saved before the commit.
public sealed class UnitOfWork : IUnitOfWork
{
    private readonly DbContext[] _contexts;
    private bool _isActive;

    public UnitOfWork(IEnumerable<UnitOfWorkContext> contexts) : this(contexts.Select(c => c.Context).ToArray())
    {
    }

    public UnitOfWork(params DbContext[] contexts)
    {
        if (contexts.Length == 0)
            throw new ArgumentException("A unit of work needs at least one context", nameof(contexts));

        _contexts = contexts;
    }

    public bool IsActive => _isActive;

    public Task ExecuteAsync(Func<Task> work, CancellationToken cancellationToken = default) =>
        ExecuteAsync(async () =>
        {
            await work();
            return true;
        }, cancellationToken);

    public async Task<T> ExecuteAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken = default)
    {
        if (_isActive)
            return await work();

        _isActive = true;
        try
        {
            // The in-memory provider used by unit tests has no transactions.
            if (!_contexts[0].Database.IsRelational())
                return await RunAndSaveAsync(work, cancellationToken);

            // Inside the provider's execution strategy, so a deployment that turns on
            // retrying runs the whole unit again, the work included, rather than refusing
            // a transaction it began itself.
            return await _contexts[0].Database.CreateExecutionStrategy().ExecuteAsync(
                async ct =>
                {
                    await using var transaction = await _contexts[0].Database.BeginTransactionAsync(ct);
                    try
                    {
                        foreach (var context in _contexts.Skip(1))
                            await context.Database.UseTransactionAsync(transaction.GetDbTransaction(), ct);

                        var result = await RunAndSaveAsync(work, ct);
                        await transaction.CommitAsync(ct);
                        return result;
                    }
                    finally
                    {
                        foreach (var context in _contexts.Skip(1))
                            await context.Database.UseTransactionAsync(null, CancellationToken.None);
                    }
                },
                cancellationToken);
        }
        finally
        {
            _isActive = false;
        }
    }

    private async Task<T> RunAndSaveAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        try
        {
            var result = await work();

            foreach (var context in _contexts)
                await context.SaveChangesAsync(cancellationToken);

            return result;
        }
        catch
        {
            // Entities from the failed work must not be picked up by a later save in the
            // same scope, such as one that records the failure.
            foreach (var context in _contexts)
                context.ChangeTracker.Clear();

            throw;
        }
    }
}

public static class UnitOfWorkExtensions
{
    extension(IServiceCollection services)
    {
        // Adds a writable context to the scope's unit of work. The order of registration
        // decides which context begins the transaction.
        public IServiceCollection AddUnitOfWorkContext<TContext>() where TContext : DbContext
        {
            if (!services.Any(d => d.ServiceType == typeof(IUnitOfWork)))
                services.AddScoped<IUnitOfWork, UnitOfWork>();

            services.AddScoped(provider => new UnitOfWorkContext(provider.GetRequiredService<TContext>()));
            return services;
        }
    }
}
