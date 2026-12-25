using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;

namespace SettingsSync;

/// <summary>
/// Keeps the patch-day launcher (tools/patchday) installed and current on this PC, so it arrives and
/// updates through Dalamud like the plugin itself (the owner, 2026-12-01). The launcher has to be on disk
/// BEFORE a patch: on patch day Dalamud doesn't load, so nothing can install it then.
///
/// Writes XIVLauncher-PatchDay.ps1 / .cmd / README.md into %AppData%\XIVLauncher\patchday when they
/// differ from the copies built into this plugin. Never touches the launcher's own state.json or
/// patchday.log. Makes a desktop shortcut once (not again if you delete it; there's a button).
/// </summary>
public static class PatchDay
{
    private static readonly string[] Files = { "XIVLauncher-PatchDay.ps1", "XIVLauncher-PatchDay.cmd", "README.md" };
    public const string ShortcutName = "FFXIV (patch-day launcher).lnk";

    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XIVLauncher", "patchday");

    public static string CmdPath => Path.Combine(Folder, "XIVLauncher-PatchDay.cmd");

    public static string ShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), ShortcutName);

    /// <summary>Last result, for the settings tab.</summary>
    public static string Status { get; private set; } = "Not checked yet.";

    /// <summary>Install or update the files. Returns how many files were written.</summary>
    public static int Install()
    {
        Directory.CreateDirectory(Folder);
        var asm = Assembly.GetExecutingAssembly();
        var written = 0;
        foreach (var name in Files)
        {
            using var s = asm.GetManifestResourceStream("PatchDay." + name);
            if (s == null) throw new InvalidOperationException($"{name} isn't built into the plugin.");
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            var bytes = ms.ToArray();
            var path = Path.Combine(Folder, name);
            if (File.Exists(path) && SHA256.HashData(File.ReadAllBytes(path)).SequenceEqual(SHA256.HashData(bytes)))
                continue;
            var tmp = path + ".new";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
            written++;
        }
        Status = written > 0
            ? $"Updated {written} file(s) at {DateTime.Now:yyyy-MM-dd HH:mm}."
            : $"Up to date (checked {DateTime.Now:HH:mm}).";
        return written;
    }

    /// <summary>Desktop shortcut to the launcher, with XIVLauncher's icon.</summary>
    public static void MakeShortcut()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var exe = new[] { Path.Combine(local, "XIVLauncher", "current", "XIVLauncher.exe"), Path.Combine(local, "XIVLauncher", "XIVLauncher.exe") }
            .FirstOrDefault(File.Exists);
        var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("Windows Script Host isn't available.");
        var shell = Activator.CreateInstance(type)!;
        var lnk = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { ShortcutPath })!;
        var lt = lnk.GetType();
        lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { CmdPath });
        lt.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { Folder });
        lt.InvokeMember("WindowStyle", BindingFlags.SetProperty, null, lnk, new object[] { 7 }); // minimized
        lt.InvokeMember("Description", BindingFlags.SetProperty, null, lnk,
            new object[] { "XIVLauncher with the patch-day check (runs Dalamud on safe patches until the official update)" });
        if (exe != null) lt.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { exe + ",0" });
        lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
    }
}
