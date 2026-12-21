// Copyright (c) Thanh Duy-Steve Author (@thanhduykx) - original contributions. https://github.com/thanhduykx
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace FreezeTag.Core;

/// <summary>A single observable change between two snapshots.</summary>
public abstract record Change(string Location)
{
    public sealed record RegKeyAdded(string Path, DateTime CreatedUtc) : Change(Path);
    public sealed record RegKeyRemoved(string Path) : Change(Path);
    public sealed record RegValueAdded(string KeyPath, string Name, string NewData) : Change($"{KeyPath}\\{Name}");
    public sealed record RegValueRemoved(string KeyPath, string Name, string OldData) : Change($"{KeyPath}\\{Name}");
    public sealed record RegValueChanged(string KeyPath, string Name, string OldData, string NewData) : Change($"{KeyPath}\\{Name}");
    public sealed record FileAdded(string Path) : Change(Path);
    public sealed record FileRemoved(string Path) : Change(Path);
    public sealed record FileChanged(string Path, long OldSize, long NewSize) : Change(Path);
}

/// <summary>Why a change is considered a likely "time sink".</summary>
public enum SuspicionReason
{
    None = 0,
    FiletimeLike,           // 64-bit value in the FILETIME plausible range (2000–2100)
    EpochLike,              // 32/64-bit value in the Unix-epoch plausible range (s or ms)
    TicksLike,              // 64-bit value in .NET DateTime.Ticks range (2000–2100)
    DateTimeString,         // string parses as a date/time
    NumericStringTimestamp, // string is a numeric epoch / FILETIME / Ticks
    BinaryTimestamp,        // REG_BINARY contains FILETIME, epoch, Ticks, or ASCII/UTF-8 date
    NamedLikeTime,          // name mentions date/time/run/expire/trial/install/licen[sc]e
    KeyNewOnFirstRun,       // key created during the observed run
    FileTimestampName,      // file name or extension hints at license/time state
}

public sealed record ScoredChange(Change Change, int Score, IReadOnlyList<SuspicionReason> Reasons);

public static class DiffEngine
{
    // 2000-01-01T00:00:00Z .. 2100-01-01T00:00:00Z
    private const long MinUnixSec = 946_684_800L;
    private const long MaxUnixSec = 4_102_444_800L;
    private const long MinUnixMs = 946_684_800_000L;
    private const long MaxUnixMs = 4_102_444_800_000L;
    private const long MinFiletime = 125_911_584_000_000_000L;
    private const long MaxFiletime = 157_469_184_000_000_000L;
    private const long MinDotNetTicks = 630_822_816_000_000_000L;
    private const long MaxDotNetTicks = 662_378_688_000_000_000L;

    public static List<Change> Diff(Snapshot before, Snapshot after)
    {
        var changes = new List<Change>();
        DiffRegistry(before, after, changes);
        DiffFiles(before, after, changes);
        return changes;
    }

    private static void DiffRegistry(Snapshot before, Snapshot after, List<Change> changes)
    {
        var beforeMap = new Dictionary<string, RegKeySnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in before.Registry) beforeMap.TryAdd(k.Path, k);

        var afterMap = new Dictionary<string, RegKeySnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in after.Registry) afterMap.TryAdd(k.Path, k);

        foreach (var (path, oldKey) in beforeMap)
        {
            if (!afterMap.TryGetValue(path, out var newKey))
            {
                changes.Add(new Change.RegKeyRemoved(path));
                continue;
            }

            var oldVals = new Dictionary<string, RegValue>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in oldKey.Values) oldVals.TryAdd(v.Name, v);

            var newVals = new Dictionary<string, RegValue>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in newKey.Values) newVals.TryAdd(v.Name, v);

            foreach (var (name, val) in oldVals)
            {
                if (!newVals.TryGetValue(name, out var nv))
                    changes.Add(new Change.RegValueRemoved(path, name, val.Data));
                else if (nv.Kind != val.Kind || !string.Equals(nv.Data, val.Data, StringComparison.Ordinal))
                    changes.Add(new Change.RegValueChanged(path, name, val.Data, nv.Data));
            }
            foreach (var (name, val) in newVals)
                if (!oldVals.ContainsKey(name))
                    changes.Add(new Change.RegValueAdded(path, name, val.Data));
        }

        foreach (var (key, afterKey) in afterMap)
        {
            if (beforeMap.ContainsKey(key)) continue;
            changes.Add(new Change.RegKeyAdded(key, afterKey.LastWriteUtc));
            foreach (var v in afterKey.Values)
                changes.Add(new Change.RegValueAdded(key, v.Name, v.Data));
        }
    }

    private static void DiffFiles(Snapshot before, Snapshot after, List<Change> changes)
    {
        var beforeMap = new Dictionary<string, FileSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in before.Files) beforeMap.TryAdd(f.Path, f);

        var afterMap = new Dictionary<string, FileSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in after.Files) afterMap.TryAdd(f.Path, f);

        foreach (var (path, old) in beforeMap)
        {
            if (!afterMap.TryGetValue(path, out var nf))
                changes.Add(new Change.FileRemoved(path));
            else if (nf.Length != old.Length || Math.Abs((nf.MtimeUtc - old.MtimeUtc).TotalMilliseconds) > 1)
                changes.Add(new Change.FileChanged(path, old.Length, nf.Length));
        }
        foreach (var path in afterMap.Keys)
            if (!beforeMap.ContainsKey(path))
                changes.Add(new Change.FileAdded(path));
    }

    /// <summary>Loose identity of a change: type + location, ignoring the data values.</summary>
    public static string LooseKey(Change c) => c switch
    {
        Change.RegKeyAdded k => $"KA|{k.Path}",
        Change.RegKeyRemoved k => $"KR|{k.Path}",
        Change.RegValueAdded v => $"RV|{v.KeyPath}\\{v.Name}",
        Change.RegValueRemoved v => $"RV|{v.KeyPath}\\{v.Name}",
        Change.RegValueChanged v => $"RV|{v.KeyPath}\\{v.Name}",
        Change.FileAdded f => $"F|{f.Path}",
        Change.FileRemoved f => $"F|{f.Path}",
        Change.FileChanged f => $"F|{f.Path}",
        _ => c.ToString(),
    };

    /// <summary>
    /// Changes at locations touched in EVERY run-pair (periodic writers = the clock/counter).
    /// Matched by loose key; the reported change object comes from the last run diff (freshest).
    /// </summary>
    public static List<Change> Intersect(IReadOnlyList<List<Change>> runDiffs)
    {
        if (runDiffs.Count == 0) return new List<Change>();

        var common = runDiffs[0].Select(LooseKey).ToHashSet();
        foreach (var diff in runDiffs.Skip(1))
        {
            var keys = diff.Select(LooseKey).ToHashSet();
            common.IntersectWith(keys);
        }
        return runDiffs[^1].Where(c => common.Contains(LooseKey(c))).ToList();
    }

    /// <summary>Changes from the first run at locations NOT touched again in later runs.</summary>
    public static List<Change> FirstRunOnly(IReadOnlyList<List<Change>> runDiffs)
    {
        var laterKeys = runDiffs.Skip(1).SelectMany(d => d.Select(LooseKey)).ToHashSet();
        return runDiffs[0].Where(c => !laterKeys.Contains(LooseKey(c))).ToList();
    }

    /// <summary>Score changes by how "time-like" they look; higher is more suspicious.</summary>
    public static List<ScoredChange> Score(IEnumerable<Change> changes)
    {
        var scored = new List<ScoredChange>();
        foreach (var c in changes)
        {
            var reasonSet = new HashSet<SuspicionReason>();
            var reasons = new List<SuspicionReason>();
            int score = 0;

            void AddReason(SuspicionReason r, int pts)
            {
                if (reasonSet.Add(r))
                {
                    reasons.Add(r);
                    score += pts;
                }
            }

            switch (c)
            {
                case Change.RegValueAdded a:
                    ScoreName(a.Name, a.KeyPath, AddReason);
                    ScoreData(a.NewData, AddReason);
                    break;
                case Change.RegValueChanged v:
                    ScoreName(v.Name, v.KeyPath, AddReason);
                    ScoreData(v.NewData, AddReason);
                    ScoreData(v.OldData, AddReason);
                    break;
                case Change.RegValueRemoved r:
                    ScoreName(r.Name, r.KeyPath, AddReason);
                    ScoreData(r.OldData, AddReason);
                    break;
                case Change.RegKeyAdded k:
                    AddReason(SuspicionReason.KeyNewOnFirstRun, 20);
                    if (LooksTimeNamed(k.Path))
                        AddReason(SuspicionReason.NamedLikeTime, 15);
                    break;
                case Change.FileAdded f:
                    score += 5;
                    if (LooksLikeLicenseOrTimeFile(f.Path))
                        AddReason(SuspicionReason.FileTimestampName, 15);
                    break;
                case Change.FileChanged f2:
                    score += 5;
                    if (LooksLikeLicenseOrTimeFile(f2.Path))
                        AddReason(SuspicionReason.FileTimestampName, 15);
                    break;
            }

            if (score > 0)
                scored.Add(new ScoredChange(c, score, reasons));
        }

        return scored.OrderByDescending(s => s.Score).ToList();
    }

    private static void ScoreName(string valueName, string keyPath, Action<SuspicionReason, int> addReason)
    {
        if (LooksTimeNamed(valueName) || LooksTimeNamed(keyPath))
            addReason(SuspicionReason.NamedLikeTime, 15);
    }

    private static void ScoreData(string data, Action<SuspicionReason, int> addReason)
    {
        if (string.IsNullOrEmpty(data))
            return;

        if (data.StartsWith("dword:", StringComparison.Ordinal))
        {
            if (long.TryParse(data.AsSpan(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            {
                long unix = unchecked((uint)n);
                if (unix is >= MinUnixSec and <= MaxUnixSec)
                    addReason(SuspicionReason.EpochLike, 35);
            }
            return;
        }

        if (data.StartsWith("qword:", StringComparison.Ordinal))
        {
            if (long.TryParse(data.AsSpan(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                ScoreInt64Timestamp(n, isNumericString: false, addReason);
            return;
        }

        if (data.StartsWith("bin:", StringComparison.Ordinal))
        {
            ScoreBinaryData(data.AsSpan(4), addReason);
            return;
        }

        if (LooksLikeDateString(data))
        {
            addReason(SuspicionReason.DateTimeString, 35);
        }
        else if (long.TryParse(data.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var num))
        {
            ScoreInt64Timestamp(num, isNumericString: true, addReason);
        }

        if (LooksTimeNamed(data))
            addReason(SuspicionReason.NamedLikeTime, 10);
    }

    private static void ScoreInt64Timestamp(long n, bool isNumericString, Action<SuspicionReason, int> addReason)
    {
        if (n is >= MinFiletime and <= MaxFiletime)
        {
            addReason(isNumericString ? SuspicionReason.NumericStringTimestamp : SuspicionReason.FiletimeLike, isNumericString ? 35 : 40);
        }
        else if (n is >= MinDotNetTicks and <= MaxDotNetTicks)
        {
            addReason(isNumericString ? SuspicionReason.NumericStringTimestamp : SuspicionReason.TicksLike, isNumericString ? 35 : 40);
        }
        else if (n is >= MinUnixMs and <= MaxUnixMs)
        {
            addReason(isNumericString ? SuspicionReason.NumericStringTimestamp : SuspicionReason.EpochLike, 35);
        }
        else if (n is >= MinUnixSec and <= MaxUnixSec)
        {
            addReason(isNumericString ? SuspicionReason.NumericStringTimestamp : SuspicionReason.EpochLike, 30);
        }
    }

    private static void ScoreBinaryData(ReadOnlySpan<char> hex, Action<SuspicionReason, int> addReason)
    {
        if (hex.Length == 0 || hex.Length % 2 != 0 || hex.Length > 4096)
            return;

        byte[] bytes;
        try { bytes = Convert.FromHexString(hex); }
        catch { return; }

        if (bytes.Length == 8)
        {
            long le = BinaryPrimitives.ReadInt64LittleEndian(bytes);
            if (le is >= MinFiletime and <= MaxFiletime
                or >= MinDotNetTicks and <= MaxDotNetTicks
                or >= MinUnixMs and <= MaxUnixMs
                or >= MinUnixSec and <= MaxUnixSec)
            {
                addReason(SuspicionReason.BinaryTimestamp, 35);
                return;
            }
        }
        else if (bytes.Length == 4)
        {
            long le = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            if (le is >= MinUnixSec and <= MaxUnixSec)
            {
                addReason(SuspicionReason.BinaryTimestamp, 35);
                return;
            }
        }
        else if (bytes.Length == 16 && LooksLikeSystemTime(bytes))
        {
            addReason(SuspicionReason.BinaryTimestamp, 35);
            return;
        }

        if (bytes.Length is >= 8 and <= 256)
        {
            // Check if binary blob is ASCII/UTF-8 text containing a date
            int len = bytes.Length;
            while (len > 0 && bytes[len - 1] == 0) len--;
            if (len >= 8)
            {
                bool allPrintable = true;
                for (int i = 0; i < len; i++)
                {
                    if (bytes[i] < 0x20 || bytes[i] > 0x7E) { allPrintable = false; break; }
                }
                if (allPrintable)
                {
                    var text = Encoding.ASCII.GetString(bytes, 0, len);
                    if (LooksLikeDateString(text))
                    {
                        addReason(SuspicionReason.BinaryTimestamp, 35);
                        return;
                    }
                }
            }

            // Check if binary blob is UTF-16LE text containing a date
            int uLen = bytes.Length & ~1;
            while (uLen >= 2 && bytes[uLen - 1] == 0 && bytes[uLen - 2] == 0) uLen -= 2;
            if (uLen >= 16)
            {
                bool allUtf16Printable = true;
                for (int i = 0; i < uLen; i += 2)
                {
                    if (bytes[i + 1] != 0 || bytes[i] < 0x20 || bytes[i] > 0x7E)
                    {
                        allUtf16Printable = false;
                        break;
                    }
                }
                if (allUtf16Printable)
                {
                    var text = Encoding.Unicode.GetString(bytes, 0, uLen);
                    if (LooksLikeDateString(text))
                        addReason(SuspicionReason.BinaryTimestamp, 35);
                }
            }
        }
    }

    private static bool LooksLikeSystemTime(ReadOnlySpan<byte> bytes)
    {
        ushort year = BinaryPrimitives.ReadUInt16LittleEndian(bytes[0..2]);
        ushort month = BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..4]);
        ushort dow = BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..6]);
        ushort day = BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..8]);
        ushort hour = BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..10]);
        ushort min = BinaryPrimitives.ReadUInt16LittleEndian(bytes[10..12]);
        ushort sec = BinaryPrimitives.ReadUInt16LittleEndian(bytes[12..14]);
        ushort ms = BinaryPrimitives.ReadUInt16LittleEndian(bytes[14..16]);

        return year is >= 2000 and <= 2100
            && month is >= 1 and <= 12
            && dow <= 6
            && day is >= 1 and <= 31
            && hour <= 23
            && min <= 59
            && sec <= 59
            && ms <= 999;
    }

    private static bool LooksLikeDateString(string s)
    {
        if (s.Length is < 6 or > 64) return false;
        // Require at least one date/time separator so plain numbers like "1.2" don't falsely parse as Jan 2.
        if (!s.Contains('-') && !s.Contains('/') && !s.Contains(':') && !s.Contains('T'))
            return false;
        return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var parsed)
            && parsed is { Year: >= 2000 and <= 2100 };
    }

    private static bool LooksTimeNamed(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        var leaf = s.Contains('\\') ? s[(s.LastIndexOf('\\') + 1)..] : s;
        return leaf.Contains("time", StringComparison.OrdinalIgnoreCase)
            || leaf.Contains("date", StringComparison.OrdinalIgnoreCase)
            || leaf.Contains("run", StringComparison.OrdinalIgnoreCase)
            || leaf.Contains("install", StringComparison.OrdinalIgnoreCase)
            || leaf.Contains("expire", StringComparison.OrdinalIgnoreCase)
            || leaf.Contains("expiry", StringComparison.OrdinalIgnoreCase)
            || leaf.Contains("trial", StringComparison.OrdinalIgnoreCase)
            || leaf.Contains("first", StringComparison.OrdinalIgnoreCase)
            || leaf.Contains("last", StringComparison.OrdinalIgnoreCase)
            || leaf.Contains("licen", StringComparison.OrdinalIgnoreCase)
            || leaf.Contains("valid", StringComparison.OrdinalIgnoreCase)
            || leaf.Contains("grace", StringComparison.OrdinalIgnoreCase)
            || leaf.Contains("eval", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeLicenseOrTimeFile(string path)
    {
        if (LooksTimeNamed(path)) return true;
        var ext = Path.GetExtension(path);
        return ext.Equals(".lic", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".license", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".trial", StringComparison.OrdinalIgnoreCase);
    }
}
