// src/TotalRecall.Infrastructure/Storage/PostgresReadOnlyStoreOpener.cs

using System;
using System.Threading.Tasks;
using Npgsql;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Diagnostics;

namespace TotalRecall.Infrastructure.Storage;

/// <summary>Opens the Postgres store without migrating it, and gives up early on a server that doesn't answer.</summary>
internal sealed class PostgresReadOnlyStoreOpener(string connectionString) : IReadOnlyStoreOpener
{
    private const int OpenSeconds = 2;

    public ReadOnlyStore Open()
    {
        NpgsqlDataSource? dataSource = null;
        var failure = ReadOnlyStore.BadConnectionString;
        try
        {
            PostgresConnectionString.EnsureParses(connectionString);
            // The limits replace those in the string, so that a caller with little time can still report the failure.
            dataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connectionString)
            {
                Timeout = OpenSeconds,
                CommandTimeout = 1,
                CancellationTimeout = -1, // don't wait for the server to confirm that it gave up a command
                Pooling = true, // the store opens a connection for every read
            });

            failure = ReadOnlyStore.Unreachable;
            // Npgsql's own limit counts for each host in the string and may not end a name lookup
            if (Task.Run(() => IsMigrated(dataSource)).WaitAsync(TimeSpan.FromSeconds(OpenSeconds)).GetAwaiter().GetResult())
            {
                // the owner is only written, never read: session_start lists the entries of every owner too
                return new ReadOnlyStore(new PostgresStore(dataSource, ownerId: "local"), connection: dataSource);
            }
            failure = ReadOnlyStore.NotMigrated;
        }
        catch (Exception ex)
        {
            ExceptionLogger.LogChain("[total-recall] the Postgres database could not be opened", ex);
            if (ex is PostgresException { SqlState: PostgresErrorCodes.InvalidPassword or PostgresErrorCodes.InvalidAuthorizationSpecification })
                failure = ReadOnlyStore.LoginRefused;
        }
        dataSource?.Dispose();
        return new ReadOnlyStore(failure: failure);
    }

    /// <summary>False also for a database that the server has never set up.</summary>
    private static bool IsMigrated(NpgsqlDataSource dataSource)
    {
        using var cmd = dataSource.CreateCommand("SELECT MAX(version) FROM _schema_version");
        try
        {
            return cmd.ExecuteScalar() is int version && version >= PostgresMigrationRunner.SchemaVersion;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return false;
        }
    }
}
