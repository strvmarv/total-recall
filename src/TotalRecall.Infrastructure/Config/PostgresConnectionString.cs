using System;
using Npgsql;

namespace TotalRecall.Infrastructure.Config;

/// <summary>Checks a Postgres connection string without ever repeating it.</summary>
public static class PostgresConnectionString
{
    /// <summary>
    /// Throws a fixed-message <see cref="ArgumentException"/> when Npgsql rejects the string. Npgsql's own
    /// message quotes the unsupported keyword, and for a pasted <c>postgresql://user:password@host</c> address
    /// that "keyword" holds the password. So there is no inner exception either.
    /// </summary>
    public static void EnsureParses(string connectionString)
    {
        if (TryParse(connectionString) is null)
            throw new ArgumentException(
                "storage.connection_string is not a valid Postgres connection string. "
                + "Use the key=value form, for example Host=localhost;Database=total_recall;Username=me;Password=...");
    }

    internal static NpgsqlConnectionStringBuilder? TryParse(string connectionString)
    {
        try
        {
            return new NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (Exception)
        {
            // Every parse failure is the same answer: the message is never passed on.
            return null;
        }
    }
}
