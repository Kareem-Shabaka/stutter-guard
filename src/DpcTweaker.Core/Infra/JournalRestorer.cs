using System.Globalization;
using System.Text;
using DpcTweaker.Core.Detection;
using DpcTweaker.Core.Native;
using DpcTweaker.Core.Tweaks;
using Microsoft.Win32;

namespace DpcTweaker.Core.Infra;

/// <summary>Puts recorded before-states back, per tweak or all at once.</summary>
public static class JournalRestorer
{
    public static void RestoreTweak(Journal journal, string tweakId)
    {
        var entries = journal.OriginalsFor(tweakId).Reverse().ToList();
        string dataDir = JournalDir(journal);
        var errors = new List<string>();
        foreach (var e in entries)
        {
            try { Restore(e, dataDir); }
            catch (Exception ex) { errors.Add(ex.Message); Log.Error($"Revert {tweakId} {e.Kind} {e.Target}: {ex.Message}"); }
        }
        if (errors.Count > 0) throw new InvalidOperationException(string.Join(" ", errors));
        journal.ClearTweak(tweakId);
        journal.Flush();
        Log.Info("Reverted " + tweakId);
    }

    /// <summary>Restores the oldest recorded state of every target, newest change first.</summary>
    public static (int Restored, List<string> Errors) RestoreAll(Journal journal)
    {
        var errors = new List<string>();
        string dataDir = JournalDir(journal);
        int ok = 0;
        foreach (var e in journal.OldestPerTarget())
        {
            try { Restore(e, dataDir); ok++; }
            catch (Exception ex) { errors.Add($"{e.Kind} {e.Target}: {ex.Message}"); }
        }
        if (errors.Count == 0)
        {
            // A journal that failed to load has no idea what is still changed. Clearing it
            // (and the undo script built from it) would destroy the only record that is left.
            if (journal.ClearAll())
            {
                journal.Flush();
            }
            else
            {
                errors.Add("The journal couldn't be read when the app started, so nothing was cleared and undo-all.ps1 was left as it was. Restore from a backup set (Backups\\), then use Recover or delete journal.json by hand.");
            }
        }
        Log.Info($"Revert all: {ok} restored, {errors.Count} failed");
        return (ok, errors);
    }

    /// <summary>
    /// Puts one recorded before-state back.
    /// <para>
    /// The entry comes from journal.json, which is untrusted data: on a machine where the data folder
    /// was writable it may name any file, registry key, service or task. Every entry is therefore
    /// checked by <see cref="JournalTargetValidator"/> first and refused with an error naming it -
    /// nothing is deleted, written or run - unless it is a target this app records.
    /// </para>
    /// </summary>
    /// <param name="dataDir">The journal's folder, for deciding whether a <c>file</c> target is inside it.</param>
    public static void Restore(JournalEntry e, string? dataDir = null)
    {
        string folder = dataDir ?? Paths.DataDir;
        if (!JournalTargetValidator.IsAllowed(e.Kind, e.Target, folder) ||
            !JournalTargetValidator.IsAllowedData(e.Kind, e.ValueKind, e.Data))
        {
            throw new InvalidOperationException(
                $"Refused journal entry ({Comment(e.Kind)} {Comment(e.Target)}): it is not a target Stutter " +
                "Guard records, so nothing was changed. Delete journal.json and restore from a backup set.");
        }

        switch (e.Kind)
        {
            case "reg":
                RestoreReg(e);
                break;
            case "power":
                RestorePower(e);
                break;
            case "power-active":
                if (Guid.TryParse(e.Data, out var active) && PowerApi.Exists(active)) PowerApi.SetActive(active);
                break;
            case "plan-created":
                if (Guid.TryParse(e.Target, out var plan) && PowerApi.Exists(plan))
                {
                    if (PowerApi.GetActive() == plan) PowerApi.SetActive(PowerApi.Balanced);
                    PowerApi.Delete(plan);
                }
                break;
            case "task":
                if (TaskSched.Query(e.Target).Exists) TaskSched.Delete(e.Target);
                break;
            case "file":
                // Never act through a reparse point: a link at the recorded name would make the
                // deletion (or its failure) about something other than the file the journal meant.
                if (!e.Existed && File.Exists(e.Target))
                {
                    DataDirSecurity.EnsureNotReparsePoint(e.Target, "The recorded file");
                    File.Delete(e.Target);
                }
                break;
            case "devicepower":
                DevicePower.RestoreFromBackup();
                break;
            case "svc":
            {
                var (start, delayed) = ServiceControl.SplitJournal(e.Data);
                var t = StartTypes.FromRegistry(start, delayed);
                if (t is StartType.Auto or StartType.AutoDelayed
                    or StartType.Manual or StartType.Disabled
                    && RegistryOps.KeyExists(@"HKLM\SYSTEM\CurrentControlSet\Services\" + e.Target))
                {
                    ServiceControl.SetStart(e.Target, t);
                    // sc.exe writes Start only: put the second half of the pair back as well.
                    ServiceControl.RestoreDelayedAutostart(e.Target, delayed);
                }
                break;
            }
            case "task-enabled":
                if (e.Data == "1" && TaskSched.Query(e.Target).Exists) TaskSched.SetEnabled(e.Target, true);
                break;
            case "restorepoint":
                // Target = drive, Data = "1" when the app turned System Protection on for it.
                if (e.Data == "1") RestorePoint.DisableProtection(e.Target);
                break;
            default:
                Log.Warn("Unknown journal entry kind: " + e.Kind);
                break;
        }
    }

    private static (string Key, string Name) SplitRegTarget(string target)
    {
        int bar = target.LastIndexOf('|');
        return (target[..bar], target[(bar + 1)..]);
    }

    private static void RestoreReg(JournalEntry e)
    {
        var (key, name) = SplitRegTarget(e.Target);
        if (e.Existed && e.ValueKind is not null && e.Data is not null)
        {
            var kind = Enum.Parse<RegistryValueKind>(e.ValueKind);
            RegistryOps.Write(key, name, kind, RegValue.Deserialize(kind, e.Data));
        }
        else
        {
            RegistryOps.DeleteValue(key, name);
        }
    }

    public static string PowerTarget(Guid scheme, Guid sub, Guid setting, bool dc) =>
        $"{scheme}|{sub}|{setting}|{(dc ? "DC" : "AC")}";

    private static void RestorePower(JournalEntry e)
    {
        var parts = e.Target.Split('|');
        var scheme = Guid.Parse(parts[0]);
        var sub = Guid.Parse(parts[1]);
        var setting = Guid.Parse(parts[2]);
        bool dc = parts[3] == "DC";
        if (!PowerApi.Exists(scheme) || e.Data is null) return;
        uint value = uint.Parse(e.Data, CultureInfo.InvariantCulture);
        if (dc) PowerApi.WriteDc(scheme, sub, setting, value);
        else PowerApi.WriteAc(scheme, sub, setting, value);
        if (PowerApi.GetActive() == scheme) PowerApi.SetActive(scheme);
    }

    // ------------------------------------------------------------------ undo-all.ps1

    /// <summary>The folder the journal's file targets are checked against.</summary>
    private static string JournalDir(Journal journal)
    {
        try
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(journal.FilePath));
            return string.IsNullOrEmpty(dir) ? Paths.DataDir : dir;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Paths.DataDir;
        }
    }

    /// <summary>
    /// One line of comment text. Journal fields are attacker-controlled, and a newline inside a
    /// comment would end the comment and start a command, so control characters become spaces.
    /// </summary>
    private static string Comment(string? text) =>
        text is null ? "" : new string(text.Select(c => c < 0x20 || c == 0x7F ? ' ' : c).ToArray());

    /// <summary>A PowerShell script that undoes everything in the journal, without the app.</summary>
    public static string BuildUndoScript(Journal journal)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Stutter Guard - undo script, generated " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        sb.AppendLine("# Undoes every change the app recorded. Run as administrator (also works in Safe Mode), then restart.");
        sb.AppendLine("$ErrorActionPreference = 'Continue'");
        sb.AppendLine("$p = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())");
        sb.AppendLine("if (-not $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { Start-Process powershell.exe -Verb RunAs -ArgumentList \"-NoProfile -ExecutionPolicy Bypass -File `\"$PSCommandPath`\"\"; exit }");
        sb.AppendLine("function RegSet($path, $name, $type, $value) { if (-not (Test-Path -LiteralPath $path)) { New-Item -LiteralPath $path -Force | Out-Null }; New-ItemProperty -LiteralPath $path -Name $name -PropertyType $type -Value $value -Force | Out-Null; Write-Host \"restored $name\" }");
        sb.AppendLine("function RegDel($path, $name) { Remove-ItemProperty -LiteralPath $path -Name $name -ErrorAction SilentlyContinue; Write-Host \"removed $name\" }");
        sb.AppendLine();

        string dataDir = JournalDir(journal);
        foreach (var e in journal.OldestPerTarget())
        {
            // journal.json is untrusted input. Only a target in a shape this app records is turned
            // into a command; anything else is commented out in full, so a tampered journal cannot
            // smuggle a command into a script the user runs as administrator.
            if (!JournalTargetValidator.IsAllowed(e.Kind, e.Target, dataDir) ||
                !JournalTargetValidator.IsAllowedData(e.Kind, e.ValueKind, e.Data))
            {
                sb.AppendLine("# " + Comment(e.TweakId));
                sb.AppendLine("# REFUSED (disallowed target): " + Comment(e.Kind + " " + e.Target));
                continue;
            }

            sb.AppendLine("# " + Comment(e.TweakId));
            switch (e.Kind)
            {
                case "reg":
                {
                    var (key, name) = SplitRegTarget(e.Target);
                    string path = PowerShellBridge.Quote("Registry::" + RegistryOps.LongForm(key));
                    if (e.Existed && e.ValueKind is not null && e.Data is not null)
                        sb.AppendLine($"RegSet {path} {PowerShellBridge.Quote(name)} '{PsType(e.ValueKind)}' {PsValue(e.ValueKind, e.Data)}");
                    else
                        sb.AppendLine($"RegDel {path} {PowerShellBridge.Quote(name)}");
                    break;
                }
                case "power":
                {
                    var parts = e.Target.Split('|');
                    string verb = parts[3] == "DC" ? "/setdcvalueindex" : "/setacvalueindex";
                    sb.AppendLine($"powercfg {verb} {parts[0]} {parts[1]} {parts[2]} {e.Data}");
                    sb.AppendLine($"if ((powercfg /getactivescheme) -match '{parts[0]}') {{ powercfg /setactive {parts[0]} }}");
                    break;
                }
                case "power-active":
                    sb.AppendLine($"powercfg /setactive {e.Data}");
                    break;
                case "plan-created":
                    sb.AppendLine($"if ((powercfg /getactivescheme) -match '{e.Target}') {{ powercfg /setactive {PowerApi.Balanced} }}");
                    sb.AppendLine($"powercfg /delete {e.Target}");
                    break;
                case "task":
                    sb.AppendLine($"schtasks /Delete /TN {PowerShellBridge.Quote(e.Target)} /F");
                    break;
                case "file":
                    if (!e.Existed) sb.AppendLine($"Remove-Item -LiteralPath {PowerShellBridge.Quote(e.Target)} -Force -ErrorAction SilentlyContinue");
                    break;
                case "devicepower":
                    sb.AppendLine(DevicePower.RestoreScript);
                    break;
                case "svc":
                {
                    var (start, delayed) = ServiceControl.SplitJournal(e.Data);
                    var t = StartTypes.FromRegistry(start, delayed);
                    if (t is StartType.Auto or StartType.AutoDelayed
                        or StartType.Manual or StartType.Disabled)
                    {
                        sb.AppendLine($"sc.exe config {PowerShellBridge.Quote(e.Target)} start= {StartTypes.ScWord(t)}");
                        // sc.exe doesn't touch DelayedAutostart, so restore that value separately:
                        // a service that was "auto, delayed" would otherwise come back plain auto.
                        string svcKey = PowerShellBridge.Quote("Registry::" +
                            RegistryOps.LongForm(@"HKLM\SYSTEM\CurrentControlSet\Services\" + e.Target));
                        if (delayed is null) sb.AppendLine($"RegDel {svcKey} 'DelayedAutostart'");
                        else sb.AppendLine($"RegSet {svcKey} 'DelayedAutostart' 'DWord' {unchecked((int)delayed.Value)}");
                    }
                    break;
                }
                case "task-enabled":
                    if (e.Data == "1") sb.AppendLine($"schtasks /Change /TN {PowerShellBridge.Quote(e.Target)} /ENABLE");
                    break;
                case "restorepoint":
                    if (e.Data == "1")
                    {
                        sb.AppendLine($"# System Protection was off on {e.Target} before the app turned it on.");
                        sb.AppendLine($"Disable-ComputerRestore -Drive {PowerShellBridge.Quote(e.Target + "\\")} -ErrorAction SilentlyContinue");
                    }
                    break;
            }
        }
        sb.AppendLine();
        sb.AppendLine("Write-Host 'Done. Restart Windows to finish.'");
        sb.AppendLine("Read-Host 'Press Enter to close'");
        return sb.ToString();
    }

    public static void WriteUndoScripts(Journal journal, BackupSet? backup)
    {
        try
        {
            // The folder and the script it holds are part of the trusted set: a link at either name
            // could redirect the write, and an unprivileged folder gives an attacker the script itself.
            DataDirSecurity.EnsureHardenedDataDir(Paths.DataDir);
            DataDirSecurity.EnsureNotReparsePoint(Paths.UndoAllScript, "undo-all.ps1");

            // The undo script is the only way back when the app can't run. If the journal
            // failed to load, what we have in memory is empty, and rewriting the script
            // from it would replace a good restore path with a no-op.
            if (journal.IsDegraded && journal.EntryCount == 0 && IsNonEmptyFile(Paths.UndoAllScript))
            {
                Log.Warn("undo-all.ps1 left untouched: the journal couldn't be read at startup, so regenerating it would lose the restore script.");
                return;
            }

            string script = BuildUndoScript(journal);
            WriteAtomic(Paths.UndoAllScript, script);
            if (backup is not null)
                WriteAtomic(Path.Combine(backup.Folder, "undo.ps1"), script);
        }
        catch (Exception ex)
        {
            Log.Warn("Couldn't write undo.ps1: " + ex.Message);
        }
    }

    private static bool IsNonEmptyFile(string path)
    {
        try { return File.Exists(path) && new FileInfo(path).Length > 0; }
        catch { return false; }
    }

    /// <summary>Temp file, then swap: a crash mid-write leaves the previous script in place.</summary>
    private static void WriteAtomic(string path, string text)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        File.Move(tmp, path, overwrite: true);
    }

    private static string PsType(string valueKind) => valueKind switch
    {
        nameof(RegistryValueKind.DWord) => "DWord",
        nameof(RegistryValueKind.QWord) => "QWord",
        nameof(RegistryValueKind.Binary) => "Binary",
        nameof(RegistryValueKind.None) => "Binary",
        nameof(RegistryValueKind.MultiString) => "MultiString",
        nameof(RegistryValueKind.ExpandString) => "ExpandString",
        _ => "String",
    };

    private static string PsValue(string valueKind, string data) => valueKind switch
    {
        nameof(RegistryValueKind.DWord) => DwordLiteral(data),
        nameof(RegistryValueKind.QWord) => QwordLiteral(data),
        nameof(RegistryValueKind.Binary) => BinaryLiteral(data),
        nameof(RegistryValueKind.None) => BinaryLiteral(data),
        nameof(RegistryValueKind.MultiString) => "@(" + string.Join(",", ((string[])RegValue.Deserialize(RegistryValueKind.MultiString, data)).Select(PowerShellBridge.Quote)) + ")",
        _ => PowerShellBridge.Quote(data),
    };

    private static string DwordLiteral(string data) =>
        uint.TryParse(data, NumberStyles.None, CultureInfo.InvariantCulture, out uint value)
            ? unchecked((int)value).ToString(CultureInfo.InvariantCulture)
            : PowerShellBridge.Quote(data);

    private static string QwordLiteral(string data) =>
        ulong.TryParse(data, NumberStyles.None, CultureInfo.InvariantCulture, out ulong value)
            ? unchecked((long)value).ToString(CultureInfo.InvariantCulture)
            : PowerShellBridge.Quote(data);

    private static string BinaryLiteral(string data)
    {
        if (data.Length == 0) return "([byte[]]@())";
        try
        {
            return "([byte[]](" + string.Join(",", Convert.FromHexString(data).Select(b => "0x" + b.ToString("X2"))) + "))";
        }
        catch (FormatException)
        {
            // JournalTargetValidator refuses malformed Binary/REG_NONE data before this, but keep a
            // direct call from throwing: quote the raw text safely rather than crash script generation.
            return PowerShellBridge.Quote(data);
        }
    }
}