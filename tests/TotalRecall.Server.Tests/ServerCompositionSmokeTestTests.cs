// The composition root builds the background loader's smoke-test gate from the
// meta store, the build version and the backend, or none when no test is to run:
// sqlite and cortex keep one local record; Postgres `_meta` is shared across machines, so its record is per machine.

namespace TotalRecall.Server.Tests;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Eval;
using TotalRecall.Infrastructure.Storage;
using Xunit;

public sealed class ServerCompositionSmokeTestTests
{
    private sealed class DictMetaStore : IMetaStore
    {
        public readonly Dictionary<string, string> Values = new();
        public string? GetMeta(string key) => Values.TryGetValue(key, out var v) ? v : null;
        public void SetMeta(string key, string value) => Values[key] = value;
        public void DeleteMeta(string key) => Values.Remove(key);
        public bool DeleteMeta(string key, string value) =>
            ((ICollection<KeyValuePair<string, string>>)Values).Remove(KeyValuePair.Create(key, value));
    }

    private sealed class DescribedEmbedder(string provider, int dimensions) : IEmbedder
    {
        public int Calls { get; private set; }
        public EmbedderDescriptor Descriptor { get; } = new(provider, "m", "r", dimensions);

        public float[] Embed(string text)
        {
            Calls++;
            var v = new float[dimensions];
            Array.Fill(v, 0.1f);
            return v;
        }
    }

    private static readonly IEmbedder Local = new DescribedEmbedder("local", 384);

    private static BenchmarkResult Pass()
        => new(22, 19.0 / 22, 1.0, 1.0, 1.0, 5.0, Array.Empty<BenchmarkDetail>());

    [Fact]
    public void LocalBackend_UsesTheSingleSmokeTestVersionKey()
    {
        var meta = new DictMetaStore();
        var gate = ServerComposition.BuildSmokeTest(meta, "4.6.0", shared: false, Local, run: _ => Task.FromResult(Pass()));

        var result = gate!.RunIfNeeded();

        Assert.True(result!.Passed);
        Assert.Equal("4.6.0", meta.GetMeta("smoke_test_version"));
        Assert.Null(ServerComposition.BuildSmokeTest(meta, "4.6.0", shared: false, Local)); // recorded: not due again
    }

    [Fact]
    public void SharedBackend_KeepsTheRecordPerMachine()
    {
        var meta = new DictMetaStore();
        // Another machine already recorded this version in the shared database.
        meta.SetMeta("smoke_test_version:box-a", "4.6.0");
        meta.SetMeta("smoke_test_version", "4.6.0");
        var gate = ServerComposition.BuildSmokeTest(
            meta, "4.6.0", shared: true, Local, machineName: "box-b", run: _ => Task.FromResult(Pass()));

        var result = gate!.RunIfNeeded();

        Assert.NotNull(result);
        Assert.Equal("4.6.0", meta.GetMeta("smoke_test_version:box-b"));
        Assert.Null(gate.RunIfNeeded());
    }

    [Fact]
    public void SharedBackend_SameMachineSecondSession_Skips()
    {
        var meta = new DictMetaStore();
        meta.SetMeta("smoke_test_version:box-a", "4.6.0");

        Assert.Null(ServerComposition.BuildSmokeTest(meta, "4.6.0", shared: true, Local, machineName: "box-a"));
    }

    [Fact]
    public void NewVersion_RunsAgain()
    {
        var meta = new DictMetaStore();
        meta.SetMeta("smoke_test_version", "4.5.0");
        var gate = ServerComposition.BuildSmokeTest(meta, "4.6.0", shared: false, Local, run: _ => Task.FromResult(Pass()));

        Assert.NotNull(gate!.RunIfNeeded());
        Assert.Equal("4.6.0", meta.GetMeta("smoke_test_version"));
    }

    [Fact]
    public void DefaultRunner_ReportsAMissingCorpusAsAnInabilityToRun()
    {
        // No `run` injected: the default resolves eval/ files from the binary
        // location. Point it at a directory with none and the gate must report it,
        // not throw.
        var meta = new DictMetaStore();
        var gate = ServerComposition.BuildSmokeTest(
            meta, "4.6.0", shared: false, embedder: Local,
            evalDir: System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tr-no-eval-" + Guid.NewGuid().ToString("N")));

        var result = gate!.RunIfNeeded();

        Assert.False(result!.Passed);
        Assert.Contains("could not run", result.Notes);
        Assert.Null(meta.GetMeta("smoke_test_version"));
    }

    [Fact]
    public void DefaultRunner_RunsTheBundledFilesAgainstTheSuppliedEmbedder_AndRecordsTheVersion()
    {
        // No `run` injected: eval/corpus/memories.jsonl and eval/benchmarks/smoke.jsonl
        // are resolved under evalDir and run through IsolatedBenchmark with the
        // supplied embedder, so a wrong path segment or wiring fails here.
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tr-eval-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(dir, "eval", "corpus"));
        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(dir, "eval", "benchmarks"));
        try
        {
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "eval", "corpus", "memories.jsonl"),
                "{\"content\":\"pnpm is the preferred package manager\",\"type\":\"correction\",\"tags\":[]}\n");
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "eval", "benchmarks", "smoke.jsonl"),
                "{\"query\":\"package manager\",\"expected_content_contains\":\"pnpm\",\"expected_tier\":\"warm\"}\n");
            var embedder = new DescribedEmbedder("local", 384);
            var meta = new DictMetaStore();
            var gate = ServerComposition.BuildSmokeTest(meta, "4.6.0", shared: false, embedder: embedder, evalDir: dir);

            var result = gate!.RunIfNeeded();

            Assert.NotNull(result);
            Assert.True(result!.Passed, result.Notes);
            Assert.Contains("1 queries", result.Notes);
            Assert.True(embedder.Calls >= 2, "corpus and query go through the supplied embedder");
            Assert.Equal("4.6.0", meta.GetMeta("smoke_test_version"));
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    // ---- when now is no time to measure the local embedder ----

    [Theory]
    [InlineData(ReindexProgress.Phase.Idle)]
    [InlineData(ReindexProgress.Phase.Running)]
    public void ReindexNotFinished_SkipsTheSmokeTest(ReindexProgress.Phase phase)
    {
        var progress = new ReindexProgress();
        if (phase == ReindexProgress.Phase.Running) progress.BeginRunning(10, "m", 1);

        Assert.Null(ServerComposition.BuildSmokeTest(new DictMetaStore(), "4.6.0", shared: false, Local, progress));
    }

    [Theory]
    [InlineData(ReindexProgress.Phase.Completed)]
    [InlineData(ReindexProgress.Phase.Failed)]
    public void ReindexFinished_RunsTheSmokeTest(ReindexProgress.Phase phase)
    {
        var progress = new ReindexProgress();
        progress.BeginRunning(10, "m", 1);
        if (phase == ReindexProgress.Phase.Completed) progress.Complete(); else progress.Fail("x");

        var gate = ServerComposition.BuildSmokeTest(
            new DictMetaStore(), "4.6.0", shared: false, Local, progress, run: _ => Task.FromResult(Pass()));

        Assert.True(gate!.RunIfNeeded()!.Passed);
    }

    [Theory]
    [InlineData("openai", 384)]
    [InlineData("bedrock", 1024)]
    [InlineData("local", 768)]
    public void EmbedderIsNotTheBundledLocalModel_SkipsTheSmokeTest(string provider, int dimensions) =>
        Assert.Null(ServerComposition.BuildSmokeTest(
            new DictMetaStore(), "4.6.0", shared: false, new DescribedEmbedder(provider, dimensions)));

    // ---- a failure reaches the store session_start takes it from ----

    [Theory]
    [InlineData(false, "smoke_test_failure")]
    [InlineData(true, "smoke_test_failure:box-a")]
    public void AFailure_IsKeptWhereSessionStartLooks(bool shared, string key)
    {
        var meta = new DictMetaStore();
        var gate = ServerComposition.BuildSmokeTest(
            meta, "4.6.0", shared, Local, machineName: "box-a", run: _ => Task.FromResult(Pass() with { ExactMatchRate = 0.5 }));

        gate!.RunIfNeeded();

        Assert.NotNull(meta.GetMeta(key));
        var failures = ServerComposition.BuildSmokeTestFailures(meta, "4.6.0", shared, "box-a");
        Assert.Contains("below the 80% threshold", failures.Take()!.Notes);
        Assert.Null(meta.GetMeta(key));
    }
}
