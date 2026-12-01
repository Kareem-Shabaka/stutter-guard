namespace DpcTweaker.Core.Infra;

/// <summary>Where the app keeps its data. Settable so tests can redirect it.</summary>
public static class Paths
{
    public const string AppName = "Stutter Guard";
    public const string ExeName = "StutterGuard.exe";
    public const string TimerExeName = "DpcTimerRes.exe";

    public static string LegacyDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DPC Latency Tweaker");

    public static string DataDir { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppName);

    public static string InstallDir { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), AppName);

    public static string JournalFile => Path.Combine(DataDir, "journal.json");
    public static string BackupsDir => Path.Combine(DataDir, "Backups");
    public static string LogsDir => Path.Combine(DataDir, "logs");
    public static string DevicePowerDir => Path.Combine(DataDir, "device-power");
    public static string UndoAllScript => Path.Combine(DataDir, "undo-all.ps1");
    public static string InstalledExe => Path.Combine(InstallDir, ExeName);
    public static string InstalledTimerExe => Path.Combine(InstallDir, TimerExeName);

    /// <summary>
    /// Creates the data folder and the folders under it. The data folder and Backups go through
    /// <see cref="DataDirSecurity.EnsureHardenedDataDir"/>, which refuses a symlinked or junctioned
    /// path and, when this process is elevated on a real system path, limits write access to SYSTEM
    /// and Administrators. journal.json decides which files and registry values are reverted, so an
    /// unprivileged account must not be able to write it or swap the folder for a link.
    /// </summary>
    public static void EnsureDataDirs()
    {
        // Read before hardening creates the folder, or the migration check below is always false.
        bool newInstall = !Directory.Exists(DataDir);

        DataDirSecurity.EnsureHardenedDataDir(DataDir);

        if (newInstall && Directory.Exists(LegacyDataDir))
        {
            try
            {
                foreach (var dir in Directory.GetDirectories(LegacyDataDir, "*", SearchOption.AllDirectories))
                    Directory.CreateDirectory(dir.Replace(LegacyDataDir, DataDir));
                foreach (var file in Directory.GetFiles(LegacyDataDir, "*.*", SearchOption.AllDirectories))
                    File.Copy(file, file.Replace(LegacyDataDir, DataDir), true);
            }
            catch { }
        }

        DataDirSecurity.EnsureHardenedDataDir(BackupsDir);
        Directory.CreateDirectory(LogsDir);
    }
}
