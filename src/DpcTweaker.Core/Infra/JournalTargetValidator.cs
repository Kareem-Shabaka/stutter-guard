using System.Globalization;

namespace DpcTweaker.Core.Infra;

/// <summary>
/// Decides whether a journal entry's target is one Stutter Guard could legitimately have recorded.
/// <para>
/// The journal is data, and on a machine where an unprivileged process can write to the data folder it
/// is untrusted data: a tampered entry names a file to delete, a registry value to write, or a service
/// and task to reconfigure. <c>undo-all.ps1</c> is worse, because it turns those entries into commands
/// that run elevated. This validator is the single boundary both paths go through: the restorer refuses
/// an entry, and the script generator comments it out as <c># REFUSED</c> instead of emitting a command.
/// </para>
/// <para>
/// The allow lists below were built by auditing every <c>RecordOriginal</c> call site in
/// <c>DpcTweaker.Core</c>, so every target this build records is accepted and nothing else is:
/// </para>
/// <list type="bullet">
///   <item><c>reg</c> - only the device class and PnP interrupt keys, the graphics driver overlay key
///   and the two Session Manager keys that the registry tweaks write;</item>
///   <item><c>file</c> - only the app's own data folder and its two installed executables;</item>
///   <item><c>task</c>/<c>task-enabled</c> - a rooted task path with no control characters and no
///   PowerShell metacharacters;</item>
///   <item><c>svc</c> - a Windows service name, letters/digits/underscore/period/dash/space only;</item>
///   <item><c>power</c>, <c>power-active</c>, <c>plan-created</c> - GUIDs;</item>
///   <item><c>devicepower</c> - the literal <c>devices</c>; <c>restorepoint</c> - a drive letter.</item>
/// </list>
/// <para>
/// Deliberately pure: no registry, file system or process access, so every branch is reachable from a
/// test. <see cref="IsAllowedData"/> covers the other half of an entry - the recorded value - because
/// <c>power</c> and <c>power-active</c> write that value into the script unquoted.
/// </para>
/// </summary>
public static class JournalTargetValidator
{
    /// <summary>
    /// Every registry key a Stutter Guard tweak journals as <c>reg</c>. A trailing backslash means
    /// "this key and its subkeys"; no trailing backslash means the key itself and its subkeys too, so
    /// the rule is the same either way: the key must equal the root or sit under it.
    /// </summary>
    private static readonly string[] AllowedRegKeyRoots =
    {
        // Device class keys (GPU/rAF/network advanced properties), e.g.
        // HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-...}\0000
        @"HKLM\SYSTEM\CurrentControlSet\Control\Class",
        // PnP instance keys: interrupt affinity and MSI settings, e.g.
        // HKLM\SYSTEM\CurrentControlSet\Enum\PCI\VEN_...\...\Device Parameters\Interrupt Management\...
        @"HKLM\SYSTEM\CurrentControlSet\Enum",
        // The MPO override remover (DisableOverlays / OverlayTestMode).
        @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers",
        // GlobalTimerResolutionRequests.
        @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel",
        // HiberbootEnabled.
        @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Power",
    };

    /// <summary>Longest task path accepted. Real ones are far shorter; this is only a sanity bound.</summary>
    private const int MaxTaskPathLength = 1024;

    /// <summary>Longest service name Windows allows.</summary>
    private const int MaxServiceNameLength = 256;

    /// <summary>
    /// Test seam, not configuration. The self test points real tweak classes at a throwaway
    /// <c>HKCU\Software\StutterGuardSelfTest</c> hive so it never writes to HKLM, and those entries
    /// still have to revert through this validator. Only the test assembly can set it
    /// (<c>InternalsVisibleTo</c>); shipped code leaves it empty, which keeps the production allow
    /// list exactly the audited HKLM prefixes.
    /// </summary>
    internal static IReadOnlyList<string> TestOnlyRegRoots { get; set; } = Array.Empty<string>();

    /// <summary>
    /// True when a journal entry of this kind may name this target. Fail closed: null, empty, an
    /// unknown kind, or anything outside the audited shapes answers false.
    /// </summary>
    /// <param name="dataDir">
    /// The folder the journal lives in. A <c>file</c> target must resolve strictly inside it (or be one
    /// of the app's two installed executables). Pass the journal's own directory, not a guess.
    /// </param>
    public static bool IsAllowed(string? kind, string? target, string? dataDir)
    {
        if (string.IsNullOrEmpty(kind) || string.IsNullOrEmpty(target)) return false;
        if (HasControlChars(target)) return false;

        return kind switch
        {
            "reg" => IsAllowedReg(target),
            "file" => IsAllowedFile(target, dataDir),
            "task" or "task-enabled" => IsAllowedTaskPath(target),
            "svc" => IsAllowedServiceName(target),
            "power" => IsAllowedPowerTarget(target),
            "power-active" => string.Equals(target, "active", StringComparison.OrdinalIgnoreCase),
            "plan-created" => Guid.TryParse(target, out _),
            "devicepower" => string.Equals(target, "devices", StringComparison.OrdinalIgnoreCase),
            "restorepoint" => IsDriveLetter(target),
            _ => false,
        };
    }

    /// <summary>
    /// True when the recorded value half of an entry is in the shape that kind uses. Separate from
    /// <see cref="IsAllowed"/> because the signature the rest of the code needs is (kind, target,
    /// data-dir) and the value lives in the entry's Data field.
    /// </summary>
    public static bool IsAllowedData(string? kind, string? valueKind, string? data)
    {
        switch (kind)
        {
            case "reg":
                return IsAllowedRegData(valueKind, data);
            case "power":
                // RestorePower and the script both emit this unquoted.
                return data is not null && uint.TryParse(data, NumberStyles.None, CultureInfo.InvariantCulture, out _);
            case "power-active":
                // powercfg /setactive <data>, unquoted.
                return Guid.TryParse(data, out _);
            case "svc":
                return IsAllowedServiceData(data);
            case "restorepoint":
                return data is "0" or "1";
            case "task" or "task-enabled" or "file" or "devicepower" or "plan-created":
                return true;
            default:
                return false;
        }
    }

    // ------------------------------------------------------------------ reg

    private static bool IsAllowedReg(string target)
    {
        // JournalRestorer.SplitRegTarget uses the LAST bar, so the key is everything before it.
        int bar = target.LastIndexOf('|');
        if (bar <= 0 || bar == target.Length - 1) return false;

        string key = target[..bar];
        string name = target[(bar + 1)..];

        if (key.Contains('|')) return false;   // a second separator in the key is not a shape we write
        if (key.Contains(':')) return false;   // no hive re-rooting, no alternate data streams
        if (HasDotDotSegment(key)) return false;
        if (!IsShellSafe(key) || !IsShellSafe(name)) return false;

        if (MatchesAnyRoot(key, AllowedRegKeyRoots)) return true;
        return MatchesAnyRoot(key, TestOnlyRegRoots);
    }

    private static bool MatchesAnyRoot(string key, IReadOnlyList<string> roots)
    {
        foreach (string root in roots)
        {
            if (IsKeyOrChild(key, root)) return true;
        }
        return false;
    }

    private static bool IsAllowedRegData(string? valueKind, string? data)
    {
        // A value that did not exist before: the restorer deletes it and reads neither field.
        if (valueKind is null) return data is null;
        if (data is null) return false;

        switch (valueKind)
        {
            case nameof(Microsoft.Win32.RegistryValueKind.DWord):
                return uint.TryParse(data, NumberStyles.None, CultureInfo.InvariantCulture, out _);
            case nameof(Microsoft.Win32.RegistryValueKind.QWord):
                return ulong.TryParse(data, NumberStyles.None, CultureInfo.InvariantCulture, out _);
            case nameof(Microsoft.Win32.RegistryValueKind.Binary):
                return IsEvenHex(data);
            case nameof(Microsoft.Win32.RegistryValueKind.None):
                // REG_NONE is recorded as even-length hex of its raw bytes (empty = zero-length value),
                // and both RegistryKey.SetValue and the undo script turn that hex into bytes. A non-hex
                // or odd-length record cannot be converted, so refuse it here instead of letting the
                // restorer or script builder throw on it.
                return IsEvenHex(data);
            case nameof(Microsoft.Win32.RegistryValueKind.MultiString):
                // Both the current JSON array and the legacy newline form are read by RegValue; the
                // script quotes every element, so the only requirement is that it parses.
                try
                {
                    _ = RegValue.Deserialize(Microsoft.Win32.RegistryValueKind.MultiString, data);
                    return true;
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException)
                {
                    return false;
                }
            case nameof(Microsoft.Win32.RegistryValueKind.String):
            case nameof(Microsoft.Win32.RegistryValueKind.ExpandString):
                // PowerShellBridge.Quote turns this into one single-quoted literal, so any text is safe.
                return true;
            default:
                return false;   // Unknown/Invalid: this build never records them
        }
    }

    // ------------------------------------------------------------------ file

    private static bool IsAllowedFile(string target, string? dataDir)
    {
        if (HasUnsafeFileSegment(target)) return false;
        if (target.IndexOf('*') >= 0 || target.IndexOf('?') >= 0) return false;

        string full;
        try { full = Path.GetFullPath(target); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        // "name:stream" is an alternate data stream, not the file the journal meant. A drive letter's
        // colon at index 1 is the only one a real path has.
        if (full.Length > 2 && full.IndexOf(':', 2) >= 0) return false;

        if (IsSamePath(full, Paths.InstalledExe) || IsSamePath(full, Paths.InstalledTimerExe)) return true;
        if (string.IsNullOrWhiteSpace(dataDir)) return false;

        string root;
        try { root = Path.GetFullPath(dataDir); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        string trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (IsSamePath(full, trimmedRoot)) return false;   // the folder itself is not a file target
        return full.Length > trimmedRoot.Length &&
               full.StartsWith(trimmedRoot, StringComparison.OrdinalIgnoreCase) &&
               (full[trimmedRoot.Length] == Path.DirectorySeparatorChar ||
                full[trimmedRoot.Length] == Path.AltDirectorySeparatorChar);
    }

    private static bool IsSamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ task

    private static bool IsAllowedTaskPath(string target)
    {
        // A scheduled task path always starts at the root folder and has at least one name.
        if (target.Length < 2 || target[0] != '\\') return false;
        if (target.Length > MaxTaskPathLength) return false;
        if (HasDotDotSegment(target)) return false;
        if (!IsShellSafe(target)) return false;
        return target.TrimEnd('\\').Length > 1;
    }

    // ------------------------------------------------------------------ svc

    private static bool IsAllowedServiceName(string target)
    {
        if (target.Length is < 1 or > MaxServiceNameLength) return false;
        foreach (char c in target)
        {
            bool ok = c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '.' or '-' or ' ';
            if (!ok) return false;
        }
        return true;
    }

    /// <summary>"Start|DelayedAutostart" as <see cref="DpcTweaker.Core.Tweaks.ServiceControl.SplitJournal"/> writes it.</summary>
    private static bool IsAllowedServiceData(string? data)
    {
        if (data is null) return false;
        string[] parts = data.Split('|');
        if (parts.Length is < 1 or > 2) return false;
        if (!uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out _)) return false;
        if (parts.Length == 2 && parts[1].Length > 0 &&
            !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            return false;
        }
        return true;
    }

    // ------------------------------------------------------------------ power / restore point

    private static bool IsAllowedPowerTarget(string target)
    {
        string[] parts = target.Split('|');
        if (parts.Length != 4) return false;
        if (parts[3] != "AC" && parts[3] != "DC") return false;
        return Guid.TryParse(parts[0], out _) && Guid.TryParse(parts[1], out _) && Guid.TryParse(parts[2], out _);
    }

    /// <summary>
    /// <c>C:</c> as RestorePoint records <c>SystemDrive</c>. A trailing separator is tolerated because
    /// the environment variable is allowed to carry one.
    /// </summary>
    private static bool IsDriveLetter(string target)
    {
        string trimmed = target.EndsWith('\\') ? target[..^1] : target;
        return trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':';
    }

    // ------------------------------------------------------------------ shared rules

    /// <summary>True when <paramref name="key"/> equals <paramref name="root"/> or is a subkey of it.</summary>
    private static bool IsKeyOrChild(string key, string root)
    {
        string trimmed = root.TrimEnd('\\');
        if (!key.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase)) return false;
        if (key.Length == trimmed.Length) return true;
        return key[trimmed.Length] == '\\';
    }

    private static bool HasDotDotSegment(string path)
    {
        foreach (string segment in path.Split('\\', '/'))
        {
            if (segment == "..") return true;
        }
        return false;
    }

    /// <summary>
    /// Rejects a file path whose segments are traversal aliases. Win32 trims trailing spaces and dots
    /// from a name before resolving it, so <c>".. "</c> and <c>"..."</c> reach the parent folder even
    /// though <see cref="Path.GetFullPath"/> leaves them alone and the textual containment check would
    /// pass. A segment that becomes empty after that trim is exactly one of those aliases.
    /// </summary>
    private static bool HasUnsafeFileSegment(string path)
    {
        foreach (string segment in path.Split('\\', '/'))
        {
            if (segment.Length == 0) continue;   // a UNC root or a doubled separator
            if (segment.TrimEnd(' ', '.').Length == 0) return true;
        }
        return false;
    }

    private static bool HasControlChars(string s)
    {
        foreach (char c in s)
        {
            if (c < 0x20 || c == 0x7F) return true;
        }
        return false;
    }

    /// <summary>
    /// Characters that end a PowerShell string or start an expression even inside one. Every value is
    /// passed through <see cref="PowerShellBridge.Quote"/>, but a target that never needed to contain
    /// these - no registry key, task path or service name does - is refused rather than argued about.
    /// </summary>
    private static bool IsShellSafe(string s)
    {
        if (HasControlChars(s)) return false;
        foreach (char c in s)
        {
            if (c is '$' or '`' or ';' or '"') return false;
        }
        return true;
    }

    private static bool IsEvenHex(string s)
    {
        if (s.Length % 2 != 0) return false;
        foreach (char c in s)
        {
            if (!Uri.IsHexDigit(c)) return false;
        }
        return true;
    }
}
