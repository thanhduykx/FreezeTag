// Copyright (c) Thanh Duy-Steve Author (@thanhduykx) - original contributions. https://github.com/thanhduykx
using FreezeTag.Core;

namespace FreezeTag.Tests;

public class SnapshotEngineTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"FreezeTagSnap_{Guid.NewGuid():N}");

    public SnapshotEngineTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void Capture_WithCustomFileRoot_SkipsNoiseAndCapturesFiles()
    {
        var appDir = Path.Combine(_tempDir, "MyApp");
        var noiseDir = Path.Combine(_tempDir, "FreezeTag");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(noiseDir);

        var targetFile = Path.Combine(appDir, "state.dat");
        File.WriteAllText(targetFile, "hello");
        File.WriteAllText(Path.Combine(noiseDir, "ignored.json"), "{}");

        var snap = SnapshotEngine.Capture(new SnapshotOptions(
            IncludeRegistry: false,
            IncludeFiles: true,
            FileRoots: new[] { _tempDir }));

        Assert.Empty(snap.Registry);
        Assert.Single(snap.Files);
        Assert.Equal(targetFile, snap.Files[0].Path);
        Assert.Equal(5, snap.Files[0].Length);
    }
}
