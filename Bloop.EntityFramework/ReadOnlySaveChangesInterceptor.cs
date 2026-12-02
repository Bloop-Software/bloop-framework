using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Data.Common;

namespace Bloop.EntityFramework;

public sealed class ReadOnlySaveChangesInterceptor : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData, InterceptionResult<int> result)
    {
        ReadOnlyGuard.ThrowIfReadOnly(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        ReadOnlyGuard.ThrowIfReadOnly(eventData.Context);
        return ValueTask.FromResult(result);
    }
}

// SaveChanges is not the only way to write: bulk updates, bulk deletes and raw commands
// bypass the change tracker, so they are refused here.
public sealed class ReadOnlyCommandInterceptor : DbCommandInterceptor
{
    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        ReadOnlyGuard.ThrowIfReadOnly(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        ReadOnlyGuard.ThrowIfReadOnly(eventData.Context);
        return ValueTask.FromResult(result);
    }
}

internal static class ReadOnlyGuard
{
    public static void ThrowIfReadOnly(object? context)
    {
        if (context is IReadOnlyDbContext)
            throw new NotSupportedException("This is a read-only context.");
    }
}
