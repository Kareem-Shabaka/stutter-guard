using System.Security.AccessControl;
using System.Security.Principal;

namespace DpcTweaker.Core.Infra;

/// <summary>
/// Guards the folder the app keeps its write-ahead journal and its undo script in.
/// <para>
/// The journal is read by an administrator-level process and decides which files are deleted, which
/// registry values are written and which commands <c>undo-all.ps1</c> runs. On a default
/// <c>C:\ProgramData</c> folder, <c>CREATOR OWNER</c> and <c>Users</c> can be granted write access to
/// objects they create, so an unprivileged process could plant a symlink or a crafted
/// <c>journal.json</c> that the app then trusts. Two defences live here:
/// </para>
/// <list type="bullet">
///   <item>a reparse point (symbolic link or junction) anywhere on the data folder, the Backups
///   subfolder, <c>journal.json</c> or <c>undo-all.ps1</c> is refused before it is read or written;</item>
///   <item>on a real system path, an elevated process replaces the folder's inherited ACL with one
///   that grants FullControl to SYSTEM and Administrators only, and resets the owner to
///   Administrators.</item>
/// </list>
/// <para>
/// The ACL step is skipped for paths under <see cref="Path.GetTempPath"/> and for unelevated
/// processes, so the self tests (which redirect <see cref="Paths.DataDir"/> into a temp folder and
/// normally run as an ordinary user) never try to change a live ACL.
/// </para>
/// </summary>
public static class DataDirSecurity
{
    /// <summary>Full path of the process-visible temp folder, without a trailing separator.</summary>
    private static string TempRoot => TrimSeparators(Path.GetFullPath(Path.GetTempPath()));

    /// <summary>
    /// True when <paramref name="path"/> exists and is a symbolic link, junction, or any other
    /// reparse point. A missing path answers false: there is nothing to traverse yet.
    /// </summary>
    public static bool IsReparsePoint(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            return (attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
    }

    /// <summary>
    /// Refuses a path that is a reparse point. Called before the journal or the undo script is read
    /// or written, so a link planted at that name can never redirect either file.
    /// </summary>
    /// <exception cref="InvalidOperationException">The path is a reparse point.</exception>
    public static void EnsureNotReparsePoint(string path, string what)
    {
        if (!IsReparsePoint(path)) return;
        throw new InvalidOperationException(
            $"{what} is a reparse point (symbolic link or junction): {path}. Stutter Guard refuses to " +
            "read or write through it. Remove the link, or delete it and let the app recreate its data folder.");
    }

    /// <summary>
    /// Makes <paramref name="dir"/> safe to write the journal into: creates it when missing, refuses
    /// it when it is (or contains) a reparse point, and hardens its ACL when this is an elevated
    /// process working on a real system path.
    /// </summary>
    /// <exception cref="InvalidOperationException">The path is a reparse point or a file.</exception>
    public static void EnsureHardenedDataDir(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            throw new ArgumentException("A data folder path is required.", nameof(dir));

        string full = TrimSeparators(Path.GetFullPath(dir));
        EnsureNotReparsePoint(full, "The data folder");

        if (File.Exists(full))
            throw new InvalidOperationException(
                "The data folder path is a file, not a folder: " + full + ". Stutter Guard will not use it.");

        if (!Directory.Exists(full))
        {
            Directory.CreateDirectory(full);
            // CreateDirectory follows a link in the parent, so re-check the result: a race could have
            // swapped the folder for a junction between the check above and the create.
            EnsureNotReparsePoint(full, "The data folder");
        }

        if (!ShouldSecure(full)) return;
        HardenAcl(full);
    }

    /// <summary>
    /// True when the ACL step applies: Windows, an elevated process, and a path that is not under the
    /// temp folder. Temp folders are excluded because the tests point the data dir at one, and an
    /// unelevated test run must not fail on a permission it cannot have.
    /// </summary>
    private static bool ShouldSecure(string fullDir)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (!IsElevated()) return false;
        string temp = TempRoot;
        return !(string.Equals(fullDir, temp, StringComparison.OrdinalIgnoreCase) || IsUnder(fullDir, temp));
    }

    private static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Replace the inherited ACL with SYSTEM + Administrators FullControl (container and object
    /// inherit), and make Administrators the owner. Idempotent: an already hardened folder is left
    /// untouched.
    /// </summary>
    private static void HardenAcl(string dir)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Stutter Guard only runs on Windows.");

        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var info = new DirectoryInfo(dir);
        DirectorySecurity security = info.GetAccessControl();

        if (IsHardened(security, system, admins)) return;

        // isProtected: stop inheriting from ProgramData. preserveInheritance: false drops the inherited
        // ACEs instead of copying them in, so nothing from the parent survives.
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (FileSystemAccessRule rule in
                 security.GetAccessRules(includeExplicit: true, includeInherited: false, targetType: typeof(SecurityIdentifier)))
        {
            security.RemoveAccessRule(rule);
        }

        // Only these two principals, only FullControl. The file itself keeps its own ACL: inheriting
        // from this folder is what grants SYSTEM and Administrators access to journal.json.
        var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit,
            PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, inherit,
            PropagationFlags.None, AccessControlType.Allow));

        // A different owner can always hand the folder back to itself (WRITE_DAC is implicit for the
        // owner), so the owner has to be Administrators as well.
        security.SetOwner(admins);
        info.SetAccessControl(security);
        Log.Info("Hardened the data folder ACL (SYSTEM + Administrators FullControl): " + dir);
    }

    /// <summary>
    /// True when the folder is already protected, owned by Administrators, and its explicit rules are
    /// exactly an allow-FullControl for SYSTEM and one for Administrators.
    /// </summary>
    private static bool IsHardened(DirectorySecurity security, SecurityIdentifier system, SecurityIdentifier admins)
    {
        if (!security.AreAccessRulesProtected) return false;

        SecurityIdentifier? owner;
        try { owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier; }
        catch { return false; }
        if (owner is null || !owner.Equals(admins)) return false;

        bool sawSystem = false;
        bool sawAdmins = false;
        foreach (FileSystemAccessRule rule in
                 security.GetAccessRules(includeExplicit: true, includeInherited: false, targetType: typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow) return false;
            if ((rule.FileSystemRights & FileSystemRights.FullControl) != FileSystemRights.FullControl) return false;
            if (rule.IdentityReference is not SecurityIdentifier sid) return false;
            if (sid.Equals(system)) { sawSystem = true; continue; }
            if (sid.Equals(admins)) { sawAdmins = true; continue; }
            return false;
        }
        return sawSystem && sawAdmins;
    }

    private static string TrimSeparators(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>True when <paramref name="path"/> is inside <paramref name="root"/> (not equal to it).</summary>
    private static bool IsUnder(string path, string root)
    {
        if (root.Length == 0) return false;
        return path.Length > root.Length &&
               path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
               (path[root.Length] == Path.DirectorySeparatorChar || path[root.Length] == Path.AltDirectorySeparatorChar);
    }
}
