// Copyright (c) Thanh Duy-Steve Author (@thanhduykx) - original contributions. https://github.com/thanhduykx
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace FreezeTag.Core;

public sealed record SnapshotOptions(
    bool IncludeRegistry = true,
    bool IncludeFiles = true,
    IReadOnlyList<string>? FileRoots = null,
    IReadOnlySet<string>? ExtraIgnoreNames = null);

/// <summary>Captures a Snapshot of HKCU\Software and the roaming/local app-data trees.</summary>
public static class SnapshotEngine
{
    private static readonly string[] DefaultFileRoots =
    [
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),      // %APPDATA%
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), // %LOCALAPPDATA%
    ];

    public static Snapshot Capture() => Capture(new SnapshotOptions());

    public static Snapshot Capture(SnapshotOptions options)
    {
        var reg = new List<RegKeySnapshot>();
        if (options.IncludeRegistry)
        {
            using var software = Registry.CurrentUser.OpenSubKey("Software", writable: false)
                ?? throw new InvalidOperationException("HKCU\\Software not found");
            CaptureKeyRecursive(software, "HKCU\\Software", reg);
        }

        var files = new List<FileSnapshot>();
        if (options.IncludeFiles)
        {
            var roots = options.FileRoots ?? DefaultFileRoots;
            var bag = new ConcurrentBag<FileSnapshot>();
            var topDirs = new List<string>();

            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;
                var rootInfo = new DirectoryInfo(root);
                if (IsNoise(rootInfo.Name, options.ExtraIgnoreNames)) continue;

                try
                {
                    foreach (var f in rootInfo.EnumerateFiles())
                    {
                        if (IsNoise(f.Name, options.ExtraIgnoreNames)) continue;
                        try { bag.Add(new FileSnapshot(f.FullName, f.Length, f.LastWriteTimeUtc)); }
                        catch (IOException) { }
                    }
                    foreach (var d in rootInfo.EnumerateDirectories())
                    {
                        if (!IsNoise(d.Name, options.ExtraIgnoreNames) && !IsReparsePoint(d))
                            topDirs.Add(d.FullName);
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
                {
                }
            }

            Parallel.ForEach(topDirs, dir => EnumerateFiles(dir, bag, options.ExtraIgnoreNames));
            files.AddRange(bag);
        }

        return new Snapshot(reg, files, DateTime.UtcNow);
    }

    // ---------------- Registry ----------------

    private static void CaptureKeyRecursive(RegistryKey parent, string path, List<RegKeySnapshot> outKeys)
    {
        outKeys.Add(CaptureKey(parent, path));

        string[] subNames;
        try
        {
            subNames = parent.GetSubKeyNames();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return;
        }

        foreach (var subName in subNames)
        {
            RegistryKey? sub = null;
            try
            {
                sub = parent.OpenSubKey(subName, writable: false);
                if (sub is not null)
                    CaptureKeyRecursive(sub, $"{path}\\{subName}", outKeys);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                // Locked or protected key: skip the subtree, don't fail the whole snapshot.
            }
            finally
            {
                sub?.Dispose();
            }
        }
    }

    private static RegKeySnapshot CaptureKey(RegistryKey key, string path)
    {
        var values = new List<RegValue>();
        string[] valueNames;
        try
        {
            valueNames = key.GetValueNames();
        }
        catch
        {
            valueNames = Array.Empty<string>();
        }

        foreach (var name in valueNames)
        {
            object? raw;
            RegistryValueKind kind;
            try
            {
                kind = key.GetValueKind(name);
                raw = key.GetValue(name, defaultValue: null);
            }
            catch
            {
                continue; // value deleted between listing and reading
            }
            values.Add(new RegValue(name, (int)kind, EncodeValue(raw, kind)));
        }

        var lastWrite = TryGetLastWrite(key);
        return new RegKeySnapshot(path, lastWrite, values);
    }

    private static DateTime TryGetLastWrite(RegistryKey key)
    {
        int rc = RegQueryInfoKey(
            key.Handle.DangerousGetHandle(), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
            out _, out _, out _, out _, out _, out _, out _, out var ft);
        return rc == 0 && ft >= 0 ? DateTime.FromFileTimeUtc(ft) : DateTime.MinValue;
    }

    [DllImport("advapi32.dll", EntryPoint = "RegQueryInfoKeyW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegQueryInfoKey(
        IntPtr hKey, IntPtr lpClass, IntPtr lpcbClass, IntPtr lpReserved,
        out uint lpcSubKeys, out uint lpcMaxSubKeyLen, out uint lpcMaxClassLen,
        out uint lpcValues, out uint lpcMaxValueNameLen, out uint lpcMaxValueLen,
        out uint lpcbSecurityDescriptor, out long lpftLastWriteTime);

    // ---------------- Values ----------------

    public static string EncodeValue(object? raw, RegistryValueKind kind) => kind switch
    {
        RegistryValueKind.String or RegistryValueKind.ExpandString => raw as string ?? "",
        RegistryValueKind.DWord => $"dword:{unchecked((int)Convert.ToInt64(raw ?? 0)):D}",
        RegistryValueKind.QWord => $"qword:{Convert.ToInt64(raw ?? 0L)}",
        RegistryValueKind.MultiString => raw is string[] arr ? string.Join("\u0001", arr) : "",
        RegistryValueKind.Binary => $"bin:{Convert.ToHexString((byte[])(raw ?? Array.Empty<byte>()))}",
        RegistryValueKind.None => raw is byte[] bytes ? $"bin:{Convert.ToHexString(bytes)}" : raw?.ToString() ?? "",
        _ => raw is byte[] anyBytes ? $"bin:{Convert.ToHexString(anyBytes)}" : raw?.ToString() ?? "",
    };

    // ---------------- Files ----------------

    private static readonly HashSet<string> DefaultIgnoreNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Temp", "SquirrelTemp", "CrashDumps", "D3DSCache", "IconCache.db", "FreezeTag"
    };

    private static bool IsNoise(string name, IReadOnlySet<string>? extraIgnore) =>
        DefaultIgnoreNames.Contains(name)
        || (extraIgnore is not null && extraIgnore.Contains(name));

    private static bool IsReparsePoint(DirectoryInfo di)
    {
        try { return (di.Attributes & FileAttributes.ReparsePoint) != 0; }
        catch { return true; }
    }

    private static void EnumerateFiles(string dir, ConcurrentBag<FileSnapshot> outFiles, IReadOnlySet<string>? extraIgnore)
    {
        var di = new DirectoryInfo(dir);
        if (IsNoise(di.Name, extraIgnore) || IsReparsePoint(di)) return;

        try
        {
            foreach (var f in di.EnumerateFiles())
            {
                if (IsNoise(f.Name, extraIgnore)) continue;
                try
                {
                    outFiles.Add(new FileSnapshot(f.FullName, f.Length, f.LastWriteTimeUtc));
                }
                catch (IOException) { /* vanished mid-enum */ }
                catch (UnauthorizedAccessException) { }
            }

            foreach (var d in di.EnumerateDirectories())
            {
                if (IsNoise(d.Name, extraIgnore) || IsReparsePoint(d)) continue;
                EnumerateFiles(d.FullName, outFiles, extraIgnore);
            }
        }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }
        catch (System.Security.SecurityException) { }
    }
}
