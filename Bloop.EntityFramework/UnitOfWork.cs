using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using System.Data;

namespace Bloop.EntityFramework;

// One atomic piece of work across every writable context in the scope. Everything done
// inside commits together or not at all.
public interface IUnitOfWork
{
    bool IsActive { get; }

    Task<T> ExecuteAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken = default);

    Task ExecuteAsync(Func<Task> work, CancellationToken cancellationToken = default);

    // For work that decides from rows it reads and does not write, such as a check over
    // a whole tree before one row of it changes. The database runs the unit as if no
    // other ran beside it: of two that would each have decided otherwise had it seen the
    // other's change, one fails, and that failure answers true to IsSerializationFailure.
    // What the work decides from has to be read inside the unit, through a context that
    // belongs to it. It must begin the unit, since one already running has its level set.
    Task ExecuteSerializableAsync(Func<Task> work, CancellationToken cancellationToken = default);

    // Runs the action once the running unit has committed, and not at all if it fails,
    // for what must only happen once the work is certain, such as telling another system.
    // An action that throws stops the ones after it and reaches the caller, though the
    // work stays committed, so one that must not fail the caller handles its own failures.
    void AfterCommit(Func<CancellationToken, Task> action);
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
    private readonly List<Func<CancellationToken, Task>> _afterCommit = [];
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

    public void AfterCommit(Func<CancellationToken, Task> action)
    {
        if (!_isActive)
            throw new InvalidOperationException("Only work inside a unit of work has a commit to wait for");

        _afterCommit.Add(action);
    }

    public Task ExecuteAsync(Func<Task> work, CancellationToken cancellationToken = default) =>
        ExecuteAsync(async () =>
        {
            await work();
            return true;
        }, cancellationToken);

    public Task<T> ExecuteAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken = default) =>
        ExecuteAsync(work, isolationLevel: null, cancellationToken);

    public Task ExecuteSerializableAsync(Func<Task> work, CancellationToken cancellationToken = default)
    {
        if (_isActive)
            throw new InvalidOperationException("Serializable work must begin its unit of work, and one is already running");

        return ExecuteAsync(
            async () =>
            {
                await work();
                return true;
            },
            IsolationLevel.Serializable,
            cancellationToken);
    }

    private async Task<T> ExecuteAsync<T>(Func<Task<T>> work, IsolationLevel? isolationLevel, CancellationToken cancellationToken)
    {
        if (_isActive)
            return await work();

        _isActive = true;
        T committed;
        try
        {
            committed = await RunInTransactionAsync(work, isolationLevel, cancellationToken);
        }
        catch
        {
            _afterCommit.Clear();
            throw;
        }
        finally
        {
            _isActive = false;
        }

        var actions = _afterCommit.ToList();
        _afterCommit.Clear();
        foreach (var action in actions)
            await action(cancellationToken);

        return committed;
    }

    private async Task<T> RunInTransactionAsync<T>(
        Func<Task<T>> work, IsolationLevel? isolationLevel, CancellationToken cancellationToken)
    {
        var database = _contexts[0].Database;

        // The in-memory provider used by unit tests has no transactions.
        if (!database.IsRelational())
            return await RunAndSaveAsync(work, cancellationToken);

        // Running the work again is not safe in general: it may change what it was given
        // or what it read before the unit began, and only the unit's own writes roll back.
        if (database.CreateExecutionStrategy().RetriesOnFailure)
        {
            throw new InvalidOperationException(
                "A unit of work cannot be retried on failure; turn off retrying for the contexts it uses");
        }

        await using var transaction = isolationLevel is { } level
            ? await database.BeginTransactionAsync(level, cancellationToken)
            : await database.BeginTransactionAsync(cancellationToken);
        try
        {
            foreach (var context in _contexts.Skip(1))
                await context.Database.UseTransactionAsync(transaction.GetDbTransaction(), cancellationToken);

            var result = await RunAndSaveAsync(work, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch
        {
            // A save the commit then lost has marked its entities as stored.
            ForgetTrackedEntities();
            throw;
        }
        finally
        {
            foreach (var context in _contexts.Skip(1))
                await context.Database.UseTransactionAsync(null, CancellationToken.None);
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
            ForgetTrackedEntities();
            throw;
        }
    }

    // Entities from failed work must not be picked up by a later save in the same scope,
    // such as one that records the failure.
    private void ForgetTrackedEntities()
    {
        foreach (var context in _contexts)
            context.ChangeTracker.Clear();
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
