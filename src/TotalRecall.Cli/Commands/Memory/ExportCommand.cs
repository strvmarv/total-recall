// src/TotalRecall.Cli/Commands/Memory/ExportCommand.cs
//
// Plan 5 Task 5.6 — `total-recall memory export [--tiers ...] [--types ...]
// [--out path] [--pretty]`.
// Default emits the envelope to stdout; --out writes it to
// a file. Each entry carries its originating (tier, content_type) so that
// `memory import` can restore rows to their original location.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using TotalRecall.Cli.Internal;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Storage;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Cli.Commands.Memory;

public sealed class ExportCommand : ICliCommand
{
    private readonly IStore? _store;
    private readonly TextWriter? _out;

    public ExportCommand() { }

    // Test/composition seam: inject a store and a writer to capture JSON
    // without touching real SQLite or the filesystem.
    public ExportCommand(IStore store, TextWriter output)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _out = output ?? throw new ArgumentNullException(nameof(output));
    }

    public string Name => "export";
    public string? Group => "memory";
    public string Description => "Export memory/knowledge entries as JSON";

    public Task<int> RunAsync(string[] args) => Task.FromResult(Execute(args));

    private int Execute(string[] args)
    {
        HashSet<Tier>? tierFilter = null;
        HashSet<ContentType>? typeFilter = null;
        string? outPath = null;
        bool pretty = false;

        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            switch (a)
            {
                case "--tiers":
                    if (i + 1 >= args.Length)
                    {
                        Console.Error.WriteLine("memory export: --tiers requires a value");
                        return 2;
                    }
                    tierFilter = new HashSet<Tier>();
                    foreach (var token in args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var t = TierNames.ParseTier(token);
                        if (t is null)
                        {
                            Console.Error.WriteLine($"memory export: invalid tier '{token}' (expected hot|warm|cold)");
                            return 2;
                        }
                        tierFilter.Add(t);
                    }
                    break;
                case "--types":
                    if (i + 1 >= args.Length)
                    {
                        Console.Error.WriteLine("memory export: --types requires a value");
                        return 2;
                    }
                    typeFilter = new HashSet<ContentType>();
                    foreach (var token in args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var c = TierNames.ParseContentType(token);
                        if (c is null)
                        {
                            Console.Error.WriteLine($"memory export: invalid content type '{token}' (expected memory|knowledge)");
                            return 2;
                        }
                        typeFilter.Add(c);
                    }
                    break;
                case "--out":
                    if (i + 1 >= args.Length)
                    {
                        Console.Error.WriteLine("memory export: --out requires a value");
                        return 2;
                    }
                    outPath = args[++i];
                    break;
                case "--pretty":
                    pretty = true;
                    break;
                default:
                    Console.Error.WriteLine($"memory export: unknown argument '{a}'");
                    PrintUsage(Console.Error);
                    return 2;
            }
        }

        IStore store;
        MsSqliteConnection? owned = null;
        try
        {
            if (_store is not null)
            {
                store = _store;
            }
            else
            {
                var dbPath = ConfigLoader.GetDbPath();
                owned = SqliteConnection.Open(dbPath);
                MigrationRunner.RunMigrations(owned);
                store = new SqliteStore(owned);
            }
        }
        catch (Exception ex)
        {
            ExceptionLogger.LogChain("memory export: failed to open db", ex);
            return 1;
        }

        try
        {
            // Every table is read from one snapshot, so a row another process moves
            // between tiers while we write is exported exactly once.
            using var snapshot = store.BeginReadSnapshot();

            if (outPath is not null)
            {
                var parent = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }
                int count;
                using (var file = new StreamWriter(outPath, false, new UTF8Encoding(false)))
                {
                    count = WriteEnvelope(file, store, tierFilter, typeFilter, pretty);
                }
                Console.Out.WriteLine($"exported {count} entries to {outPath}");
            }
            else
            {
                var output = _out ?? Console.Out;
                WriteEnvelope(output, store, tierFilter, typeFilter, pretty);
                output.WriteLine();
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"memory export: failed: {ex.Message}");
            return 1;
        }
        finally
        {
            owned?.Dispose();
        }
    }

    // Writes each entry as it is read; returns how many were written.
    private static int WriteEnvelope(
        TextWriter output, IStore store, HashSet<Tier>? tierFilter, HashSet<ContentType>? typeFilter, bool pretty)
    {
        var envelope = new EnvelopeWriter(output, pretty);
        envelope.Start(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        foreach (var pair in TierNames.AllTablePairs)
        {
            if (tierFilter is not null && !tierFilter.Contains(pair.Tier)) continue;
            if (typeFilter is not null && !typeFilter.Contains(pair.Type)) continue;
            foreach (var e in store.Enumerate(pair.Tier, pair.Type))
            {
                // Sticky is hot-only; carries a v2 pin across export/import.
                var sticky = pair.Tier.IsHot && store.IsSticky(pair.Type, e.Id);
                envelope.Write(pair.Tier, pair.Type, e, sticky);
            }
        }
        envelope.End();
        return envelope.Count;
    }

    private static void PrintUsage(TextWriter w)
    {
        w.WriteLine("Usage: total-recall memory export [--tiers hot,warm,cold] [--types memory,knowledge] [--out path] [--pretty]");
    }
}
