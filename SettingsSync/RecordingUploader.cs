using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SettingsSync;

/// <summary>
/// Sends finished Combat Recorder recordings and Mit Planner trash logs to a second private repository, so
/// they can be reviewed without this PC. One way: nothing is ever downloaded, changed or deleted.
///   CombatRecorder/logs/2026-12-23_201500_Zone_WHM100.jsonl.gz -> raw/2026-12/(same name)
///   MitPlanner/trashlog/2026-12-23_2015_Zone_WAR.log           -> trash/2026-12/(same name)
/// Off until the settings repository has a file .sync/combat-logs.json: {"repository": "owner/name"} (one
/// place for all PCs; the GitHub App has to be installed on that repository too).
/// GitHub is asked before every upload whether the repository is private; if it isn't, nothing is sent.
/// </summary>
public sealed class RecordingUploader : IDisposable
{
    public const string ConfigPath = ".sync/combat-logs.json";
    /// <summary>In pluginConfigs/SettingsSync: names already on GitHub, one per line. Combat Recorder reads it
    /// and, while it exists, only deletes old recordings that are listed.</summary>
    public const string ListName = "uploaded-recordings.txt";

    private const string Branch = "main";
    /// <summary>Files per commit, one commit a minute: GitHub allows about 80 new items a minute, 500 an hour.</summary>
    private const int PerRun = 30;
    private const long MaxBytes = 50 * 1024 * 1024;

    private readonly string root, listPath;
    private readonly GitHub gh;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly HashSet<string> sent = new(StringComparer.OrdinalIgnoreCase);
    private string? target;
    private DateTime nextLookup = DateTime.MinValue, nextTry = DateTime.MinValue;

    public string Status { get; private set; } = "";
    /// <summary>The recordings repository, or null when none is set.</summary>
    public string? Target => target;

    public RecordingUploader(string pluginConfigsRoot, string ownDir, GitHub? client = null)
    {
        root = pluginConfigsRoot;
        listPath = Path.Combine(ownDir, ListName);
        gh = client ?? new GitHub();
        try { if (File.Exists(listPath)) sent.UnionWith(File.ReadAllLines(listPath).Where(l => l.Length > 0)); }
        catch (Exception e) { Plugin.Log.Warning(e, "Settings Sync: couldn't read the list of sent recordings"); }
    }

    public void Dispose() => gh.Dispose();

    private sealed record Item(string Full, string Name, string RepoPath, bool Compress);

    /// <summary>Called about once a minute while the game runs (background thread). Never throws.</summary>
    public async Task Tick(string token, string settingsRepo, string settingsBranch, string machine, CancellationToken ct)
    {
        if (DateTime.Now < nextTry || !await gate.WaitAsync(0, ct)) return;
        try
        {
            gh.Token = token;
            if (DateTime.Now >= nextLookup) await LookUpTarget(settingsRepo, settingsBranch, ct);
            if (target == null) return;
            var items = Finished(DateTime.Now);
            if (items.Count == 0) return;

            gh.Repo = target;
            if (!await gh.IsPrivate(ct))
            {
                Status = $"Not sending recordings: {target} isn't a private repository.";
                Plugin.Log.Warning("Settings Sync: " + Status);
                nextTry = DateTime.Now.AddMinutes(30);
                return;
            }
            var head = await gh.GetHead(Branch, ct) ?? throw new InvalidOperationException($"{target} has no \"{Branch}\" branch yet (add a README).");
            var there = head.Files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var i in items.Where(i => there.Contains(i.RepoPath))) sent.Add(i.Name);   // copied by hand earlier

            var fresh = items.Where(i => !there.Contains(i.RepoPath)).ToList();
            var entries = new List<KeyValuePair<string, string?>>();
            var names = new List<string>();
            foreach (var i in fresh)
            {
                if (entries.Count >= PerRun) break;
                if (Read(i) is not { } data) continue;   // still being written: next time
                Status = $"Sending {i.Name}...";
                entries.Add(new(i.RepoPath, await gh.CreateBlob(data, ct)));
                names.Add(i.Name);
            }
            if (entries.Count > 0)
            {
                var tree = await gh.CreateTree(head.TreeSha, entries, ct);
                var commit = await gh.CreateCommit($"Recordings from {machine}: {entries.Count} file(s)", tree, head.CommitSha, ct);
                if (!await gh.MoveBranch(Branch, commit, false, ct)) { Status = "Recordings: the repository changed meanwhile, trying again in a minute."; SaveList(); return; }
                sent.UnionWith(names);
                Plugin.Log.Information($"Settings Sync: sent {names.Count} recording(s) to {target}");
            }
            SaveList();
            var left = fresh.Count - names.Count;
            Status = $"Recordings: {(names.Count > 0 ? $"sent {names.Count}" : "up to date")} at {DateTime.Now:t}" + (left > 0 ? $", {left} to go." : ".");
        }
        catch (OperationCanceledException) { /* game closing: the rest goes up next time */ }
        catch (Exception e)
        {
            Status = "Sending recordings failed (trying again in 10 min): " + e.Message;
            Plugin.Log.Warning(e, "Settings Sync: recordings");
            nextTry = DateTime.Now.AddMinutes(10);
        }
        finally { gate.Release(); }
    }

    private async Task LookUpTarget(string settingsRepo, string settingsBranch, CancellationToken ct)
    {
        gh.Repo = settingsRepo;
        var text = await gh.GetText(ConfigPath, settingsBranch, ct);
        var name = text == null ? null : (string?)JsonNode.Parse(text)?["repository"];
        target = name != null && Regex.IsMatch(name.Trim(), @"^[\w.-]+/[\w.-]+$") ? name.Trim() : null;
        nextLookup = DateTime.Now.AddMinutes(30);
        if (target != null) { if (!File.Exists(listPath)) SaveList(); }
        else
        {
            Status = text == null ? "" : $"{ConfigPath} doesn't name a repository (owner/name).";
            if (File.Exists(listPath)) File.Delete(listPath);   // turned off: Combat Recorder goes back to its own limit
        }
    }

    /// <summary>Closed files not sent yet, newest first.</summary>
    private List<Item> Finished(DateTime now)
    {
        var result = new List<Item>();
        void Add(string folder, string pattern, string repoFolder, TimeSpan age, bool compress)
        {
            var dir = Path.Combine(root, folder);
            if (!Directory.Exists(dir)) return;
            foreach (var f in new DirectoryInfo(dir).GetFiles(pattern))
            {
                if (now - f.LastWriteTime < age || f.Length == 0 || f.Length > MaxBytes) continue;
                var name = compress ? f.Name + ".gz" : f.Name;
                if (sent.Contains(name)) continue;
                var m = Regex.Match(name, @"^(\d{4}-\d{2})-\d{2}_");
                if (m.Success) result.Add(new(f.FullName, name, $"{repoFolder}/{m.Groups[1].Value}/{name}", compress));
            }
        }
        Add("CombatRecorder/logs", "*.jsonl.gz", "raw", TimeSpan.FromSeconds(5), false);
        // Left uncompressed when the game crashed mid-duty.
        Add("CombatRecorder/logs", "*.jsonl", "raw", TimeSpan.FromHours(1), true);
        Add("MitPlanner/trashlog", "*.log", "trash", TimeSpan.FromMinutes(10), false);
        return result.OrderByDescending(i => i.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>The file's bytes, or null if a plugin still has it open.</summary>
    private static byte[]? Read(Item i)
    {
        try
        {
            using var fs = new FileStream(i.Full, FileMode.Open, FileAccess.Read, i.Compress || i.Full.EndsWith(".log") ? FileShare.None : FileShare.Read | FileShare.Delete);
            using var ms = new MemoryStream();
            if (i.Compress) { using var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true); fs.CopyTo(gz); }
            else fs.CopyTo(ms);
            return ms.ToArray();
        }
        catch (IOException) { return null; }
    }

    private void SaveList()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(listPath)!);
        var tmp = listPath + ".new";
        File.WriteAllLines(tmp, sent.OrderBy(n => n, StringComparer.Ordinal));
        File.Move(tmp, listPath, true);
    }
}
