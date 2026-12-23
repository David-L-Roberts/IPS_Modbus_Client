using Ips.Modbus.Client.Core.Persistence;
using Npgsql;

namespace Ips.Modbus.Client.Persistence;

/// <summary>
/// 3-way database error classifier relying solely on <see cref="NpgsqlException.IsTransient"/>
/// and <see cref="PostgresException.SqlState"/> (spec §6.5).
/// </summary>
public static class DbErrorClassifier
{
    public static DbErrorClassification Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var (pgEx, npgsqlEx) = FindDatabaseException(exception);

        // Check PostgresException before NpgsqlException because PostgresException inherits NpgsqlException.
        if (pgEx is not null)
        {
            var sqlState = pgEx.SqlState ?? string.Empty;
            var reason = pgEx.Message;

            if (sqlState is "53100" or "53200")
            {
                return new DbErrorClassification(
                    DbErrorCategory.Transient,
                    sqlState,
                    IsResourcePressure: true,
                    reason);
            }

            if (IsTransientSqlState(sqlState) || pgEx.IsTransient)
            {
                return new DbErrorClassification(
                    DbErrorCategory.Transient,
                    sqlState,
                    IsResourcePressure: false,
                    reason);
            }

            if (IsPermanentFatalSqlState(sqlState))
            {
                return new DbErrorClassification(
                    DbErrorCategory.PermanentFatal,
                    sqlState,
                    IsResourcePressure: false,
                    reason);
            }

            if (IsPermanentDataSqlState(sqlState))
            {
                return new DbErrorClassification(
                    DbErrorCategory.PermanentData,
                    sqlState,
                    IsResourcePressure: false,
                    reason);
            }

            return new DbErrorClassification(
                DbErrorCategory.PermanentFatal,
                sqlState,
                IsResourcePressure: false,
                reason);
        }

        if (npgsqlEx is not null)
        {
            var category = npgsqlEx.IsTransient
                ? DbErrorCategory.Transient
                : DbErrorCategory.PermanentFatal;
            return new DbErrorClassification(category, SqlState: null, IsResourcePressure: false, npgsqlEx.Message);
        }

        return new DbErrorClassification(
            DbErrorCategory.PermanentFatal,
            SqlState: null,
            IsResourcePressure: false,
            exception.Message);
    }

    private static bool IsTransientSqlState(string sqlState) =>
        sqlState.StartsWith("08", StringComparison.Ordinal)
        || sqlState is "57P01" or "57P02" or "57P03"
            or "53000" or "53300" or "53400"
            or "40001" or "40P01"
            or "55P03";

    private static bool IsPermanentDataSqlState(string sqlState) =>
        sqlState.StartsWith("22", StringComparison.Ordinal)
        || sqlState.StartsWith("23", StringComparison.Ordinal);

    private static bool IsPermanentFatalSqlState(string sqlState) =>
        sqlState.StartsWith("28", StringComparison.Ordinal)
        || sqlState is "3D000" or "42501" or "42P01";

    private static (PostgresException? PgException, NpgsqlException? NpgsqlException) FindDatabaseException(Exception root)
    {
        var queue = new Queue<Exception>();
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        queue.Enqueue(root);

        NpgsqlException? firstNpgsql = null;

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!visited.Add(current))
            {
                continue;
            }

            if (current is PostgresException pg)
            {
                return (pg, pg);
            }

            if (current is NpgsqlException npgsql && firstNpgsql is null)
            {
                firstNpgsql = npgsql;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (inner is not null)
                    {
                        queue.Enqueue(inner);
                    }
                }
            }
            else if (current.InnerException is not null)
            {
                queue.Enqueue(current.InnerException);
            }
        }

        return (null, firstNpgsql);
    }
}
