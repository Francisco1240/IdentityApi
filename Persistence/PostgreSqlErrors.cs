using Npgsql;

namespace Persistence;

internal static class PostgreSqlErrors
{
    internal static bool IsUnavailable(Exception error)
    {
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is NpgsqlException { IsTransient: true })
                return true;
        }
        return false;
    }
}
