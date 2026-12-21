// Copyright (c) Thanh Duy-Steve Author (@thanhduykx) - original contributions. https://github.com/thanhduykx
using System.Text.Json;
using FreezeTag.Core;

namespace FreezeTag.Tests;

public class ReportWriterTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"FreezeTagReport_{Guid.NewGuid():N}");

    public ReportWriterTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void WriteAndWriteJson_ProduceValidReportsWithSuggestedFreezeCommand()
    {
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var before = new Snapshot(Array.Empty<RegKeySnapshot>(), Array.Empty<FileSnapshot>(), t0);
        var after = new Snapshot(Array.Empty<RegKeySnapshot>(), Array.Empty<FileSnapshot>(), t0.AddSeconds(2));

        var all = new List<Change>
        {
            new Change.RegValueAdded(@"HKCU\Software\Vendor\App", "FirstRun", "2026-01-01 00:00:01"),
            new Change.FileAdded(@"C:\AppData\Vendor\trial.lic"),
        };
        var scored = DiffEngine.Score(all);

        var mdPath = Path.Combine(_tempDir, "report.md");
        var jsonPath = Path.Combine(_tempDir, "report.json");

        ReportWriter.Write(mdPath, @"C:\app.exe", before, after, all, scored);
        ReportWriter.WriteJson(jsonPath, @"C:\app.exe", before, after, all, scored);

        var md = File.ReadAllText(mdPath);
        Assert.Contains("Suggested freeze command", md);
        Assert.Contains(@"--key ""HKCU\Software\Vendor\App""", md);
        Assert.Contains(@"--file ""C:\AppData\Vendor\trial.lic""", md);
        Assert.Contains(@"`HKCU\Software\Vendor\App\FirstRun`", md);

        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        Assert.Equal(2, doc.RootElement.GetProperty("totalChanges").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("topSuspicious").GetArrayLength());
    }

    [Fact]
    public void SuggestFreezeArgs_CollapsesChildRegistryKeysWhenParentPresent()
    {
        var changes = new Change[]
        {
            new Change.RegKeyAdded(@"HKCU\Software\Vendor", DateTime.UtcNow),
            new Change.RegValueAdded(@"HKCU\Software\Vendor\Sub", "FirstRun", "2026-01-01 00:00:00"),
            new Change.RegValueAdded(@"HKCU\Software\Vendor\Sub\Deep", "LastRun", "2026-01-02 00:00:00"),
            new Change.RegValueAdded(@"HKCU\Software\OtherVendor", "ExpireDate", "2026-12-31 00:00:00"),
        };
        var scored = DiffEngine.Score(changes);
        var args = ReportWriter.SuggestFreezeArgs(scored);

        Assert.Contains(@"--key ""HKCU\Software\Vendor""", args);
        Assert.Contains(@"--key ""HKCU\Software\OtherVendor""", args);
        Assert.DoesNotContain(@"HKCU\Software\Vendor\Sub", args);
    }
}
