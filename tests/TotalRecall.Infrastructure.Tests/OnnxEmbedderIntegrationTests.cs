using System;
using System.IO;
using System.Linq;
using TotalRecall.Infrastructure.Embedding;
using Xunit;

namespace TotalRecall.Infrastructure.Tests;

/// <summary>
/// Integration tests for <see cref="OnnxEmbedder"/>. These tests load the
/// real bundled <c>models/bge-small-en-v1.5/</c> model and run a full ONNX
/// inference, so they are slow (first call ~500ms, subsequent calls ~10-50ms).
/// </summary>
[Trait("Category", "Integration")]
public sealed class OnnxEmbedderIntegrationTests : IDisposable
{
    private const string ModelName = "bge-small-en-v1.5";
    private const int ExpectedDimensions = 384;

    private readonly string _tempUserDir;
    private readonly string _bundledModelsDir;
    private readonly ModelRegistry _registry;

    public OnnxEmbedderIntegrationTests()
    {
        var repoRoot = FindRepoRoot();
        _bundledModelsDir = Path.Combine(repoRoot, "models");
        var registryPath = Path.Combine(_bundledModelsDir, "registry.json");
        _registry = ModelRegistry.LoadFromFile(registryPath);

        _tempUserDir = Path.Combine(Path.GetTempPath(), "tr-embed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempUserDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempUserDir))
            {
                Directory.Delete(_tempUserDir, recursive: true);
            }
        }
        catch
        {
            // best-effort cleanup
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "models", "registry.json")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException(
            "Could not locate repository root (models/registry.json) by walking up from "
            + AppContext.BaseDirectory);
    }

    // The prefix only affects EmbedQuery tests (e.g. EmbedQuery_PrependsConfiguredPrefix);
    // the Embed-based tests are unaffected because documents are embedded without a prefix.
    private const string TestPrefix = "PREFIX: ";

    private OnnxEmbedder NewEmbedder()
    {
        var manager = new ModelManager(_registry, _bundledModelsDir, _tempUserDir);
        return new OnnxEmbedder(manager, ModelName, TestPrefix);
    }

    [Fact]
    public void Embed_ColdFirstUseFromTwoThreads_GivesTheSequentialVectors()
    {
        using var reference = NewEmbedder();
        var expectedA = reference.Embed("alpha");
        var expectedB = reference.Embed("beta");

        using var embedder = NewEmbedder();
        float[]? a = null, b = null;
        System.Threading.Tasks.Parallel.Invoke(
            () => a = embedder.Embed("alpha"),
            () => b = embedder.Embed("beta"));

        Assert.Equal(expectedA, a);
        Assert.Equal(expectedB, b);
    }

    [Fact]
    public void Embed_HelloWorld_Returns384DimVector()
    {
        using var embedder = NewEmbedder();
        var vec = embedder.Embed("hello world");
        Assert.Equal(ExpectedDimensions, vec.Length);
    }

    [Fact]
    public void Embed_ProducesL2NormalizedVector()
    {
        using var embedder = NewEmbedder();
        var vec = embedder.Embed("the quick brown fox jumps over the lazy dog");
        double sumSq = 0.0;
        foreach (var v in vec)
        {
            sumSq += v * v;
        }
        Assert.InRange(Math.Sqrt(sumSq), 1.0 - 1e-4, 1.0 + 1e-4);
    }

    [Fact]
    public void Embed_SameInputTwice_ProducesIdenticalOutput()
    {
        using var embedder = NewEmbedder();
        var a = embedder.Embed("determinism check");
        var b = embedder.Embed("determinism check");
        Assert.Equal(a.Length, b.Length);
        for (int i = 0; i < a.Length; i++)
        {
            Assert.Equal(a[i], b[i]);
        }
    }

    [Fact]
    public void Embed_DifferentInputs_ProduceDifferentOutputs()
    {
        using var embedder = NewEmbedder();
        var a = embedder.Embed("cats are soft");
        var b = embedder.Embed("quantum chromodynamics");
        Assert.Equal(a.Length, b.Length);
        // Vectors should not be element-wise identical.
        bool allEqual = true;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i])
            {
                allEqual = false;
                break;
            }
        }
        Assert.False(allEqual, "Different inputs produced identical embeddings.");
    }

    [Fact]
    public void Embed_EmptyString_DoesNotThrow()
    {
        using var embedder = NewEmbedder();
        var vec = embedder.Embed(string.Empty);
        Assert.Equal(ExpectedDimensions, vec.Length);
    }

    [Fact]
    public void Embed_LazyInitialization_FirstCallLoads()
    {
        using var embedder = NewEmbedder();
        Assert.False(embedder.IsLoaded);
        embedder.Embed("warm up");
        Assert.True(embedder.IsLoaded);
    }

    [Fact]
    public void Embed_ReusesSessionOnSecondCall()
    {
        using var embedder = NewEmbedder();
        embedder.Embed("first");
        Assert.True(embedder.IsLoaded);
        // Second call should not change the loaded state and should succeed.
        var second = embedder.Embed("second");
        Assert.True(embedder.IsLoaded);
        Assert.Equal(ExpectedDimensions, second.Length);
    }

    [Fact]
    public void EmbedQuery_PrependsConfiguredPrefix()
    {
        using var embedder = NewEmbedder();
        var viaQuery = embedder.EmbedQuery("retrieval target");
        var viaManualPrefix = embedder.Embed(TestPrefix + "retrieval target");
        Assert.Equal(viaManualPrefix, viaQuery);
    }

    [Fact]
    public void Embed_BgeGolden_FirstDimsStable()
    {
        using var embedder = NewEmbedder();
        var v = embedder.Embed("the quick brown fox");

        // In-test L2-norm guard: CLS-pooled output is L2-normalized, so the
        // vector must be a unit vector. Catches a normalization/scale regression
        // that a per-dim tolerance might otherwise mask.
        double sumSq = 0.0;
        foreach (var x in v) sumSq += x * x;
        var norm = Math.Sqrt(sumSq);
        Assert.InRange(norm, 1.0 - 1e-4, 1.0 + 1e-4);

        // Golden: first 16 dims from BAAI/bge-small-en-v1.5 @ pinned revision 5c38ec7,
        // CLS-pooled + L2-normalized. Tolerance covers fp32 platform jitter.
        float[] expected =
        {
            -0.08282185f, -0.050440833f, -0.000510249f, 0.016936373f,
            0.0344118f, 0.0010443031f, 0.014455685f, 0.038501132f,
            -0.04123964f, 0.024549829f, 0.0035820778f, -0.0823486f,
            -0.027498012f, 0.062608466f, -0.023907604f, -0.0047324f,
        };
        for (int i = 0; i < expected.Length; i++)
            Assert.InRange(v[i], expected[i] - 1e-3f, expected[i] + 1e-3f);
    }

    [Fact]
    public void Dispose_ReleasesSession()
    {
        var embedder = NewEmbedder();
        embedder.Embed("load me");
        Assert.True(embedder.IsLoaded);
        embedder.Dispose();
        Assert.False(embedder.IsLoaded);
    }
}
