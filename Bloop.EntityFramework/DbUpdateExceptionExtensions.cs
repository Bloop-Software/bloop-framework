using Microsoft.EntityFrameworkCore;
using System.Data.Common;

namespace Bloop.EntityFramework;

public static class DbUpdateExceptionExtensions
{
    private const string UniqueViolationState = "23505";
    private const string SerializationFailureState = "40001";

    extension(DbUpdateException exception)
    {
        // Another request inserted the same key first. SQLSTATE 23505 is the standard code
        // for it, so this holds for any provider that reports one.
        public bool IsUniqueViolation => exception.InnerException is DbException { SqlState: UniqueViolationState };
    }

    extension(Exception exception)
    {
        // The database gave up one of the serializable transactions that could not all
        // stand (IUnitOfWork.ExecuteSerializableAsync). A save reports it wrapped and a
        // commit bare.
        public bool IsSerializationFailure
        {
            get
            {
                for (var at = exception; at != null; at = at.InnerException)
                {
                    if (at is DbException { SqlState: SerializationFailureState })
                        return true;
                }

                return false;
            }
        }
    }
}
