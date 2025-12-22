// Copyright (c) Thanh Duy-Steve Author (@thanhduykx) - original contributions. https://github.com/thanhduykx
using System.Diagnostics;
using Microsoft.Win32;

namespace FreezeTag.Tests;

public class CliIntegrationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"FreezeTagCli_{Guid.NewGuid():N}");
    private readonly string _regRelRoot = $@"Software\FreezeTagCliTests_{Guid.NewGuid():N}";

    public CliIntegrationTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(_regRelRoot, throwOnMissingSubKey: false); } catch { }
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private (int ExitCode, string StdOut, string StdErr) RunCli(params string[] args)
    {
        var dllPath = Path.Combine(AppContext.BaseDirectory, "freezetag.dll");
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(dllPath);
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        // Isolate backup directory so tests don't pollute user's real %LOCALAPPDATA%\FreezeTag\backups
        psi.Environment["FREEZETAG_BACKUP_DIR"] = Path.Combine(_tempDir, "FreezeTag", "backups");

        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(30_000);
        return (p.ExitCode, stdout, stderr);
    }

    [Fact]
    public void HelpAndInvalidArgs_ReturnExpectedExitCodes()
    {
        var (helpCode, helpOut, _) = RunCli("--help");
        Assert.Equal(0, helpCode);
        Assert.Contains("FreezeTag", helpOut);

        var (scanHelpCode, scanHelpOut, _) = RunCli("scan", "--help");
        Assert.Equal(0, scanHelpCode);
        Assert.Contains("usage: freezetag scan", scanHelpOut);

        var (backupsHelpCode, backupsHelpOut, _) = RunCli("backups", "--help");
        Assert.Equal(0, backupsHelpCode);
        Assert.Contains("usage: freezetag backups", backupsHelpOut);

        var (backupsUnknownCode, _, backupsUnknownErr) = RunCli("backups", "--bogus");
        Assert.Equal(1, backupsUnknownCode);
        Assert.Contains("Unknown option: --bogus", backupsUnknownErr);

        var (backupsBadPruneCode, _, backupsBadPruneErr) = RunCli("backups", "--prune", "-1");
        Assert.Equal(1, backupsBadPruneCode);
        Assert.Contains("Invalid non-negative integer", backupsBadPruneErr);

        var (unknownCode, _, unknownErr) = RunCli("scan", "app.exe", "--bogus");
        Assert.Equal(1, unknownCode);
        Assert.Contains("Unknown option: --bogus", unknownErr);

        var (bothDisabledCode, _, bothDisabledErr) = RunCli("scan", "app.exe", "--no-files", "--no-reg");
        Assert.Equal(1, bothDisabledCode);
        Assert.Contains("Cannot specify both", bothDisabledErr);

        var (noFilesAndDirCode, _, noFilesAndDirErr) = RunCli("scan", "app.exe", "--no-files", "--dir", _tempDir);
        Assert.Equal(1, noFilesAndDirCode);
        Assert.Contains("Cannot specify both --no-files and --dir", noFilesAndDirErr);
    }

    [Fact]
    public void Freeze_WithMissingExe_FailsWithoutCreatingOrphanBackup()
    {
        using (var k = Registry.CurrentUser.CreateSubKey(_regRelRoot))
            k.SetValue("V", "1");

        var (code, _, err) = RunCli("freeze", Path.Combine(_tempDir, "nope.exe"), "--key", $@"HKCU\{_regRelRoot}");
        Assert.Equal(1, code);
        Assert.Contains("Executable not found", err);

        var backupRoot = Path.Combine(_tempDir, "FreezeTag", "backups");
        Assert.False(Directory.Exists(backupRoot));
    }

    [Fact]
    public void FreezeNoRestore_ThenRestoreCommand_RollsBackRegistryAndFile()
    {
        using (var k = Registry.CurrentUser.CreateSubKey(_regRelRoot))
            k.SetValue("State", "initial");

        var trackedFile = Path.Combine(_tempDir, "trial.dat");
        File.WriteAllText(trackedFile, "v1");

        // Use cmd.exe /c to mutate the tracked file, and --no-restore so we can test `restore` CLI explicitly
        var cmdExe = Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe";
        var (freezeCode, freezeOut, freezeErr) = RunCli(
            "freeze", cmdExe,
            "--args", $"/c echo mutated>\"{trackedFile}\"",
            "--key", $@"HKCU\{_regRelRoot}",
            "--file", trackedFile,
            "--no-restore");

        Assert.True(freezeCode == 0, $"freeze failed: {freezeErr}");
        Assert.Contains("--no-restore set", freezeOut);
        Assert.StartsWith("mutated", File.ReadAllText(trackedFile));

        // Mutate registry too, then verify `backups` lists it and `restore` rolls both back
        using (var k = Registry.CurrentUser.OpenSubKey(_regRelRoot, writable: true)!)
            k.SetValue("State", "mutated");

        var (backupsCode, backupsOut, _) = RunCli("backups");
        Assert.Equal(0, backupsCode);
        Assert.Contains("(bundle)", backupsOut);

        var bundleDir = Directory.GetDirectories(Path.Combine(_tempDir, "FreezeTag", "backups"), "bundle-*").Single();
        var (restoreCode, restoreOut, restoreErr) = RunCli("restore", bundleDir);
        Assert.True(restoreCode == 0, $"restore failed: {restoreErr}");
        Assert.Contains("restored from", restoreOut);

        Assert.Equal("v1", File.ReadAllText(trackedFile));
        using (var k = Registry.CurrentUser.OpenSubKey(_regRelRoot, writable: false)!)
            Assert.Equal("initial", k.GetValue("State"));
    }

    [Fact]
    public void Scan_WithDirOption_ScopesFileScanAndWritesReports()
    {
        var scopedDir = Path.Combine(_tempDir, "scoped");
        Directory.CreateDirectory(scopedDir);
        var createdFile = Path.Combine(scopedDir, "trial_expire.txt");
        var mdOut = Path.Combine(_tempDir, "report.md");
        var jsonOut = Path.Combine(_tempDir, "report.json");

        var cmdExe = Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe";
        var (code, stdout, stderr) = RunCli(
            "scan", cmdExe,
            "--args", $"/c echo 2026-12-31>\"{createdFile}\"",
            "--no-reg",
            "--dir", scopedDir,
            "--out", mdOut,
            "--json", jsonOut);

        Assert.True(code == 0, $"scan failed: {stderr}");
        Assert.Contains("1 changes", stdout);
        Assert.True(File.Exists(mdOut));
        Assert.True(File.Exists(jsonOut));
        Assert.Contains("trial_expire.txt", File.ReadAllText(mdOut));
        Assert.Contains("trial_expire.txt", File.ReadAllText(jsonOut));
    }

    [Fact]
    public void Scan_WithMultipleDirOptions_DetectsFilesInNewlyCreatedDir()
    {
        var dir1 = Path.Combine(_tempDir, "dir1");
        Directory.CreateDirectory(dir1);
        var dir2 = Path.Combine(_tempDir, "dir2-created-later");
        var file1 = Path.Combine(dir1, "a.txt");
        var file2 = Path.Combine(dir2, "b.txt");
        var mdOut = Path.Combine(_tempDir, "multi-dir.md");

        var cmdExe = Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe";
        var (code, stdout, stderr) = RunCli(
            "scan", cmdExe,
            "--args", $"/c echo one>\"{file1}\" & mkdir \"{dir2}\" & echo two>\"{file2}\"",
            "--no-reg",
            "--dir", dir1,
            "--dir", dir2,
            "--out", mdOut);

        Assert.True(code == 0, $"scan failed: {stderr}");
        Assert.Contains("2 changes", stdout);
        var report = File.ReadAllText(mdOut);
        Assert.Contains("a.txt", report);
        Assert.Contains("b.txt", report);
    }

    [Fact]
    public void Backups_Prune_DeletesOldBackups()
    {
        using (var k = Registry.CurrentUser.CreateSubKey(_regRelRoot))
            k.SetValue("State", "initial");

        var cmdExe = Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe";
        var (c1, _, e1) = RunCli("freeze", cmdExe, "--args", "/c exit 0", "--key", $@"HKCU\{_regRelRoot}", "--no-restore");
        Assert.True(c1 == 0, e1);
        Thread.Sleep(20);
        var (c2, _, e2) = RunCli("freeze", cmdExe, "--args", "/c exit 0", "--key", $@"HKCU\{_regRelRoot}", "--no-restore");
        Assert.True(c2 == 0, e2);

        var (pruneCode, pruneOut, pruneErr) = RunCli("backups", "--prune", "1");
        Assert.True(pruneCode == 0, pruneErr);
        Assert.Contains("Pruned 1 old backup(s)", pruneOut);

        var backupRoot = Path.Combine(_tempDir, "FreezeTag", "backups");
        Assert.Single(Directory.GetDirectories(backupRoot, "bundle-*"));
    }
}
