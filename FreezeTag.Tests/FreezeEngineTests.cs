// Copyright (c) Thanh Duy-Steve Author (@thanhduykx) - original contributions. https://github.com/thanhduykx
using FreezeTag.Core;
using Microsoft.Win32;

namespace FreezeTag.Tests;

public class FreezeEngineTests : IDisposable
{
    private readonly string _regRelRoot = $@"Software\FreezeTagUnitTests_{Guid.NewGuid():N}";
    private string RegKeyPath => $@"HKCU\{_regRelRoot}";
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"FreezeTagTests_{Guid.NewGuid():N}");

    public FreezeEngineTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(_regRelRoot, throwOnMissingSubKey: false); } catch { }
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void BackupKeyAndRestoreKey_RestoresValuesKindsEmptySubkeys_AndDeletesAdded()
    {
        using (var root = Registry.CurrentUser.CreateSubKey(_regRelRoot))
        {
            root.SetValue("Str", "orig", RegistryValueKind.String);
            root.SetValue("Exp", "%TEMP%", RegistryValueKind.ExpandString);
            root.SetValue("DwUnsigned", unchecked((int)2_500_000_000u), RegistryValueKind.DWord);
            root.SetValue("Qw", 134421870173764363L, RegistryValueKind.QWord);
            root.SetValue("Bin", new byte[] { 1, 2, 3, 4 }, RegistryValueKind.Binary);
            root.SetValue("Multi", new[] { "a", "b" }, RegistryValueKind.MultiString);
            root.SetValue("EmptyMulti", Array.Empty<string>(), RegistryValueKind.MultiString);
            root.SetValue("ToDelete", "bye", RegistryValueKind.String);

            using var emptySub = root.CreateSubKey("EmptyOriginalSub");
        }

        var backupDir = Path.Combine(_tempDir, "backups");
        var backup1 = FreezeEngine.BackupKey(RegKeyPath + "\\", backupDir);
        var backup2 = FreezeEngine.BackupKey(RegKeyPath, backupDir);
        Assert.NotEqual(backup1, backup2); // rapid calls must not collide

        // Mutate registry state
        using (var root = Registry.CurrentUser.OpenSubKey(_regRelRoot, writable: true)!)
        {
            root.SetValue("Str", "mutated", RegistryValueKind.String);
            root.SetValue("Exp", "%TEMP%", RegistryValueKind.String); // same data, different kind
            root.SetValue("DwUnsigned", 1, RegistryValueKind.DWord);
            root.SetValue("Qw", 2L, RegistryValueKind.QWord);
            root.SetValue("Bin", new byte[] { 9 }, RegistryValueKind.Binary);
            root.SetValue("Multi", new[] { "x" }, RegistryValueKind.MultiString);
            root.SetValue("EmptyMulti", new[] { "not-empty" }, RegistryValueKind.MultiString);
            root.DeleteValue("ToDelete");
            root.SetValue("NewVal", "added");

            root.DeleteSubKeyTree("EmptyOriginalSub");
            using var addedSub = root.CreateSubKey("AddedSub\\Nested");
            addedSub.SetValue("Foo", "Bar");
            using var addedSub2 = root.CreateSubKey("AddedSub2");
            addedSub2.SetValue("Baz", "Qux");
        }

        FreezeEngine.RestoreKey(RegKeyPath, backup1);

        using (var root = Registry.CurrentUser.OpenSubKey(_regRelRoot, writable: false)!)
        {
            Assert.Equal("orig", root.GetValue("Str"));
            Assert.Equal(RegistryValueKind.ExpandString, root.GetValueKind("Exp"));
            Assert.Equal(unchecked((int)2_500_000_000u), (int)root.GetValue("DwUnsigned")!);
            Assert.Equal(134421870173764363L, (long)root.GetValue("Qw")!);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, (byte[])root.GetValue("Bin")!);
            Assert.Equal(new[] { "a", "b" }, (string[])root.GetValue("Multi")!);
            Assert.Equal(Array.Empty<string>(), (string[])root.GetValue("EmptyMulti")!);
            Assert.Equal("bye", root.GetValue("ToDelete"));
            Assert.Null(root.GetValue("NewVal"));

            using var emptySub = root.OpenSubKey("EmptyOriginalSub");
            Assert.NotNull(emptySub);
            Assert.Null(root.OpenSubKey("AddedSub"));
            Assert.Null(root.OpenSubKey("AddedSub2"));
        }
    }

    [Fact]
    public void BackupBundleAndRestoreBundle_RestoresKeysFilesAndDirectories()
    {
        using (var root = Registry.CurrentUser.CreateSubKey(_regRelRoot))
            root.SetValue("Trial", "2026-01-01");

        var trackedFile = Path.Combine(_tempDir, "license.dat");
        File.WriteAllText(trackedFile, "original-license");
        var origMtime = new DateTime(2025, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(trackedFile, origMtime);

        var nonExistentFile = Path.Combine(_tempDir, "created-later.lic");

        var trackedDir = Path.Combine(_tempDir, "appstate");
        Directory.CreateDirectory(Path.Combine(trackedDir, "sub"));
        File.WriteAllText(Path.Combine(trackedDir, "keep.txt"), "keep-v1");
        File.WriteAllText(Path.Combine(trackedDir, "sub", "nested.txt"), "nested-v1");

        var backupDir = Path.Combine(_tempDir, "bundle-store");
        var bundle = FreezeEngine.BackupBundle(
            new[] { RegKeyPath },
            new[] { trackedFile, nonExistentFile, trackedDir },
            backupDir);

        // Mutate everything
        using (var root = Registry.CurrentUser.OpenSubKey(_regRelRoot, writable: true)!)
            root.SetValue("Trial", "2026-12-31");

        File.WriteAllText(trackedFile, "expired-license");
        File.WriteAllText(nonExistentFile, "created-during-run");
        File.WriteAllText(Path.Combine(trackedDir, "keep.txt"), "mutated");
        File.WriteAllText(Path.Combine(trackedDir, "extra.txt"), "should-be-deleted");
        Directory.CreateDirectory(Path.Combine(trackedDir, "extraDir"));
        File.Delete(Path.Combine(trackedDir, "sub", "nested.txt"));

        // Verify ListBackups sees it
        var backups = FreezeEngine.ListBackups(backupDir);
        Assert.Single(backups);
        Assert.True(backups[0].IsBundle);

        // Restore via RestoreAny
        FreezeEngine.RestoreAny(bundle);

        using (var root = Registry.CurrentUser.OpenSubKey(_regRelRoot, writable: false)!)
            Assert.Equal("2026-01-01", root.GetValue("Trial"));

        Assert.Equal("original-license", File.ReadAllText(trackedFile));
        Assert.Equal(origMtime, File.GetLastWriteTimeUtc(trackedFile));
        Assert.False(File.Exists(nonExistentFile));
        Assert.Equal("keep-v1", File.ReadAllText(Path.Combine(trackedDir, "keep.txt")));
        Assert.Equal("nested-v1", File.ReadAllText(Path.Combine(trackedDir, "sub", "nested.txt")));
        Assert.False(File.Exists(Path.Combine(trackedDir, "extra.txt")));
        Assert.False(Directory.Exists(Path.Combine(trackedDir, "extraDir")));
    }

    [Fact]
    public void BackupBundle_HandlesMissingKey_ReadOnlyFiles_AndTypeCollisions()
    {
        var missingKey = $@"{RegKeyPath}\CreatedLater";
        var trackedDir = Path.Combine(_tempDir, "collide");
        Directory.CreateDirectory(trackedDir);
        var roFile = Path.Combine(trackedDir, "ro.dat");
        File.WriteAllText(roFile, "v1");
        File.SetAttributes(roFile, FileAttributes.ReadOnly);
        var dirToBecomeFile = Path.Combine(trackedDir, "wasDir");
        Directory.CreateDirectory(dirToBecomeFile);
        File.WriteAllText(Path.Combine(dirToBecomeFile, "inner.txt"), "inner");

        var backupDir = Path.Combine(_tempDir, "bundles2");
        var bundle = FreezeEngine.BackupBundle(new[] { missingKey }, new[] { trackedDir }, backupDir);

        // Mutate: create the missing key, overwrite readonly file, replace dir with file, add readonly extra file
        using (var k = Registry.CurrentUser.CreateSubKey($@"{_regRelRoot}\CreatedLater"))
            k.SetValue("Timestamp", "2026-06-01");

        File.SetAttributes(roFile, FileAttributes.Normal);
        File.WriteAllText(roFile, "v2");
        File.SetAttributes(roFile, FileAttributes.ReadOnly);

        Directory.Delete(dirToBecomeFile, recursive: true);
        File.WriteAllText(dirToBecomeFile, "now-a-file");

        var extraRo = Path.Combine(trackedDir, "extra-ro.txt");
        File.WriteAllText(extraRo, "extra");
        File.SetAttributes(extraRo, FileAttributes.ReadOnly);

        FreezeEngine.RestoreBundle(bundle);

        using (var k = Registry.CurrentUser.OpenSubKey($@"{_regRelRoot}\CreatedLater"))
            Assert.Null(k);

        Assert.Equal("v1", File.ReadAllText(roFile));
        Assert.True(Directory.Exists(dirToBecomeFile));
        Assert.Equal("inner", File.ReadAllText(Path.Combine(dirToBecomeFile, "inner.txt")));
        Assert.False(File.Exists(extraRo));
    }

    [Fact]
    public void RestoreAny_RebasesKeyPath_WhenExplicitKeyDiffers()
    {
        var srcRel = $@"{_regRelRoot}\Src";
        var dstRel = $@"{_regRelRoot}\Dst";
        using (var src = Registry.CurrentUser.CreateSubKey(srcRel))
        {
            src.SetValue("Val", "hello");
            using var sub = src.CreateSubKey("Child");
            sub.SetValue("N", 42, RegistryValueKind.DWord);
        }

        var backupFile = FreezeEngine.BackupKey($@"HKCU\{srcRel}", Path.Combine(_tempDir, "regb"));
        FreezeEngine.RestoreAny(backupFile, $@"HKCU\{dstRel}");

        using var dst = Registry.CurrentUser.OpenSubKey(dstRel);
        Assert.NotNull(dst);
        Assert.Equal("hello", dst!.GetValue("Val"));
        using var dstChild = dst.OpenSubKey("Child");
        Assert.NotNull(dstChild);
        Assert.Equal(42, (int)dstChild!.GetValue("N")!);
    }

    [Fact]
    public void BackupKeyAndRestoreKey_CanonicalizesLongHiveNames()
    {
        using (var root = Registry.CurrentUser.CreateSubKey(_regRelRoot))
            root.SetValue("Token", "original");

        var backupDir = Path.Combine(_tempDir, "long-hive");
        var backupFile = FreezeEngine.BackupKey($@"HKEY_CURRENT_USER\{_regRelRoot}\", backupDir);

        using (var root = Registry.CurrentUser.OpenSubKey(_regRelRoot, writable: true)!)
            root.SetValue("Token", "mutated");

        FreezeEngine.RestoreAny(backupFile, $@"hkcu\{_regRelRoot}");

        using (var root = Registry.CurrentUser.OpenSubKey(_regRelRoot, writable: false)!)
            Assert.Equal("original", root.GetValue("Token"));
    }

    [Fact]
    public void RestoreBundle_DoesNotTraverseReparsePoints()
    {
        var externalTarget = Path.Combine(_tempDir, "external-target");
        Directory.CreateDirectory(externalTarget);
        var sentinel = Path.Combine(externalTarget, "sentinel.txt");
        File.WriteAllText(sentinel, "do-not-touch");
        File.SetAttributes(sentinel, FileAttributes.ReadOnly);

        var trackedDir = Path.Combine(_tempDir, "tracked");
        Directory.CreateDirectory(trackedDir);
        File.WriteAllText(Path.Combine(trackedDir, "ok.txt"), "v1");

        var backupDir = Path.Combine(_tempDir, "reparse-bundles");
        var bundle = FreezeEngine.BackupBundle(Array.Empty<string>(), new[] { trackedDir }, backupDir);

        // Create a directory junction inside trackedDir pointing to externalTarget
        var junctionPath = Path.Combine(trackedDir, "extra-junction");
        var cmdExe = Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe";
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = cmdExe,
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{externalTarget}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        })!)
        {
            p.WaitForExit(10_000);
            Assert.Equal(0, p.ExitCode);
        }

        FreezeEngine.RestoreBundle(bundle);

        Assert.False(Directory.Exists(junctionPath));
        Assert.True(File.Exists(sentinel));
        Assert.Equal("do-not-touch", File.ReadAllText(sentinel));
        Assert.True((File.GetAttributes(sentinel) & FileAttributes.ReadOnly) != 0);
    }

    [Fact]
    public void RestoreBundle_ReplacesTargetDirJunction_WithoutTouchingJunctionTarget()
    {
        var externalTarget = Path.Combine(_tempDir, "external-target-dir");
        Directory.CreateDirectory(externalTarget);
        var sentinel = Path.Combine(externalTarget, "sentinel.txt");
        File.WriteAllText(sentinel, "keep-me");
        File.SetAttributes(sentinel, FileAttributes.ReadOnly);

        var trackedDir = Path.Combine(_tempDir, "tracked-root");
        Directory.CreateDirectory(trackedDir);
        File.WriteAllText(Path.Combine(trackedDir, "orig.txt"), "v1");

        var backupDir = Path.Combine(_tempDir, "reparse-root-bundles");
        var bundle = FreezeEngine.BackupBundle(Array.Empty<string>(), new[] { trackedDir }, backupDir);

        // Replace trackedDir itself with a directory junction pointing to externalTarget
        Directory.Delete(trackedDir, recursive: true);
        var cmdExe = Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe";
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = cmdExe,
            Arguments = $"/c mklink /J \"{trackedDir}\" \"{externalTarget}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        })!)
        {
            p.WaitForExit(10_000);
            Assert.Equal(0, p.ExitCode);
        }

        FreezeEngine.RestoreBundle(bundle);

        Assert.True(Directory.Exists(trackedDir));
        Assert.True((new DirectoryInfo(trackedDir).Attributes & FileAttributes.ReparsePoint) == 0);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(trackedDir, "orig.txt")));
        Assert.True(File.Exists(sentinel));
        Assert.Equal("keep-me", File.ReadAllText(sentinel));
        Assert.True((File.GetAttributes(sentinel) & FileAttributes.ReadOnly) != 0);
    }

    [Fact]
    public void PruneBackups_KeepsNewestAndLeavesUnrelatedFiles()
    {
        using (var root = Registry.CurrentUser.CreateSubKey(_regRelRoot))
            root.SetValue("V", "1");

        var backupDir = Path.Combine(_tempDir, "prune-store");
        Directory.CreateDirectory(backupDir);
        var unrelated = Path.Combine(backupDir, "notes.txt");
        File.WriteAllText(unrelated, "keep");

        var b1 = FreezeEngine.BackupKey(RegKeyPath, backupDir);
        Thread.Sleep(20);
        var b2 = FreezeEngine.BackupBundle(new[] { RegKeyPath }, Array.Empty<string>(), backupDir);
        Thread.Sleep(20);
        var b3 = FreezeEngine.BackupKey(RegKeyPath, backupDir);

        var deleted = FreezeEngine.PruneBackups(backupDir, keep: 1);
        Assert.Equal(2, deleted.Count);
        Assert.False(File.Exists(b1));
        Assert.False(Directory.Exists(b2));
        Assert.True(File.Exists(b3));
        Assert.True(File.Exists(unrelated));

        Assert.Throws<ArgumentOutOfRangeException>(() => FreezeEngine.PruneBackups(backupDir, keep: -1));
    }
}
