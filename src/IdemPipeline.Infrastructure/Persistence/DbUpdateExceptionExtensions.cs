using Npgsql;

namespace IdemPipeline.Infrastructure.Persistence;

public static class DbUpdateExceptionExtensions
{
    /// <summary>True when PostgreSQL rejected the write with 23505 unique_violation.</summary>
    public static bool IsUniqueViolation(this Exception exception) =>
        HasSqlState(exception, PostgresErrorCodes.UniqueViolation);

    /// <summary>True when PostgreSQL gave up waiting for a lock: 55P03 lock_not_available (lock_timeout).</summary>
    public static bool IsLockTimeout(this Exception exception) =>
        HasSqlState(exception, PostgresErrorCodes.LockNotAvailable);

    // EF's execution strategy can wrap the DbUpdateException (for example in an InvalidOperationException
    // "likely due to a transient failure"), so look through the whole inner-exception chain.
    private static bool HasSqlState(Exception exception, string sqlState)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is PostgresException pg && pg.SqlState == sqlState)
            {
                return true;
            }
        }

        return false;
    }
}
