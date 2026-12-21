// Copyright (c) Thanh Duy-Steve Author (@thanhduykx) - original contributions. https://github.com/thanhduykx
using System.Text;
using System.Text.Json;

namespace FreezeTag.Core;

public static class ReportWriter
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static void Write(string path, string exeName, Snapshot before, Snapshot after,
        IReadOnlyList<Change> all, IReadOnlyList<ScoredChange> scored)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# FreezeTag report — `{exeName}`");
        sb.AppendLine();
        sb.AppendLine($"- Observed run: {before.TakenAtUtc:u} → {after.TakenAtUtc:u}");
        sb.AppendLine($"- Total changes: **{all.Count}** (registry + files)");
        sb.AppendLine();

        sb.AppendLine("## 🕐 Most suspicious (likely time sinks)");
        sb.AppendLine();
        var top = scored.Take(10).ToList();
        if (top.Count == 0)
        {
            sb.AppendLine("_No time-like changes detected. The app may store state online or elsewhere._");
            sb.AppendLine();
        }
        else
        {
            foreach (var s in top)
            {
                sb.AppendLine($"### [{s.Score}] {s.Change.Location}");
                foreach (var r in s.Reasons)
                    sb.AppendLine($"- reason: {r}");
                sb.AppendLine($"- detail: {Describe(s.Change)}");
                sb.AppendLine();
            }

            var suggestedArgs = SuggestFreezeArgs(top);
            if (!string.IsNullOrEmpty(suggestedArgs))
            {
                sb.AppendLine("## 🧊 Suggested freeze command");
                sb.AppendLine();
                sb.AppendLine("```powershell");
                sb.AppendLine($"freezetag freeze \"{exeName}\" {suggestedArgs}");
                sb.AppendLine("```");
                sb.AppendLine();
            }
        }

        sb.AppendLine("## Full diff");
        sb.AppendLine();
        foreach (var c in all)
            sb.AppendLine($"- {DescribeWithLocation(c)}");

        File.WriteAllText(path, sb.ToString());
    }

    public static void WriteJson(string path, string exeName, Snapshot before, Snapshot after,
        IReadOnlyList<Change> all, IReadOnlyList<ScoredChange> scored)
    {
        var payload = new
        {
            exe = exeName,
            observedBeforeUtc = before.TakenAtUtc,
            observedAfterUtc = after.TakenAtUtc,
            totalChanges = all.Count,
            topSuspicious = scored.Take(20).Select(s => new
            {
                score = s.Score,
                location = s.Change.Location,
                kind = s.Change.GetType().Name,
                reasons = s.Reasons.Select(r => r.ToString()),
                detail = Describe(s.Change),
            }),
            changes = all.Select(c => new
            {
                kind = c.GetType().Name,
                location = c.Location,
                detail = Describe(c),
            }),
        };
        File.WriteAllText(path, JsonSerializer.Serialize(payload, JsonOpts));
    }

    public static string SuggestFreezeArgs(IReadOnlyList<ScoredChange> top)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var s in top.Where(x => x.Score >= 20))
        {
            switch (s.Change)
            {
                case Change.RegKeyAdded k:
                    keys.Add(k.Path);
                    break;
                case Change.RegValueAdded a:
                    keys.Add(a.KeyPath);
                    break;
                case Change.RegValueChanged v:
                    keys.Add(v.KeyPath);
                    break;
                case Change.RegValueRemoved r:
                    keys.Add(r.KeyPath);
                    break;
                case Change.FileAdded f:
                    files.Add(f.Path);
                    break;
                case Change.FileChanged f2:
                    files.Add(f2.Path);
                    break;
            }
        }

        // Collapse child registry keys if a parent key is already present, then take distinct keys (max 3)
        var collapsedKeys = new List<string>();
        foreach (var k in keys.OrderBy(x => x.Length))
        {
            if (collapsedKeys.Any(p => k.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase)))
                continue;
            collapsedKeys.Add(k);
        }

        var parts = new List<string>();
        foreach (var k in collapsedKeys.Take(3))
            parts.Add($"--key \"{k}\"");
        foreach (var f in files.Take(3))
            parts.Add($"--file \"{f}\"");

        return string.Join(" ", parts);
    }

    private static string DescribeWithLocation(Change c) => c switch
    {
        Change.RegValueAdded v => $"value added: `{v.KeyPath}\\{v.Name}` = {Trim(v.NewData)}",
        Change.RegValueRemoved v => $"value removed: `{v.KeyPath}\\{v.Name}` (was {Trim(v.OldData)})",
        Change.RegValueChanged v => $"value changed: `{v.KeyPath}\\{v.Name}`: {Trim(v.OldData)} → {Trim(v.NewData)}",
        _ => Describe(c),
    };

    private static string Describe(Change c) => c switch
    {
        Change.RegKeyAdded k => $"registry key added: {k.Path}",
        Change.RegKeyRemoved k => $"registry key removed: {k.Path}",
        Change.RegValueAdded v => $"value added: {v.Name} = {Trim(v.NewData)}",
        Change.RegValueRemoved v => $"value removed: {v.Name} (was {Trim(v.OldData)})",
        Change.RegValueChanged v => $"value changed: {v.Name}: {Trim(v.OldData)} → {Trim(v.NewData)}",
        Change.FileAdded f => $"file added: {f.Path}",
        Change.FileRemoved f => $"file removed: {f.Path}",
        Change.FileChanged f => $"file changed: {f.Path} ({f.OldSize} → {f.NewSize} bytes)",
        _ => c.ToString(),
    };

    private static string Trim(string s) => s.Length <= 80 ? s : s[..77] + "...";
}
