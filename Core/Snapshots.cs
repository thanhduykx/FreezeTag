// Copyright (c) Thanh Duy-Steve Author (@thanhduykx) - original contributions. https://github.com/thanhduykx
namespace FreezeTag.Core;

/// <summary>One registry value, normalized for comparison.</summary>
public sealed record RegValue(string Name, int Kind, string Data)
{
    public override string ToString() => $"{Name}={Data}";
}

/// <summary>One registry key with its values and last-write time.</summary>
public sealed record RegKeySnapshot(
    string Path,                       // e.g. HKCU\Software\Vendor\App
    DateTime LastWriteUtc,
    IReadOnlyList<RegValue> Values);

/// <summary>One file entry, identified by size + mtime (no hashing in v1).</summary>
public sealed record FileSnapshot(string Path, long Length, DateTime MtimeUtc);

/// <summary>Full snapshot of the watched surfaces.</summary>
public sealed record Snapshot(
    IReadOnlyList<RegKeySnapshot> Registry,
    IReadOnlyList<FileSnapshot> Files,
    DateTime TakenAtUtc);
