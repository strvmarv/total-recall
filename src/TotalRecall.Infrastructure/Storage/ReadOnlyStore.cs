// src/TotalRecall.Infrastructure/Storage/ReadOnlyStore.cs
//
// Opens the store of the configured storage mode for a caller that only reads and
// has to say why when it can't. A new storage mode is an IReadOnlyStoreOpener and
// an entry in Open.
//
// ServerComposition opens the same stores, together with the migrations, the
// embedder and the importers. That opening belongs in this project too; once it is
// here, the two can be merged.

using System;
using Microsoft.FSharp.Core;
using TotalRecall.Core;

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

    internal ReadOnlyStore(IStore? store = null, string? failure = null, IDisposable? connection = null)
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
        IReadOnlyStoreOpener opener = SyncSetup.effectiveMode(
            storage?.Mode ?? FSharpOption<string>.None, storage?.ConnectionString ?? FSharpOption<string>.None) switch
        {
            "postgres" => new PostgresReadOnlyStoreOpener(storage?.ConnectionString?.Value ?? ""),
            // local, git and cortex all keep their memories in the SQLite file, and the server opens it for any other value
            _ => new SqliteReadOnlyStoreOpener(dbPath),
        };
        return opener.Open();
    }
}

/// <summary>Opens one kind of database for reading.</summary>
internal interface IReadOnlyStoreOpener
{
    /// <summary>Never throws for a store that can't be opened; the cause goes to stderr.</summary>
    ReadOnlyStore Open();
}
