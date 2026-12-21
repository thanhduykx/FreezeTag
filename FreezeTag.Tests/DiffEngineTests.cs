// Copyright (c) Thanh Duy-Steve Author (@thanhduykx) - original contributions. https://github.com/thanhduykx
using System.Buffers.Binary;
using System.Text;
using FreezeTag.Core;

namespace FreezeTag.Tests;

public class DiffEngineTests
{
    private static Snapshot MakeRegSnapshot(params RegKeySnapshot[] keys) =>
        new(keys, Array.Empty<FileSnapshot>(), DateTime.UtcNow);

    [Fact]
    public void DiffRegistry_DetectsAddedRemovedChanged_CaseInsensitive()
    {
        var before = MakeRegSnapshot(
            new RegKeySnapshot(@"HKCU\Software\Vendor\App", DateTime.UtcNow, new[]
            {
                new RegValue("Keep", 1, "same"),
                new RegValue("ChangeData", 1, "old"),
                new RegValue("ChangeKind", 1, "val"),
                new RegValue("Removed", 4, "dword:1"),
            }),
            new RegKeySnapshot(@"HKCU\Software\Vendor\RemovedKey", DateTime.UtcNow, Array.Empty<RegValue>()));

        var after = MakeRegSnapshot(
            new RegKeySnapshot(@"HKCU\software\vendor\app", DateTime.UtcNow, new[]
            {
                new RegValue("keep", 1, "same"),
                new RegValue("ChangeData", 1, "new"),
                new RegValue("ChangeKind", 2, "val"),
                new RegValue("Added", 1, "hello"),
            }),
            new RegKeySnapshot(@"HKCU\Software\Vendor\AddedKey", DateTime.UtcNow, Array.Empty<RegValue>()));

        var changes = DiffEngine.Diff(before, after);

        Assert.Contains(changes, c => c is Change.RegKeyRemoved { Path: @"HKCU\Software\Vendor\RemovedKey" });
        Assert.Contains(changes, c => c is Change.RegKeyAdded { Path: @"HKCU\Software\Vendor\AddedKey" });
        Assert.Contains(changes, c => c is Change.RegValueChanged { Name: "ChangeData", OldData: "old", NewData: "new" });
        Assert.Contains(changes, c => c is Change.RegValueChanged { Name: "ChangeKind" });
        Assert.Contains(changes, c => c is Change.RegValueRemoved { Name: "Removed" });
        Assert.Contains(changes, c => c is Change.RegValueAdded { Name: "Added" });
        Assert.DoesNotContain(changes, c => c is Change.RegValueChanged { Name: "Keep" });
    }

    [Fact]
    public void DiffFiles_DetectsAddedRemovedChanged()
    {
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var before = new Snapshot(Array.Empty<RegKeySnapshot>(), new[]
        {
            new FileSnapshot(@"C:\a\same.txt", 10, t0),
            new FileSnapshot(@"C:\a\size.txt", 10, t0),
            new FileSnapshot(@"C:\a\mtime.txt", 10, t0),
            new FileSnapshot(@"C:\a\gone.txt", 10, t0),
        }, t0);

        var after = new Snapshot(Array.Empty<RegKeySnapshot>(), new[]
        {
            new FileSnapshot(@"C:\a\same.txt", 10, t0),
            new FileSnapshot(@"C:\a\size.txt", 20, t0),
            new FileSnapshot(@"C:\a\mtime.txt", 10, t0.AddSeconds(5)),
            new FileSnapshot(@"C:\a\new.txt", 5, t0),
        }, t0.AddSeconds(5));

        var changes = DiffEngine.Diff(before, after);

        Assert.Equal(4, changes.Count);
        Assert.Contains(changes, c => c is Change.FileChanged { Path: @"C:\a\size.txt", OldSize: 10, NewSize: 20 });
        Assert.Contains(changes, c => c is Change.FileChanged { Path: @"C:\a\mtime.txt" });
        Assert.Contains(changes, c => c is Change.FileRemoved { Path: @"C:\a\gone.txt" });
        Assert.Contains(changes, c => c is Change.FileAdded { Path: @"C:\a\new.txt" });
    }

    [Fact]
    public void Score_DoesNotThrowOnNegativeOrOutOfRangeQWord_OrInvalidNumbers()
    {
        var changes = new Change[]
        {
            new Change.RegValueAdded(@"HKCU\Software\X", "NegQ", "qword:-1"),
            new Change.RegValueAdded(@"HKCU\Software\X", "HugeQ", "qword:9223372036854775807"),
            new Change.RegValueAdded(@"HKCU\Software\X", "BadQ", "qword:notanumber"),
            new Change.RegValueAdded(@"HKCU\Software\X", "BadD", "dword:notanumber"),
            new Change.RegValueAdded(@"HKCU\Software\X", "MaxD", "dword:-1"),
            new Change.RegValueAdded(@"HKCU\Software\X", "Decimal", "1.2"),
        };

        var scored = DiffEngine.Score(changes);
        Assert.Empty(scored);
    }

    [Fact]
    public void Score_DetectsAllTimestampFormats_WithoutDuplicateReasons()
    {
        var dt = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        var filetime = dt.ToFileTimeUtc();
        var unixSec = new DateTimeOffset(dt).ToUnixTimeSeconds();
        var unixMs = new DateTimeOffset(dt).ToUnixTimeMilliseconds();
        var ticks = dt.Ticks;

        byte[] binFt = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(binFt, filetime);
        byte[] binEpoch = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(binEpoch, (uint)unixSec);
        byte[] binAscii = Encoding.ASCII.GetBytes("2026-06-15 12:00:00\0");

        var changes = new Change[]
        {
            new Change.RegValueChanged(@"HKCU\Software\V", "LastRunTicks", $"qword:{filetime - 1000}", $"qword:{filetime}"),
            new Change.RegValueAdded(@"HKCU\Software\V", "EpochDword", $"dword:{unixSec}"),
            new Change.RegValueAdded(@"HKCU\Software\V", "UnsignedEpochDword", "dword:2500000000"), // 2049-03-22
            new Change.RegValueAdded(@"HKCU\Software\V", "EpochMs", $"qword:{unixMs}"),
            new Change.RegValueAdded(@"HKCU\Software\V", "NetTicks", $"qword:{ticks}"),
            new Change.RegValueAdded(@"HKCU\Software\V", "IsoDate", "2026-06-15T12:00:00Z"),
            new Change.RegValueAdded(@"HKCU\Software\V", "EpochStr", unixSec.ToString()),
            new Change.RegValueAdded(@"HKCU\Software\V", "BinFt", $"bin:{Convert.ToHexString(binFt)}"),
            new Change.RegValueAdded(@"HKCU\Software\V", "BinEpoch", $"bin:{Convert.ToHexString(binEpoch)}"),
            new Change.RegValueAdded(@"HKCU\Software\V", "BinAscii", $"bin:{Convert.ToHexString(binAscii)}"),
            new Change.RegValueAdded(@"HKCU\Software\V", "RunCount", "dword:1"),
            new Change.FileAdded(@"C:\AppData\Vendor\app.lic"),
        };

        var scored = DiffEngine.Score(changes);

        var lastRun = scored.Single(s => s.Change.Location.EndsWith("LastRunTicks"));
        Assert.Equal(55, lastRun.Score); // 15 (NamedLikeTime) + 40 (FiletimeLike) — NOT 80!
        Assert.Equal(new[] { SuspicionReason.NamedLikeTime, SuspicionReason.FiletimeLike }, lastRun.Reasons);

        Assert.Contains(scored, s => s.Change.Location.EndsWith("EpochDword") && s.Reasons.Contains(SuspicionReason.EpochLike));
        Assert.Contains(scored, s => s.Change.Location.EndsWith("UnsignedEpochDword") && s.Reasons.Contains(SuspicionReason.EpochLike));
        Assert.Contains(scored, s => s.Change.Location.EndsWith("EpochMs") && s.Reasons.Contains(SuspicionReason.EpochLike));
        Assert.Contains(scored, s => s.Change.Location.EndsWith("NetTicks") && s.Reasons.Contains(SuspicionReason.TicksLike));
        Assert.Contains(scored, s => s.Change.Location.EndsWith("IsoDate") && s.Reasons.Contains(SuspicionReason.DateTimeString));
        Assert.Contains(scored, s => s.Change.Location.EndsWith("EpochStr") && s.Reasons.Contains(SuspicionReason.NumericStringTimestamp));
        Assert.Contains(scored, s => s.Change.Location.EndsWith("BinFt") && s.Reasons.Contains(SuspicionReason.BinaryTimestamp));
        Assert.Contains(scored, s => s.Change.Location.EndsWith("BinEpoch") && s.Reasons.Contains(SuspicionReason.BinaryTimestamp));
        Assert.Contains(scored, s => s.Change.Location.EndsWith("BinAscii") && s.Reasons.Contains(SuspicionReason.BinaryTimestamp));
        Assert.Contains(scored, s => s.Change.Location.EndsWith("RunCount") && s.Reasons.Contains(SuspicionReason.NamedLikeTime));
        Assert.Contains(scored, s => s.Change.Location.EndsWith("app.lic") && s.Reasons.Contains(SuspicionReason.FileTimestampName));
    }

    [Fact]
    public void Score_DetectsSystemTimeAndUtf16LeBinaryTimestamps()
    {
        // SYSTEMTIME: 2026-06-15 (Mon=1) 12:30:45.123
        var sysTime = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(sysTime.AsSpan(0, 2), 2026);
        BinaryPrimitives.WriteUInt16LittleEndian(sysTime.AsSpan(2, 2), 6);
        BinaryPrimitives.WriteUInt16LittleEndian(sysTime.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(sysTime.AsSpan(6, 2), 15);
        BinaryPrimitives.WriteUInt16LittleEndian(sysTime.AsSpan(8, 2), 12);
        BinaryPrimitives.WriteUInt16LittleEndian(sysTime.AsSpan(10, 2), 30);
        BinaryPrimitives.WriteUInt16LittleEndian(sysTime.AsSpan(12, 2), 45);
        BinaryPrimitives.WriteUInt16LittleEndian(sysTime.AsSpan(14, 2), 123);

        var utf16Date = Encoding.Unicode.GetBytes("2026-06-15 12:00:00\0");

        var changes = new Change[]
        {
            new Change.RegValueAdded(@"HKCU\Software\V", "SysTimeBin", $"bin:{Convert.ToHexString(sysTime)}"),
            new Change.RegValueAdded(@"HKCU\Software\V", "Utf16Bin", $"bin:{Convert.ToHexString(utf16Date)}"),
        };

        var scored = DiffEngine.Score(changes);
        Assert.Equal(2, scored.Count);
        Assert.All(scored, s => Assert.Contains(SuspicionReason.BinaryTimestamp, s.Reasons));
    }

    [Fact]
    public void Diff_HandlesDuplicatePathsInSnapshots_WithoutThrowing()
    {
        var t0 = DateTime.UtcNow;
        var before = new Snapshot(
            new[]
            {
                new RegKeySnapshot(@"HKCU\Software\Dup", t0, new[] { new RegValue("A", 1, "1"), new RegValue("a", 1, "1") }),
                new RegKeySnapshot(@"HKCU\software\dup", t0, Array.Empty<RegValue>()),
            },
            new[]
            {
                new FileSnapshot(@"C:\dup\file.txt", 10, t0),
                new FileSnapshot(@"C:\DUP\file.txt", 10, t0),
            },
            t0);

        var after = new Snapshot(
            new[] { new RegKeySnapshot(@"HKCU\Software\Dup", t0, new[] { new RegValue("A", 1, "2") }) },
            new[] { new FileSnapshot(@"C:\dup\file.txt", 20, t0) },
            t0);

        var changes = DiffEngine.Diff(before, after);
        Assert.Contains(changes, c => c is Change.RegValueChanged { Name: "A", OldData: "1", NewData: "2" });
        Assert.Contains(changes, c => c is Change.FileChanged { OldSize: 10, NewSize: 20 });
    }
}
