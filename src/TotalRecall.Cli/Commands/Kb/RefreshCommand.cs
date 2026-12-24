// src/TotalRecall.Cli/Commands/Kb/RefreshCommand.cs
//
// Plan 5 Task 5.7 — `total-recall kb refresh <collection_id>`.
// Reads the collection's metadata.source_path and hands it to CollectionRefresher, which replaces the collection
// only when the new copy is whole; otherwise the command says why and exits 1.

using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using TotalRecall.Cli.Internal;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Ingestion;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Cli.Commands.Kb;

public sealed class RefreshCommand : ICliCommand
{
    private readonly IStore? _store;
    private readonly IVectorSearch? _vec;
    private readonly IFileIngester? _ingester;
    private readonly TextWriter? _out;

    public RefreshCommand() { }

    // Test/composition seam. The IEmbedder dependency stays inside the
    // injected IFileIngester — test fakes can return canned results.
    public RefreshCommand(
        IStore store,
        IVectorSearch vec,
        IFileIngester ingester,
        TextWriter output)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _vec = vec ?? throw new ArgumentNullException(nameof(vec));
        _ingester = ingester ?? throw new ArgumentNullException(nameof(ingester));
        _out = output ?? throw new ArgumentNullException(nameof(output));
    }

    public string Name => "refresh";
    public string? Group => "kb";
    public string Description => "Re-ingest a knowledge base collection from its source path";

    public Task<int> RunAsync(string[] args) => Task.FromResult(Execute(args));

    private int Execute(string[] args)
    {
        string? collectionId = null;
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a.StartsWith('-'))
            {
                Console.Error.WriteLine($"kb refresh: unknown argument '{a}'");
                PrintUsage(Console.Error);
                return 2;
            }
            if (collectionId is not null)
            {
                Console.Error.WriteLine($"kb refresh: unexpected positional '{a}'");
                PrintUsage(Console.Error);
                return 2;
            }
            collectionId = a;
        }

        if (string.IsNullOrEmpty(collectionId))
        {
            Console.Error.WriteLine("kb refresh: <collection_id> is required");
            PrintUsage(Console.Error);
            return 2;
        }

        IStore store;
        IVectorSearch vec;
        IFileIngester ingester;
        MsSqliteConnection? owned = null;
        try
        {
            if (_store is not null && _vec is not null && _ingester is not null)
            {
                store = _store;
                vec = _vec;
                ingester = _ingester;
            }
            else
            {
                // Production wiring: open connection, build store + vec,
                // construct a FileIngester (which requires a HierarchicalIndex
                // and IngestValidator, both of which take store/vec/embedder/conn).
                var dbPath = ConfigLoader.GetDbPath();
                owned = SqliteConnection.Open(dbPath);
                MigrationRunner.RunMigrations(owned);
                store = new SqliteStore(owned);
                vec = new VectorSearch(owned);
                var embedder = EmbedderFactory.CreateProduction();
                var index = new HierarchicalIndex(store, embedder, vec);
                var validator = new IngestValidator(embedder, vec, store);
                ingester = new FileIngester(index, validator);
            }
        }
        catch (Exception ex)
        {
            ExceptionLogger.LogChain("kb refresh: failed to open db", ex);
            return 1;
        }

        try
        {
            var entry = store.Get(Tier.Cold, ContentType.Knowledge, collectionId);
            if (entry is null)
            {
                Console.Error.WriteLine($"kb refresh: collection {collectionId} not found");
                return 1;
            }

            var sourcePath = ExtractSourcePath(entry.MetadataJson);
            if (string.IsNullOrEmpty(sourcePath))
            {
                Console.Error.WriteLine("kb refresh: Collection has no source_path in metadata; cannot refresh");
                return 1;
            }

            // Blank means the default scope.
            var scope = string.IsNullOrWhiteSpace(entry.Scope) ? null : entry.Scope;

            var refresh = CollectionRefresher.Refresh(store, vec, ingester, collectionId, sourcePath, scope);
            if (refresh.Error is not null)
            {
                Console.Error.WriteLine($"kb refresh: the collection was left as it was: {refresh.Error}");
                return 1;
            }

            WriteOut($"refreshed {collectionId}: {refresh.Files} files, {refresh.Chunks} chunks");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"kb refresh: failed: {ex.Message}");
            return 1;
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private static string? ExtractSourcePath(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!doc.RootElement.TryGetProperty("source_path", out var prop)) return null;
            return prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    private void WriteOut(string line)
    {
        if (_out is not null) _out.WriteLine(line);
        else Console.Out.WriteLine(line);
    }

    private static void PrintUsage(TextWriter w)
    {
        w.WriteLine("Usage: total-recall kb refresh <collection_id>");
    }
}
