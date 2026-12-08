using Microsoft.EntityFrameworkCore;
using System.Data.Common;

namespace Bloop.EntityFramework;

public static class DbUpdateExceptionExtensions
{
    private const string UniqueViolationState = "23505";

    extension(DbUpdateException exception)
    {
        // Another request inserted the same key first. SQLSTATE 23505 is the standard code
        // for it, so this holds for any provider that reports one.
        public bool IsUniqueViolation => exception.InnerException is DbException { SqlState: UniqueViolationState };
    }
}
