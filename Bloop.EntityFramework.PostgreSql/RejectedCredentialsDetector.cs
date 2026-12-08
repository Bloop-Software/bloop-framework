using Bloop.Hosting;
using Npgsql;

namespace Bloop.EntityFramework.PostgreSql;

// PostgreSQL refusing the user or password the process started with. Where the password
// is rotated on a schedule, that is what a process started before the rotation sees.
public sealed class RejectedCredentialsDetector : IStaleSettingsDetector
{
    public bool IndicatesStaleSettings(Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is PostgresException
                {
                    SqlState: PostgresErrorCodes.InvalidPassword or PostgresErrorCodes.InvalidAuthorizationSpecification
                })
                return true;
        }

        return false;
    }
}
