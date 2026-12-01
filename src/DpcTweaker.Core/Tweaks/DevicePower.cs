namespace DpcTweaker.Core.Tweaks;

using DpcTweaker.Core.Infra;
using DpcTweaker.Core.Detection;

/// <summary>
/// "Allow the computer to turn off this device to save power", for every device:
/// WMI MSPower_DeviceEnable plus PnPCapabilities = 24 on physical network adapters.
/// Same logic as disable-device-powersave.ps1 (which ran on SHABAKA-B4 since Oct 12).
/// "Allow this device to wake the computer" is never touched.
/// </summary>
public static class DevicePower
{
    public static string BackupCsv => Path.Combine(Paths.DevicePowerDir, "backup.csv");

    private static string Header => $"$dir = {PowerShellBridge.Quote(Paths.DevicePowerDir)}\n$backup = {PowerShellBridge.Quote(BackupCsv)}\n";

    public static string ApplyScript => BuildApplyScript(Detector.ReadWindows());

    internal static string BuildApplyScript(WindowsInfo windows) => Header +
        (windows.IsLegacy ? "$legacy = $true\n" : "$legacy = $false\n") + """
        $ErrorActionPreference = 'SilentlyContinue'
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
        $changed = 0; $already = 0; $failed = 0; $bk = @()
        $wmi = @(Get-WmiObject -Namespace root\wmi -Class MSPower_DeviceEnable -ErrorAction $(if ($legacy) { 'Stop' } else { 'SilentlyContinue' }))
        foreach ($d in $wmi) {
            if ($d.Enable -eq $false) { $already++; continue }
            try {
                Set-WmiInstance -InputObject $d -Arguments @{ Enable = $false } -ErrorAction Stop | Out-Null
                $changed++
                $bk += New-Object PSObject -Property @{ Kind = 'wmi'; Id = $d.InstanceName; Old = 'True' }
            } catch { $failed++ }
        }
        $nicClass = 'HKLM:\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}'
        $guids = if ($legacy) {
            # Legacy drivers do not agree on PnPCapabilities; only use their exposed WMI switch.
            @()
        } elseif (Get-Command Get-NetAdapter -ErrorAction SilentlyContinue) {
            Get-NetAdapter -Physical | ForEach-Object { [string]$_.InterfaceGuid }
        } else {
            Get-WmiObject Win32_NetworkAdapter -Filter 'PhysicalAdapter = TRUE' | ForEach-Object { $_.GUID }
        }
        foreach ($guid in @($guids)) {
            if (-not $guid) { continue }
            $key = Get-ChildItem $nicClass | Where-Object { (Get-ItemProperty $_.PSPath).NetCfgInstanceId -eq $guid } | Select-Object -First 1
            if ($key) {
                $old = (Get-ItemProperty $key.PSPath).PnPCapabilities
                if ($old -ne 24) {
                    try {
                        Set-ItemProperty -Path $key.PSPath -Name PnPCapabilities -Type DWord -Value 24 -ErrorAction Stop
                        $bk += New-Object PSObject -Property @{ Kind = 'nic'; Id = $key.PSPath; Old = $(if ($null -eq $old) { '' } else { [string]$old }) }
                        $changed++
                    } catch { $failed++ }
                } else { $already++ }
            }
        }
        # One row per device, ever: this runs at every boot, so a plain append would grow without bound.
        if ($bk.Count -gt 0) {
            $have = @{}
            if (Test-Path $backup) { foreach ($r in @(Import-Csv $backup)) { $have["$($r.Kind)|$($r.Id)"] = $true } }
            $new = @($bk | Where-Object { -not $have.ContainsKey("$($_.Kind)|$($_.Id)") })
            if ($new.Count -gt 0) {
                if (Test-Path $backup) {
                    # Use the saved header order; Export-Csv -Append is not available in PowerShell 2.
                    $fields = ((Get-Content $backup -TotalCount 1) -replace '"', '').Split(',')
                    $new | Select-Object -Property $fields | ConvertTo-Csv -NoTypeInformation | Select-Object -Skip 1 | Add-Content -Path $backup -Encoding UTF8 -ErrorAction Stop
                }
                else { $new | Export-Csv -Path $backup -NoTypeInformation -Encoding UTF8 }
            }
        }
        ConvertTo-SgJson @{ changed = $changed; already = $already; failed = $failed; total = $wmi.Count }
        """;

    public static string RestoreScript => Header + """
        $ErrorActionPreference = 'SilentlyContinue'
        $n = 0
        if (Test-Path $backup) {
            $rows = @(Import-Csv $backup | Sort-Object Kind, Id -Unique)
            $wmi = @(Get-WmiObject -Namespace root\wmi -Class MSPower_DeviceEnable)
            foreach ($r in $rows) {
                if ($r.Kind -eq 'wmi') {
                    $obj = $wmi | Where-Object { $_.InstanceName -eq $r.Id } | Select-Object -First 1
                    if ($obj) { Set-WmiInstance -InputObject $obj -Arguments @{ Enable = $true } -ErrorAction Stop | Out-Null; $n++ }
                } elseif ($r.Kind -eq 'nic') {
                    if ($r.Old -eq '') {
                        if ($null -ne (Get-ItemProperty -LiteralPath $r.Id -Name PnPCapabilities).PnPCapabilities) {
                            Remove-ItemProperty -LiteralPath $r.Id -Name PnPCapabilities -ErrorAction Stop
                        }
                    } else { Set-ItemProperty -LiteralPath $r.Id -Name PnPCapabilities -Type DWord -Value ([int]$r.Old) -ErrorAction Stop }
                    $n++
                }
            }
            Remove-Item $backup -Force
        }
        """;

    private const string QueryScript = """
        $w = @(Get-WmiObject -Namespace root\wmi -Class MSPower_DeviceEnable -ErrorAction Stop)
        ConvertTo-SgJson @{ total = $w.Count; allowed = @($w | Where-Object { $_.Enable -eq $true }).Count }
        """;

    internal static string? NotApplicable(WindowsInfo windows, int? devices) => windows.IsLegacy && devices is not > 0
        ? "No device on this Windows version exposes the WMI power switch, or WMI could not be read." : null;

    internal static void CheckAvailable()
    {
        var windows = Detector.ReadWindows();
        if (windows.IsLegacy && NotApplicable(windows, Query(force: true)?.Total) is { } reason)
            throw new InvalidOperationException(reason);
    }

    public static (int Changed, int Already, int Failed, int Total) ApplyNow()
    {
        CheckAvailable();
        var r = PowerShellBridge.RunJson(ApplyScript, 180_000);
        var result = ((int)(r.Num("changed") ?? 0), (int)(r.Num("already") ?? 0), (int)(r.Num("failed") ?? 0), (int)(r.Num("total") ?? 0));
        Log.Info($"Device power saving: {result.Item1} unticked, {result.Item2} already off, {result.Item3} failed, {result.Item4} devices with the box");
        return result;
    }

    public static int RestoreFromBackup()
    {
        var r = PowerShellBridge.RunJson(RestoreScript + "\nConvertTo-SgJson @{ restored = $n }", 180_000);
        int n = (int)(r.Num("restored") ?? 0);
        Log.Info($"Device power saving restored on {n} devices");
        return n;
    }

    private static readonly object CacheGate = new();
    private static (DateTime When, int Total, int Allowed)? _cache;

    /// <summary>How many devices still allow power-down. Cached for a minute: it costs a PowerShell call.</summary>
    public static (int Total, int Allowed)? Query(bool force = false)
    {
        lock (CacheGate)
        {
            if (!force && _cache is { } c && DateTime.Now - c.When < TimeSpan.FromSeconds(60)) return (c.Total, c.Allowed);
        }
        try
        {
            var r = PowerShellBridge.RunJson(QueryScript, 60_000);
            var v = (DateTime.Now, (int)(r.Num("total") ?? 0), (int)(r.Num("allowed") ?? 0));
            lock (CacheGate) _cache = v;
            return (v.Item2, v.Item3);
        }
        catch (Exception ex)
        {
            Log.Warn("Device power query failed: " + ex.Message);
            return null;
        }
    }

    public static void Invalidate()
    {
        lock (CacheGate) _cache = null;
    }
}
