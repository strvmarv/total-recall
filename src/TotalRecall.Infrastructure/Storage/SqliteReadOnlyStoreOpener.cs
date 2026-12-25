// src/TotalRecall.Infrastructure/Storage/SqliteReadOnlyStoreOpener.cs

using System;
using Microsoft.Data.Sqlite;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.GitSync;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Storage;

/// <summary>Opens the SQLite file without changing it. A file that isn't there or is still empty holds nothing to read.</summary>
internal sealed class SqliteReadOnlyStoreOpener(string dbPath) : IReadOnlyStoreOpener
{
    public ReadOnlyStore Open()
    {
        // the driver's default wait for a lock is too long for a caller that has to report it
        var open = ReadOnlyDatabase.Open(dbPath, timeoutSeconds: 1);
        if (open.Unknown is not null)
        {
            Console.Error.WriteLine($"[total-recall] the database was not opened: {open.Unknown}");
            return new ReadOnlyStore(failure: ReadOnlyStore.Unreadable);
        }
        if (open.Connection is not { } connection)
            return new ReadOnlyStore(); // no database yet

        ReadOnlyStore none;
        try
        {
            if (Scalar(connection, "SELECT count(*) FROM sqlite_master") == 0)
                none = new ReadOnlyStore(); // the server has not filled the file yet
            else if (!IsMigrated(connection))
                none = new ReadOnlyStore(failure: ReadOnlyStore.NotMigrated);
            else
                return new ReadOnlyStore(new SqliteStore(connection), connection: connection);
        }
        catch (SqliteException ex)
        {
            ExceptionLogger.LogChain("[total-recall] the database could not be read", ex);
            none = new ReadOnlyStore(failure: ReadOnlyStore.Unreadable);
        }
        connection.Dispose();
        return none;
    }

    /// <summary>
    /// The schema is current and no pin waits in the old <c>pinned_*</c> tables, which are emptied by the first
    /// <c>session_start</c> and not by the schema migrations (<see cref="TierV2DataMigration"/>).
    /// </summary>
    private static bool IsMigrated(MsSqliteConnection connection)
    {
        if (!TableExists(connection, "_schema_version")
            || Scalar(connection, "SELECT COALESCE(MAX(version), 0) FROM _schema_version") < MigrationRunner.LatestVersion)
            return false;

        foreach (var table in MigrationRunner.PinnedContentTables)
        {
            if (TableExists(connection, table) && Scalar(connection, $"SELECT count(*) FROM {table}") > 0)
                return false;
        }
        return true;
    }

    private static bool TableExists(MsSqliteConnection connection, string table) =>
        Scalar(connection, $"SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '{table}'") > 0;

    private static long Scalar(MsSqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() is long value ? value : 0;
    }
}
