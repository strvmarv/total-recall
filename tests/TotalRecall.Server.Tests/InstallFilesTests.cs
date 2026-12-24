using System;
using System.IO;
using Xunit;

namespace TotalRecall.Server.Tests;

public sealed class InstallFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tr-install-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private string Put(string relative)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        return path;
    }

    [Theory]
    [InlineData("total-recall")]
    [InlineData("total-recall.exe")]
    [InlineData("runtimes/vec0.dylib")]
    [InlineData("libonnxruntime.dylib")]
    [InlineData("onnxruntime.dll")]
    [InlineData("models/registry.json")]
    [InlineData("models/bge-small-en-v1.5/model.onnx")]
    public void AnyMissing_IsTrue_AfterARecordedFileIsDeleted(string relative)
    {
        Put("models/registry.json"); // the engine finds the models folder by it
        var path = Put(relative);
        var files = InstallFiles.Capture(_dir);
        Assert.False(files.AnyMissing());

        File.Delete(path);

        Assert.True(files.AnyMissing());
    }

    [Fact]
    public void AnyMissing_IsTrue_ForModelsAboveTheEngineFolder()
    {
        // The npm package ships one top-level models/, which the engine finds by walking up.
        var model = Put("models/bge-small-en-v1.5/model.onnx");
        Put("models/registry.json");
        var engine = Path.GetDirectoryName(Put("binaries/osx-arm64/total-recall"))!;
        var files = InstallFiles.Capture(engine);

        File.Delete(model);

        Assert.True(files.AnyMissing());
    }

    [Fact]
    public void AnyMissing_IsFalse_ForAFileAbsentAtCapture()
    {
        Put("total-recall");
        var files = InstallFiles.Capture(_dir);

        Assert.False(files.AnyMissing());
    }

    [Fact]
    public void AnyMissing_IsFalse_WhenNothingWasRecorded()
    {
        var files = InstallFiles.Capture(_dir);

        Assert.False(files.AnyMissing());
    }
}
