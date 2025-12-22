// Copyright (c) Thanh Duy-Steve Author (@thanhduykx) - original contributions. https://github.com/thanhduykx
using System.Globalization;
using System.Text.Json;
using Microsoft.Win32;

namespace FreezeTag.Core;

public sealed record FileBackupEntry(
    string OriginalPath,
    bool IsDirectory,
    bool Existed,
    string? StoredRelativePath,
    DateTime LastWriteUtc);

public sealed record KeyBackupEntry(
    string KeyPath,
    IReadOnlyList<RegKeySnapshot> Entries,
    bool DeleteOnRestore = false);

public sealed record FreezeManifest(
    DateTime CreatedAtUtc,
    IReadOnlyList<KeyBackupEntry> Keys,
    IReadOnlyList<FileBackupEntry> Files);

public sealed record BackupInfo(
    string Path,
    DateTime CreatedAtUtc,
    bool IsBundle,
    IReadOnlyList<string> Targets);

/// <summary>Snapshot/restore of registry subtrees and files/directories, backed by JSON + file copies.</summary>
public static class FreezeEngine
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string BackupKey(string keyPath, string backupDir)
    {
        keyPath = NormalizeKeyPath(keyPath);
        using var key = OpenKey(keyPath, writable: false)
            ?? throw new InvalidOperationException($"Key not found: {keyPath}");

        var entries = new List<RegKeySnapshot>();
        Capture(key, keyPath, entries);

        Directory.CreateDirectory(backupDir);
        var file = UniquePath(backupDir, $"backup-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}", ".json");
        File.WriteAllText(file, JsonSerializer.Serialize(entries, JsonOpts));
        return file;
    }

    public static void RestoreKey(string keyPath, string backupFile)
    {
        keyPath = NormalizeKeyPath(keyPath);
        var entries = JsonSerializer.Deserialize<List<RegKeySnapshot>>(File.ReadAllText(backupFile), JsonOpts)
            ?? throw new InvalidOperationException($"Corrupt backup file: {backupFile}");
        RestoreKeyEntries(keyPath, entries);
    }

    public static string BackupBundle(
        IReadOnlyList<string> keyPaths,
        IReadOnlyList<string> filePaths,
        string backupDir)
    {
        Directory.CreateDirectory(backupDir);
        var bundleDir = UniqueDirectory(backupDir, $"bundle-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}");
        Directory.CreateDirectory(bundleDir);
        var filesStoreDir = Path.Combine(bundleDir, "files");

        var keyBackups = new List<KeyBackupEntry>();
        foreach (var rawKey in keyPaths)
        {
            var keyPath = NormalizeKeyPath(rawKey);
            using var key = OpenKey(keyPath, writable: false);
            if (key is null)
            {
                // Key did not exist before run: on restore we will delete it if created.
                keyBackups.Add(new KeyBackupEntry(keyPath, Array.Empty<RegKeySnapshot>(), DeleteOnRestore: true));
                continue;
            }
            var entries = new List<RegKeySnapshot>();
            Capture(key, keyPath, entries);
            keyBackups.Add(new KeyBackupEntry(keyPath, entries));
        }

        var fileBackups = new List<FileBackupEntry>();
        int idx = 0;
        foreach (var rawPath in filePaths)
        {
            var fullPath = Path.GetFullPath(rawPath);
            if (Directory.Exists(fullPath))
            {
                var relStore = $"dir_{idx++}";
                var destDir = Path.Combine(filesStoreDir, relStore);
                CopyDirectory(fullPath, destDir);
                fileBackups.Add(new FileBackupEntry(
                    fullPath,
                    IsDirectory: true,
                    Existed: true,
                    StoredRelativePath: relStore,
                    LastWriteUtc: Directory.GetLastWriteTimeUtc(fullPath)));
            }
            else if (File.Exists(fullPath))
            {
                Directory.CreateDirectory(filesStoreDir);
                var relStore = $"file_{idx++}.bin";
                var destFile = Path.Combine(filesStoreDir, relStore);
                File.Copy(fullPath, destFile, overwrite: true);
                fileBackups.Add(new FileBackupEntry(
                    fullPath,
                    IsDirectory: false,
                    Existed: true,
                    StoredRelativePath: relStore,
                    LastWriteUtc: File.GetLastWriteTimeUtc(fullPath)));
            }
            else
            {
                // Target did not exist before run: on restore we will delete it if created.
                fileBackups.Add(new FileBackupEntry(
                    fullPath,
                    IsDirectory: false,
                    Existed: false,
                    StoredRelativePath: null,
                    LastWriteUtc: DateTime.MinValue));
            }
        }

        var manifest = new FreezeManifest(DateTime.UtcNow, keyBackups, fileBackups);
        File.WriteAllText(Path.Combine(bundleDir, "manifest.json"), JsonSerializer.Serialize(manifest, JsonOpts));
        return bundleDir;
    }

    public static void RestoreBundle(string bundlePath)
    {
        var bundleDir = File.Exists(bundlePath) && Path.GetFileName(bundlePath).Equals("manifest.json", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(bundlePath)!
            : bundlePath;

        var manifestPath = Path.Combine(bundleDir, "manifest.json");
        if (!File.Exists(manifestPath))
            throw new InvalidOperationException($"Manifest not found in bundle: {bundleDir}");

        var manifest = JsonSerializer.Deserialize<FreezeManifest>(File.ReadAllText(manifestPath), JsonOpts)
            ?? throw new InvalidOperationException($"Corrupt manifest: {manifestPath}");

        foreach (var k in manifest.Keys)
        {
            if (k.DeleteOnRestore)
                DeleteKeyTree(k.KeyPath);
            else
                RestoreKeyEntries(k.KeyPath, k.Entries);
        }

        var filesStoreDir = Path.Combine(bundleDir, "files");
        foreach (var f in manifest.Files)
        {
            if (!f.Existed)
            {
                if (File.Exists(f.OriginalPath))
                {
                    ClearReadOnly(f.OriginalPath);
                    File.Delete(f.OriginalPath);
                }
                else if (Directory.Exists(f.OriginalPath))
                {
                    DeleteDirectorySafely(f.OriginalPath);
                }
                continue;
            }

            var stored = Path.Combine(filesStoreDir, f.StoredRelativePath!);
            if (f.IsDirectory)
            {
                if (File.Exists(f.OriginalPath))
                {
                    ClearReadOnly(f.OriginalPath);
                    File.Delete(f.OriginalPath);
                }
                RestoreDirectory(stored, f.OriginalPath);
            }
            else
            {
                if (Directory.Exists(f.OriginalPath))
                {
                    DeleteDirectorySafely(f.OriginalPath);
                }
                var parent = Path.GetDirectoryName(f.OriginalPath);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                if (File.Exists(f.OriginalPath))
                    ClearReadOnly(f.OriginalPath);
                File.Copy(stored, f.OriginalPath, overwrite: true);
                if (f.LastWriteUtc != DateTime.MinValue)
                    File.SetLastWriteTimeUtc(f.OriginalPath, f.LastWriteUtc);
            }
        }
    }

    public static void RestoreAny(string backupPath, string? keyPath = null)
    {
        if (Directory.Exists(backupPath) ||
            (File.Exists(backupPath) && Path.GetFileName(backupPath).Equals("manifest.json", StringComparison.OrdinalIgnoreCase)))
        {
            RestoreBundle(backupPath);
            return;
        }

        if (!File.Exists(backupPath))
            throw new FileNotFoundException($"Backup not found: {backupPath}");

        var entries = JsonSerializer.Deserialize<List<RegKeySnapshot>>(File.ReadAllText(backupPath), JsonOpts)
            ?? throw new InvalidOperationException($"Corrupt backup file: {backupPath}");

        var resolvedKey = !string.IsNullOrEmpty(keyPath)
            ? NormalizeKeyPath(keyPath)
            : entries.OrderBy(e => e.Path.Length).FirstOrDefault()?.Path
              ?? throw new InvalidOperationException("Backup file contains no registry keys.");

        RestoreKeyEntries(resolvedKey, entries);
    }

    public static IReadOnlyList<BackupInfo> ListBackups(string backupDir)
    {
        if (!Directory.Exists(backupDir))
            return Array.Empty<BackupInfo>();

        var result = new List<BackupInfo>();

        foreach (var dir in Directory.EnumerateDirectories(backupDir, "bundle-*"))
        {
            var manifestPath = Path.Combine(dir, "manifest.json");
            if (!File.Exists(manifestPath)) continue;
            try
            {
                var m = JsonSerializer.Deserialize<FreezeManifest>(File.ReadAllText(manifestPath), JsonOpts);
                if (m is null) continue;
                var targets = m.Keys.Select(k => k.KeyPath).Concat(m.Files.Select(f => f.OriginalPath)).ToList();
                result.Add(new BackupInfo(dir, m.CreatedAtUtc, IsBundle: true, targets));
            }
            catch { }
        }

        foreach (var file in Directory.EnumerateFiles(backupDir, "backup-*.json"))
        {
            try
            {
                var entries = JsonSerializer.Deserialize<List<RegKeySnapshot>>(File.ReadAllText(file), JsonOpts);
                var root = entries?.OrderBy(e => e.Path.Length).FirstOrDefault()?.Path ?? "(unknown)";
                var ctime = File.GetCreationTimeUtc(file);
                result.Add(new BackupInfo(file, ctime, IsBundle: false, new[] { root }));
            }
            catch { }
        }

        return result.OrderByDescending(b => b.CreatedAtUtc).ToList();
    }

    public static IReadOnlyList<string> PruneBackups(string backupDir, int keep)
    {
        if (keep < 0)
            throw new ArgumentOutOfRangeException(nameof(keep), "Keep count must be non-negative.");

        var backups = ListBackups(backupDir);
        if (backups.Count <= keep)
            return Array.Empty<string>();

        var deleted = new List<string>();
        foreach (var b in backups.Skip(keep))
        {
            if (b.IsBundle)
            {
                DeleteDirectorySafely(b.Path);
            }
            else if (File.Exists(b.Path))
            {
                ClearReadOnly(b.Path);
                File.Delete(b.Path);
            }
            deleted.Add(b.Path);
        }
        return deleted;
    }

    // ---------------- Registry Internals ----------------

    private static void RestoreKeyEntries(string keyPath, IReadOnlyList<RegKeySnapshot> entries)
    {
        keyPath = NormalizeKeyPath(keyPath);
        if (entries.Count == 0)
            return;

        // Normalize and rebase entries if restoring to a different target keyPath than the one recorded in the backup.
        var backupRoot = NormalizeKeyPath(entries.OrderBy(e => e.Path.Length).First().Path);
        entries = entries.Select(e =>
        {
            var norm = NormalizeKeyPath(e.Path);
            if (string.Equals(backupRoot, keyPath, StringComparison.OrdinalIgnoreCase))
                return string.Equals(e.Path, norm, StringComparison.Ordinal) ? e : e with { Path = norm };

            var rel = GetRelativePath(norm, backupRoot);
            var rebased = rel.Length == 0 ? keyPath : $"{keyPath}\\{rel}";
            return e with { Path = rebased };
        }).ToList();

        var original = entries.ToDictionary(k => k.Path, StringComparer.OrdinalIgnoreCase);
        var originalsFlat = entries
            .SelectMany(k => k.Values.Select(v => (k.Path, v)))
            .ToDictionary(x => (x.Path, x.v.Name), x => x.v, new PathNameComparer());

        var current = new List<RegKeySnapshot>();
        using (var key = OpenKey(keyPath, writable: false))
        {
            if (key is not null)
                Capture(key, keyPath, current);
        }

        var currentFlat = current
            .SelectMany(k => k.Values.Select(v => (k.Path, v)))
            .ToDictionary(x => (x.Path, x.v.Name), x => x.v, new PathNameComparer());

        using var root = OpenKey(keyPath, writable: true) ?? CreateKey(keyPath);

        // 0. Ensure all original subkeys exist (even empty ones)
        foreach (var path in original.Keys.OrderBy(p => p.Length))
        {
            var relative = GetRelativePath(path, keyPath);
            if (relative.Length > 0)
            {
                using var _ = GetOrCreateSub(root, relative);
            }
        }

        // 1. Restore changed / deleted values
        foreach (var ((path, name), orig) in originalsFlat)
        {
            if (currentFlat.TryGetValue((path, name), out var now)
                && now.Kind == orig.Kind
                && string.Equals(now.Data, orig.Data, StringComparison.Ordinal))
                continue;

            var relative = GetRelativePath(path, keyPath);
            if (relative.Length == 0)
            {
                RestoreValue(root, orig);
            }
            else
            {
                using var target = GetOrCreateSub(root, relative);
                RestoreValue(target, orig);
            }
        }

        // 2. Delete values that didn't exist before
        foreach (var (path, name) in currentFlat.Keys)
        {
            if (!originalsFlat.ContainsKey((path, name)))
            {
                var relative = GetRelativePath(path, keyPath);
                if (relative.Length == 0)
                {
                    root.DeleteValue(name, throwOnMissingValue: false);
                }
                else
                {
                    using var target = GetOrCreateSub(root, relative);
                    target.DeleteValue(name, throwOnMissingValue: false);
                }
            }
        }

        // 3. Delete subkeys added after backup (deepest first)
        foreach (var path in current.Select(k => k.Path).Except(original.Keys, StringComparer.OrdinalIgnoreCase)
                     .OrderByDescending(p => p.Length))
        {
            var relative = GetRelativePath(path, keyPath);
            if (relative.Length == 0) continue;

            int lastSlash = relative.LastIndexOf('\\');
            var parentRel = lastSlash < 0 ? "" : relative[..lastSlash];
            var leaf = lastSlash < 0 ? relative : relative[(lastSlash + 1)..];
            if (parentRel.Length == 0)
            {
                root.DeleteSubKeyTree(leaf, throwOnMissingSubKey: false);
            }
            else
            {
                using var parent = OpenSub(root, parentRel, writable: true);
                parent?.DeleteSubKeyTree(leaf, throwOnMissingSubKey: false);
            }
        }
    }

    private static string GetRelativePath(string fullPath, string keyPath)
    {
        if (string.Equals(fullPath, keyPath, StringComparison.OrdinalIgnoreCase))
            return "";
        if (fullPath.StartsWith(keyPath + "\\", StringComparison.OrdinalIgnoreCase))
            return fullPath[(keyPath.Length + 1)..];
        throw new InvalidOperationException($"Registry path '{fullPath}' is not under target root '{keyPath}'.");
    }

    private static void DeleteKeyTree(string keyPath)
    {
        keyPath = NormalizeKeyPath(keyPath);
        var (hive, relative) = ParseRoot(keyPath);
        if (string.IsNullOrEmpty(relative))
            throw new InvalidOperationException($"Refusing to delete hive root: {keyPath}");
        hive.DeleteSubKeyTree(relative, throwOnMissingSubKey: false);
    }

    private static string NormalizeKeyPath(string keyPath)
    {
        var trimmed = keyPath.Trim().TrimEnd('\\');
        if (trimmed.StartsWith("HKEY_CURRENT_USER\\", StringComparison.OrdinalIgnoreCase))
            return "HKCU\\" + trimmed["HKEY_CURRENT_USER\\".Length..];
        if (string.Equals(trimmed, "HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase))
            return "HKCU";
        if (trimmed.StartsWith("HKEY_LOCAL_MACHINE\\", StringComparison.OrdinalIgnoreCase))
            return "HKLM\\" + trimmed["HKEY_LOCAL_MACHINE\\".Length..];
        if (string.Equals(trimmed, "HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase))
            return "HKLM";
        if (trimmed.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase))
            return "HKCU\\" + trimmed["HKCU\\".Length..];
        if (string.Equals(trimmed, "HKCU", StringComparison.OrdinalIgnoreCase))
            return "HKCU";
        if (trimmed.StartsWith("HKLM\\", StringComparison.OrdinalIgnoreCase))
            return "HKLM\\" + trimmed["HKLM\\".Length..];
        if (string.Equals(trimmed, "HKLM", StringComparison.OrdinalIgnoreCase))
            return "HKLM";
        return trimmed;
    }

    private static void Capture(RegistryKey key, string path, List<RegKeySnapshot> outKeys)
    {
        var values = key.GetValueNames()
            .Select(n =>
            {
                object? raw = null; RegistryValueKind kind;
                try { kind = key.GetValueKind(n); raw = key.GetValue(n); }
                catch { return null; }
                return new RegValue(n, (int)kind, SnapshotEngine.EncodeValue(raw, kind));
            })
            .Where(v => v is not null)
            .Cast<RegValue>()
            .ToList();
        outKeys.Add(new RegKeySnapshot(path, DateTime.MinValue, values));

        foreach (var sub in key.GetSubKeyNames())
        {
            using var sk = key.OpenSubKey(sub);
            if (sk is not null)
                Capture(sk, $"{path}\\{sub}", outKeys);
        }
    }

    private static void RestoreValue(RegistryKey target, RegValue v)
    {
        var kind = (RegistryValueKind)v.Kind;
        object value = kind switch
        {
            RegistryValueKind.String or RegistryValueKind.ExpandString => v.Data,
            RegistryValueKind.DWord => unchecked((int)long.Parse(v.Data["dword:".Length..], CultureInfo.InvariantCulture)),
            RegistryValueKind.QWord => long.Parse(v.Data["qword:".Length..], CultureInfo.InvariantCulture),
            RegistryValueKind.MultiString => string.IsNullOrEmpty(v.Data) ? Array.Empty<string>() : v.Data.Split('\u0001'),
            RegistryValueKind.Binary => Convert.FromHexString(v.Data["bin:".Length..]),
            RegistryValueKind.None => v.Data.StartsWith("bin:", StringComparison.Ordinal)
                ? Convert.FromHexString(v.Data["bin:".Length..])
                : v.Data,
            _ => v.Data,
        };
        target.SetValue(v.Name, value, kind);
    }

    private static (RegistryKey Hive, string Relative) ParseRoot(string path)
    {
        if (path.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase))
            return (Microsoft.Win32.Registry.CurrentUser, path["HKCU\\".Length..]);
        if (path.StartsWith("HKEY_CURRENT_USER\\", StringComparison.OrdinalIgnoreCase))
            return (Microsoft.Win32.Registry.CurrentUser, path["HKEY_CURRENT_USER\\".Length..]);
        if (path.StartsWith("HKLM\\", StringComparison.OrdinalIgnoreCase))
            return (Microsoft.Win32.Registry.LocalMachine, path["HKLM\\".Length..]);
        if (path.StartsWith("HKEY_LOCAL_MACHINE\\", StringComparison.OrdinalIgnoreCase))
            return (Microsoft.Win32.Registry.LocalMachine, path["HKEY_LOCAL_MACHINE\\".Length..]);
        throw new NotSupportedException($"Unsupported registry hive in path: {path}");
    }

    private static RegistryKey? OpenKey(string path, bool writable)
    {
        var (hive, relative) = ParseRoot(path);
        return hive.OpenSubKey(relative, writable);
    }

    private static RegistryKey CreateKey(string path)
    {
        var (hive, relative) = ParseRoot(path);
        return hive.CreateSubKey(relative, writable: true);
    }

    private static RegistryKey GetOrCreateSub(RegistryKey root, string relative) =>
        OpenSub(root, relative, writable: true) ?? root.CreateSubKey(relative, writable: true);

    private static RegistryKey? OpenSub(RegistryKey root, string relative, bool writable)
    {
        RegistryKey? k = root;
        foreach (var part in relative.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = k.OpenSubKey(part, writable);
            if (k != root) k.Dispose();
            if (next is null) return null;
            k = next;
        }
        return k;
    }

    // ---------------- File Internals ----------------

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: true);
            File.SetLastWriteTimeUtc(destFile, File.GetLastWriteTimeUtc(file));
        }
        foreach (var sub in Directory.EnumerateDirectories(sourceDir))
        {
            var info = new DirectoryInfo(sub);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                continue;
            CopyDirectory(sub, Path.Combine(destDir, info.Name));
        }
    }

    private static void RestoreDirectory(string backupDir, string targetDir)
    {
        if (File.Exists(targetDir))
        {
            ClearReadOnly(targetDir);
            File.Delete(targetDir);
        }
        else if (Directory.Exists(targetDir) && IsReparsePoint(new DirectoryInfo(targetDir)))
        {
            DeleteDirectorySafely(targetDir);
        }
        if (!Directory.Exists(targetDir))
            Directory.CreateDirectory(targetDir);

        var expectedFiles = Directory.EnumerateFiles(backupDir)
            .ToDictionary(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase);
        var expectedDirs = Directory.EnumerateDirectories(backupDir)
            .ToDictionary(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase);

        // Delete files not in backup
        foreach (var existingFile in Directory.EnumerateFiles(targetDir))
        {
            if (!expectedFiles.ContainsKey(Path.GetFileName(existingFile)))
            {
                ClearReadOnly(existingFile);
                File.Delete(existingFile);
            }
        }

        // Delete subdirectories not in backup
        foreach (var existingDir in Directory.EnumerateDirectories(targetDir))
        {
            if (!expectedDirs.ContainsKey(Path.GetFileName(existingDir)))
            {
                DeleteDirectorySafely(existingDir);
            }
        }

        // Restore expected files
        foreach (var (name, srcFile) in expectedFiles)
        {
            if (name is null) continue;
            var dstFile = Path.Combine(targetDir, name);
            if (Directory.Exists(dstFile))
            {
                DeleteDirectorySafely(dstFile);
            }
            else if (File.Exists(dstFile))
            {
                ClearReadOnly(dstFile);
            }
            File.Copy(srcFile, dstFile, overwrite: true);
            File.SetLastWriteTimeUtc(dstFile, File.GetLastWriteTimeUtc(srcFile));
        }

        // Recurse into expected subdirectories
        foreach (var (name, srcSub) in expectedDirs)
        {
            if (name is null) continue;
            RestoreDirectory(srcSub, Path.Combine(targetDir, name));
        }
    }

    private static void ClearReadOnly(string filePath)
    {
        var attrs = File.GetAttributes(filePath);
        if ((attrs & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
    }

    private static bool IsReparsePoint(FileSystemInfo info) =>
        (info.Attributes & FileAttributes.ReparsePoint) != 0;

    private static void ClearReadOnlyRecursive(string dirPath)
    {
        var info = new DirectoryInfo(dirPath);
        if (!info.Exists || IsReparsePoint(info))
            return;

        foreach (var file in info.EnumerateFiles())
            ClearReadOnly(file.FullName);

        foreach (var sub in info.EnumerateDirectories())
        {
            if (!IsReparsePoint(sub))
                ClearReadOnlyRecursive(sub.FullName);
        }
    }

    private static void DeleteDirectorySafely(string dirPath)
    {
        var info = new DirectoryInfo(dirPath);
        if (!info.Exists)
            return;

        if (IsReparsePoint(info))
        {
            ClearReadOnly(dirPath);
            Directory.Delete(dirPath, recursive: false);
            return;
        }

        foreach (var file in info.EnumerateFiles())
        {
            ClearReadOnly(file.FullName);
            file.Delete();
        }

        foreach (var sub in info.EnumerateDirectories())
            DeleteDirectorySafely(sub.FullName);

        ClearReadOnly(dirPath);
        Directory.Delete(dirPath, recursive: false);
    }

    private static string UniquePath(string dir, string stem, string ext)
    {
        var candidate = Path.Combine(dir, stem + ext);
        if (!File.Exists(candidate)) return candidate;
        return Path.Combine(dir, $"{stem}-{Guid.NewGuid().ToString("N")[..6]}{ext}");
    }

    private static string UniqueDirectory(string dir, string stem)
    {
        var candidate = Path.Combine(dir, stem);
        if (!Directory.Exists(candidate)) return candidate;
        return Path.Combine(dir, $"{stem}-{Guid.NewGuid().ToString("N")[..6]}");
    }

    private sealed class PathNameComparer : IEqualityComparer<(string Path, string Name)>
    {
        public bool Equals((string Path, string Name) x, (string Path, string Name) y) =>
            string.Equals(x.Path, y.Path, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Path, string Name) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Path),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
    }
}
