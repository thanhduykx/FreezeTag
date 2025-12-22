// Copyright (c) Thanh Duy-Steve Author (@thanhduykx) - original contributions. https://github.com/thanhduykx
using System.Diagnostics;
using FreezeTag.Core;

var commands = new Dictionary<string, Func<string[], int>>(StringComparer.OrdinalIgnoreCase)
{
    ["scan"] = RunScan,
    ["freeze"] = RunFreeze,
    ["wrap"] = RunWrap,
    ["restore"] = RunRestore,
    ["backups"] = RunBackups,
    ["help"] = _ => { PrintHelp(); return 0; },
    ["--help"] = _ => { PrintHelp(); return 0; },
    ["-h"] = _ => { PrintHelp(); return 0; },
};

if (args.Length == 0 || !commands.TryGetValue(args[0], out var cmd))
{
    PrintHelp();
    return 1;
}
try
{
    return cmd(args[1..]);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"error: {ex.Message}");
    return 1;
}

// ---------------- scan ----------------

static int RunScan(string[] args)
{
    if (args.Length < 1 || args[0] is "--help" or "-h")
    {
        Console.WriteLine("usage: freezetag scan <exe> [--args \"...\"] [--out report.md] [--json report.json] [--timeout 120] [--no-files] [--no-reg] [--dir path]... [--ignore name]... [--runs 1]");
        return args.Length < 1 ? 1 : 0;
    }

    string exe = args[0], appArgs = "", outFile = "", jsonFile = "";
    int timeoutSec = 120, runs = 1;
    bool includeFiles = true, includeReg = true;
    var fileRoots = new List<string>();
    var extraIgnore = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    for (int i = 1; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--args":
                appArgs = RequireArg(args, ref i, "--args");
                break;
            case "--out":
                outFile = RequireArg(args, ref i, "--out");
                break;
            case "--json":
                jsonFile = RequireArg(args, ref i, "--json");
                break;
            case "--timeout":
                timeoutSec = ParsePositiveInt(RequireArg(args, ref i, "--timeout"), "--timeout");
                break;
            case "--runs":
                runs = ParsePositiveInt(RequireArg(args, ref i, "--runs"), "--runs");
                break;
            case "--no-files":
                includeFiles = false;
                break;
            case "--no-reg":
                includeReg = false;
                break;
            case "--dir":
                fileRoots.Add(Path.GetFullPath(RequireArg(args, ref i, "--dir")));
                break;
            case "--ignore":
                extraIgnore.Add(RequireArg(args, ref i, "--ignore"));
                break;
            default:
                throw new ArgumentException($"Unknown option: {args[i]}");
        }
    }

    if (!includeFiles && !includeReg)
        throw new ArgumentException("Cannot specify both --no-files and --no-reg.");
    if (!includeFiles && fileRoots.Count > 0)
        throw new ArgumentException("Cannot specify both --no-files and --dir.");

    var fullExe = ValidateExe(exe);
    var opts = new SnapshotOptions(
        IncludeRegistry: includeReg,
        IncludeFiles: includeFiles,
        FileRoots: fileRoots.Count > 0 ? fileRoots : null,
        ExtraIgnoreNames: extraIgnore.Count > 0 ? extraIgnore : null);

    Console.WriteLine("[snapshot] before run 1…");
    var first = SnapshotEngine.Capture(opts);
    var previous = first;
    var runDiffs = new List<List<Change>>();
    var last = first;

    for (int run = 1; run <= runs; run++)
    {
        if (run > 1)
            Console.WriteLine($"[snapshot] before run {run}…");
        Console.WriteLine($"[run] {fullExe} {appArgs} (run {run}/{runs})".TrimEnd());
        using (var p = Start(fullExe, appArgs))
        {
            if (!p.WaitForExit(TimeSpan.FromSeconds(timeoutSec)))
                Console.Error.WriteLine($"[warn] app still running after {timeoutSec}s (run {run}) — close it before trusting results.");
        }

        Console.WriteLine("[snapshot] after…");
        last = SnapshotEngine.Capture(opts);
        runDiffs.Add(DiffEngine.Diff(previous, last));
        previous = last;
    }

    // runs==1 keeps v1 behavior; runs>=2 splits periodic writers from first-run-only changes.
    List<Change> all;
    List<ScoredChange> scored;
    if (runs == 1)
    {
        all = runDiffs[0];
        scored = DiffEngine.Score(all);
    }
    else
    {
        var everyRun = DiffEngine.Intersect(runDiffs);
        var firstRunOnly = DiffEngine.FirstRunOnly(runDiffs);
        all = everyRun.Concat(firstRunOnly).ToList();
        scored = DiffEngine.Score(everyRun).Concat(DiffEngine.Score(firstRunOnly)).ToList();
        Console.WriteLine($"[analysis] every-run: {everyRun.Count}, first-run-only: {firstRunOnly.Count}");
    }

    outFile = string.IsNullOrEmpty(outFile)
        ? Path.Combine(Directory.GetCurrentDirectory(), $"{Path.GetFileNameWithoutExtension(exe)}-freezetag.md")
        : Path.GetFullPath(outFile);

    ReportWriter.Write(outFile, exe, first, last, all, scored);
    if (!string.IsNullOrEmpty(jsonFile))
        ReportWriter.WriteJson(Path.GetFullPath(jsonFile), exe, first, last, all, scored);

    Console.WriteLine($"[done] {all.Count} changes; report: {outFile}");
    if (!string.IsNullOrEmpty(jsonFile))
        Console.WriteLine($"[done] json: {Path.GetFullPath(jsonFile)}");
    Console.WriteLine();
    Console.WriteLine("Top suspicious changes:");
    foreach (var s in scored.Take(5))
        Console.WriteLine($"  [{s.Score,3}] {s.Change.Location}  ({string.Join(", ", s.Reasons)})");
    return 0;
}

// ---------------- freeze ----------------

static int RunFreeze(string[] args)
{
    if (args.Length < 1 || args[0] is "--help" or "-h")
    {
        Console.WriteLine("usage: freezetag freeze <exe> [--key HKCU\\Software\\Vendor]... [--file path]... [--args \"...\"] [--timeout 600] [--no-restore] [--date yyyy-MM-dd]");
        return args.Length < 1 ? 1 : 0;
    }

    string exe = args[0], appArgs = "";
    var keyPaths = new List<string>();
    var filePaths = new List<string>();
    int timeoutSec = 600;
    bool noRestore = false;
    DateTime? freezeDate = null;

    for (int i = 1; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--args":
                appArgs = RequireArg(args, ref i, "--args");
                break;
            case "--key":
                keyPaths.Add(RequireArg(args, ref i, "--key"));
                break;
            case "--file":
            case "--dir":
                filePaths.Add(RequireArg(args, ref i, args[i]));
                break;
            case "--timeout":
                timeoutSec = ParsePositiveInt(RequireArg(args, ref i, "--timeout"), "--timeout");
                break;
            case "--no-restore":
                noRestore = true;
                break;
            case "--date":
                freezeDate = DateTime.Parse(RequireArg(args, ref i, "--date"));
                break;
            default:
                throw new ArgumentException($"Unknown option: {args[i]}");
        }
    }

    if (keyPaths.Count == 0 && filePaths.Count == 0)
    {
        Console.Error.WriteLine("error: at least one --key or --file/--dir is required (identified via `scan`)");
        return 1;
    }

    var fullExe = ValidateExe(exe);
    var dllPath = freezeDate is null ? null : Injector.LocateHookDll();

    var backupDir = DefaultBackupDir();
    foreach (var k in keyPaths)
        Console.WriteLine($"[backup] key: {k}");
    foreach (var f in filePaths)
        Console.WriteLine($"[backup] path: {f}");

    var bundle = FreezeEngine.BackupBundle(keyPaths, filePaths, backupDir);
    Console.WriteLine($"[backup] saved: {bundle}");

    int exit;
    if (freezeDate is DateTime date)
    {
        long ft = DateTime.SpecifyKind(date, DateTimeKind.Local).ToFileTime();
        Console.WriteLine($"[freeze] clock pinned to {date:yyyy-MM-dd} (hook: {dllPath})");
        var hProcess = Injector.LaunchFrozen(fullExe, appArgs, ft, dllPath!);
        var (exitCode, timedOut) = Injector.WaitFrozen(hProcess, timeoutSec);
        if (timedOut)
            Console.Error.WriteLine($"[warn] app still running after {timeoutSec}s.");
        exit = timedOut ? 0 : exitCode;
    }
    else
    {
        using (var p = Start(fullExe, appArgs))
        {
            if (!p.WaitForExit(TimeSpan.FromSeconds(timeoutSec)))
                Console.Error.WriteLine($"[warn] app still running after {timeoutSec}s.");
            exit = p.HasExited ? p.ExitCode : 0;
        }
    }

    if (noRestore)
    {
        Console.WriteLine($"[skip] --no-restore set; backup kept at {bundle}");
        return exit;
    }

    Console.WriteLine("[restore] rolling back…");
    FreezeEngine.RestoreBundle(bundle);
    Console.WriteLine("[restore] done — app's state writes were rolled back.");
    return exit;
}

// ---------------- wrap ----------------

static int RunWrap(string[] args)
{
    if (args.Length < 1 || args[0] is "--help" or "-h")
    {
        Console.WriteLine("usage: freezetag wrap <exe> --date yyyy-MM-dd [--args \"...\"] [--timeout 600]");
        return args.Length < 1 ? 1 : 0;
    }

    string exe = args[0], appArgs = "";
    int timeoutSec = 600;
    DateTime? freezeDate = null;

    for (int i = 1; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--args":
                appArgs = RequireArg(args, ref i, "--args");
                break;
            case "--date":
                freezeDate = DateTime.Parse(RequireArg(args, ref i, "--date"));
                break;
            case "--timeout":
                timeoutSec = ParsePositiveInt(RequireArg(args, ref i, "--timeout"), "--timeout");
                break;
            default:
                throw new ArgumentException($"Unknown option: {args[i]}");
        }
    }

    if (freezeDate is null)
    {
        Console.Error.WriteLine("error: --date is required (e.g. --date 2026-01-01)");
        return 1;
    }

    var fullExe = ValidateExe(exe);
    var dllPath = Injector.LocateHookDll();
    long ft = DateTime.SpecifyKind(freezeDate.Value, DateTimeKind.Local).ToFileTime();
    Console.WriteLine($"[wrap] clock pinned to {freezeDate:yyyy-MM-dd} (hook: {dllPath})");

    var hProcess = Injector.LaunchFrozen(fullExe, appArgs, ft, dllPath);
    var (exitCode, timedOut) = Injector.WaitFrozen(hProcess, timeoutSec);
    if (timedOut)
        Console.Error.WriteLine($"[warn] app still running after {timeoutSec}s.");
    return timedOut ? 0 : exitCode;
}

// ---------------- restore ----------------

static int RunRestore(string[] args)
{
    if (args.Length < 1 || args[0] is "--help" or "-h")
    {
        Console.WriteLine("usage: freezetag restore <backup-path> [--key HKCU\\Software\\Vendor]");
        return args.Length < 1 ? 1 : 0;
    }

    string backupPath = Path.GetFullPath(args[0]);
    string? keyPath = null;
    for (int i = 1; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--key":
                keyPath = RequireArg(args, ref i, "--key");
                break;
            default:
                throw new ArgumentException($"Unknown option: {args[i]}");
        }
    }

    FreezeEngine.RestoreAny(backupPath, keyPath);
    Console.WriteLine($"[restore] restored from {backupPath}");
    return 0;
}

// ---------------- backups ----------------

static int RunBackups(string[] args)
{
    int? pruneKeep = null;
    for (int i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--help":
            case "-h":
                Console.WriteLine("usage: freezetag backups [--prune <keep>]");
                return 0;
            case "--prune":
                pruneKeep = ParseNonNegativeInt(RequireArg(args, ref i, "--prune"), "--prune");
                break;
            default:
                throw new ArgumentException($"Unknown option: {args[i]}");
        }
    }

    var dir = DefaultBackupDir();
    if (pruneKeep is int keep)
    {
        var deleted = FreezeEngine.PruneBackups(dir, keep);
        foreach (var p in deleted)
            Console.WriteLine($"  [pruned] {p}");
        Console.WriteLine($"Pruned {deleted.Count} old backup(s) (kept up to {keep}).");
        return 0;
    }

    var list = FreezeEngine.ListBackups(dir);
    if (list.Count == 0)
    {
        Console.WriteLine($"No backups found in {dir}");
        return 0;
    }

    Console.WriteLine($"Backups in {dir}:");
    foreach (var b in list)
    {
        var kind = b.IsBundle ? "bundle" : "reg";
        Console.WriteLine($"  [{b.CreatedAtUtc:u}] ({kind}) {b.Path}");
        foreach (var t in b.Targets)
            Console.WriteLine($"      target: {t}");
    }
    return 0;
}

// ---------------- helpers ----------------

static string DefaultBackupDir() =>
    Environment.GetEnvironmentVariable("FREEZETAG_BACKUP_DIR") is { Length: > 0 } custom
        ? Path.GetFullPath(custom)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FreezeTag", "backups");

static string RequireArg(string[] args, ref int i, string flag)
{
    if (i + 1 >= args.Length)
        throw new ArgumentException($"Missing value for {flag}");
    return args[++i];
}

static int ParsePositiveInt(string raw, string flag)
{
    if (!int.TryParse(raw, out int val) || val <= 0)
        throw new ArgumentException($"Invalid positive integer for {flag}: {raw}");
    return val;
}

static int ParseNonNegativeInt(string raw, string flag)
{
    if (!int.TryParse(raw, out int val) || val < 0)
        throw new ArgumentException($"Invalid non-negative integer for {flag}: {raw}");
    return val;
}

static string ValidateExe(string exe)
{
    var fullExe = Path.GetFullPath(exe);
    if (!File.Exists(fullExe))
        throw new FileNotFoundException($"Executable not found: {fullExe}");
    return fullExe;
}

static Process Start(string fullExe, string appArgs)
{
    var psi = new ProcessStartInfo
    {
        FileName = fullExe,
        Arguments = appArgs,
        UseShellExecute = false,
    };
    return Process.Start(psi) ?? throw new InvalidOperationException("failed to start process");
}

static void PrintHelp()
{
    Console.WriteLine("""
        FreezeTag — find (and freeze) where trial apps store their time.

        commands:
          scan    <exe> [--args "..."] [--out report.md] [--json report.json]
                        [--timeout 120] [--no-files] [--no-reg] [--dir path]... [--ignore name]...
                        [--runs 2]
                  Runs the app N times (default 1), diffs HKCU\Software + %APPDATA%/%LOCALAPPDATA%
                  (or --dir), ranks time-like changes, writes a markdown (and optional JSON) report.
                  With --runs 2+: changes seen in every run are separated from first-run-only ones.

          freeze  <exe> [--key HKCU\Software\Vendor]... [--file path]...
                        [--args "..."] [--timeout 600] [--no-restore] [--date yyyy-MM-dd]
                  Backs up the target registry keys and/or files/directories,
                  runs the app, and restores them on exit.
                  With --date, also pins the app's clock (IAT time hook) to that day.

          wrap    <exe> --date yyyy-MM-dd [--args "..."] [--timeout 600]
                  Runs the app with its clock frozen to the given date (no rollback).

          restore <backup-path> [--key HKCU\Software\Vendor]
                  Manually restores a saved backup file or bundle directory.

          backups [--prune <keep>]
                  Lists saved backups in %LOCALAPPDATA%\FreezeTag\backups, or prunes old ones.
        """);
}
