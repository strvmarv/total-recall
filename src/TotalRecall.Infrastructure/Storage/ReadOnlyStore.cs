// src/TotalRecall.Infrastructure/Storage/ReadOnlyStore.cs
//
// Opens the store of the configured storage mode for a caller that only reads and
// has to say why when it can't. A new storage mode is an entry in Open.
//
// ServerComposition opens the same stores, together with the migrations, the
// embedder and the importers. That opening belongs in this project too; once it is
// here, the two can be merged.

using System;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.FSharp.Core;
using Npgsql;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.GitSync;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Storage;

/// <summary>
/// A store to read from, or the reason there is none. Neither means that there is nothing to read, which is not a
/// failure. <see cref="Failure"/> is one of this class's fixed texts, never an error message: one can hold a
/// connection string.
/// </summary>
public sealed class ReadOnlyStore : IDisposable
{
    public const string NotMigrated = "the database has not been migrated to this version yet";
    public const string Unreadable = "the database is locked or can't be read";
    public const string Unreachable = "the database server can't be reached or refused the connection";
    /// <summary>Not worth a second try, and some servers lock out a client that repeats it.</summary>
    public const string LoginRefused = "the database server refused the login";
    public const string BadConnectionString = "the Postgres connection string is missing or not valid";

    private readonly IDisposable? _connection;

    private ReadOnlyStore(IStore? store = null, string? failure = null, IDisposable? connection = null)
    {
        Store = store;
        Failure = failure;
        _connection = connection;
    }

    public IStore? Store { get; }

    public string? Failure { get; }

    public void Dispose() => _connection?.Dispose();

    /// <summary>Never throws for a store that can't be opened; the cause goes to stderr.</summary>
    public static ReadOnlyStore Open(Core.Config.TotalRecallConfig config, string dbPath)
    {
        ArgumentNullException.ThrowIfNull(config);

        var storage = FSharpOption<Core.Config.StorageConfig>.get_IsSome(config.Storage) ? config.Storage.Value : null;
        return SyncSetup.effectiveMode(
            storage?.Mode ?? FSharpOption<string>.None, storage?.ConnectionString ?? FSharpOption<string>.None) switch
        {
            "postgres" => OpenPostgres(storage?.ConnectionString?.Value ?? ""),
            // local, git and cortex all keep their memories in the SQLite file, and the server opens it for any other value
            _ => OpenSqlite(dbPath),
        };
    }

    private static ReadOnlyStore OpenSqlite(string dbPath)
    {
        // the driver's default wait for a lock is too long for a caller that has to report it
        var open = ReadOnlyDatabase.Open(dbPath, timeoutSeconds: 1);
        if (open.Unknown is not null)
        {
            Console.Error.WriteLine($"[total-recall] the database was not opened: {open.Unknown}");
            return new ReadOnlyStore(failure: Unreadable);
        }
        if (open.Connection is not { } connection)
            return new ReadOnlyStore(); // no database yet

        ReadOnlyStore none;
        try
        {
            if (Scalar(connection, "SELECT count(*) FROM sqlite_master") == 0)
                none = new ReadOnlyStore(); // the server has not filled the file yet
            else if (!IsMigrated(connection))
                none = new ReadOnlyStore(failure: NotMigrated);
            else
                return new ReadOnlyStore(new SqliteStore(connection), connection: connection);
        }
        catch (SqliteException ex)
        {
            ExceptionLogger.LogChain("[total-recall] the database could not be read", ex);
            none = new ReadOnlyStore(failure: Unreadable);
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

    private static ReadOnlyStore OpenPostgres(string connectionString)
    {
        const int openSeconds = 2;
        NpgsqlDataSource? dataSource = null;
        var failure = BadConnectionString;
        try
        {
            PostgresConnectionString.EnsureParses(connectionString);
            // The limits replace those in the string, so that a caller with little time can still report the failure.
            dataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connectionString)
            {
                Timeout = openSeconds,
                CommandTimeout = 1,
                CancellationTimeout = -1, // don't wait for the server to confirm that it gave up a command
                Pooling = true, // the store opens a connection for every read
            });

            failure = Unreachable;
            // Npgsql's own limit counts for each host in the string and may not end a name lookup
            if (Task.Run(() => IsMigrated(dataSource)).WaitAsync(TimeSpan.FromSeconds(openSeconds)).GetAwaiter().GetResult())
            {
                // the owner is only written, never read: session_start lists the entries of every owner too
                return new ReadOnlyStore(new PostgresStore(dataSource, ownerId: "local"), connection: dataSource);
            }
            failure = NotMigrated;
        }
        catch (Exception ex)
        {
            ExceptionLogger.LogChain("[total-recall] the Postgres database could not be opened", ex);
            if (ex is PostgresException { SqlState: PostgresErrorCodes.InvalidPassword or PostgresErrorCodes.InvalidAuthorizationSpecification })
                failure = LoginRefused;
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
