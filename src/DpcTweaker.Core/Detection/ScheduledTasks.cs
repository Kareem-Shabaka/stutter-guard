using System.Xml.Linq;
using DpcTweaker.Core.Infra;

namespace DpcTweaker.Core.Detection;

/// <summary>One scheduled task, as read through the Task Scheduler API as administrator.</summary>
public sealed class TaskDetails
{
    public required string Path { get; init; }
    public bool Enabled { get; init; }
    public string State { get; init; } = "";
    public string Author { get; init; } = "";
    public string RunAs { get; init; } = "";
    public List<string> Actions { get; init; } = new();
    public List<string> Triggers { get; init; } = new();
    /// <summary>Has an idle trigger, runs only when idle, or is automatic maintenance.</summary>
    public bool IdleTriggered { get; init; }
    public bool Hidden { get; init; }
    public DateTime? LastRun { get; init; }
    public int? LastResult { get; init; }
    public DateTime? NextRun { get; init; }

    /// <summary>
    /// Why the task's XML couldn't be read, or null when it was. Non-null means every field parsed
    /// out of that XML is blank - nothing was read, so nothing is claimed. <see cref="TaskScanner.Scan"/>
    /// logs the reason and skips the row; only the fields the Task Scheduler API supplied are kept.
    /// </summary>
    public string? UnreadableReason { get; init; }
    public bool Unreadable => UnreadableReason is not null;

    public string Name => NameIn(Path);
    public string Folder => FolderIn(Path);
    public bool IsMicrosoft => Path?.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Last segment of the task path. The COM API can hand back a null path; that is not a name.</summary>
    private static string NameIn(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        int cut = path.LastIndexOf('\\');
        return cut < 0 ? path : path[(cut + 1)..];
    }

    /// <summary>Everything before the last segment, or the library root when there is none.</summary>
    private static string FolderIn(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "\\";
        int cut = path.LastIndexOf('\\');
        return cut <= 0 ? "\\" : path[..cut];
    }

    public string ActionsText => Actions.Count == 0 ? "-" : string.Join(" | ", Actions);
    public string TriggersText => Triggers.Count == 0 ? "on demand" : string.Join(", ", Triggers);
}

public static class TaskScanner
{
    public static List<TaskDetails> Scan() => Scan(TaskSched.ListAll(force: true));

    /// <summary>One scan over a fixed listing, so the skip path can be exercised without the live library.</summary>
    public static List<TaskDetails> Scan(IEnumerable<TaskListing> listings)
    {
        var list = new List<TaskDetails>();
        foreach (var t in listings)
        {
            try
            {
                var task = Parse(t);
                if (task.Unreadable) { Log.Warn($"Couldn't read task {t.Path}: {task.UnreadableReason}"); continue; }
                list.Add(task);
            }
            catch (Exception ex) { Log.Warn($"Couldn't read task {t.Path}: {ex.Message}"); }
        }
        return list.OrderBy(t => t.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Reads author, account, actions and triggers from the task's XML. Public for the tests.
    /// A malformed, empty or hostile document never throws: the row comes back with
    /// <see cref="TaskDetails.UnreadableReason"/> set and everything read from the XML left blank,
    /// so a caller reports "unreadable" instead of an author, an action or an idle flag it never saw.
    /// </summary>
    public static TaskDetails Parse(TaskListing t)
    {
        TaskDetails Unreadable(string reason) => new()
        {
            Path = t.Path,
            Enabled = t.Enabled,
            State = t.State,
            LastRun = t.LastRun,
            LastResult = t.LastResult,
            NextRun = t.NextRun,
            UnreadableReason = reason,
        };

        if (string.IsNullOrWhiteSpace(t.Xml)) return Unreadable("the task has no XML");
        XDocument doc;
        try { doc = XDocument.Parse(t.Xml); }
        catch (Exception ex) { return Unreadable(ex.Message); }
        if (doc.Root is null) return Unreadable("the task XML has no root element");
        // XDocument.Parse accepts a document type declaration, and an entity inside one can expand
        // into the author or the command line shown for the task. Task Scheduler never writes a DTD,
        // so refuse one rather than let a substitution reach a field.
        if (doc.DocumentType is not null) return Unreadable("the task XML declares a DTD");

        XNamespace ns = doc.Root.Name.Namespace;
        XElement? E(XElement? parent, string name) => parent?.Element(ns + name);
        string V(XElement? parent, string name) => E(parent, name)?.Value.Trim() ?? "";

        var root = doc.Root;
        var reg = E(root, "RegistrationInfo");
        var principal = E(E(root, "Principals"), "Principal");
        var settings = E(root, "Settings");

        var actions = new List<string>();
        foreach (var a in E(root, "Actions")?.Elements() ?? Enumerable.Empty<XElement>())
        {
            if (a.Name.LocalName == "Exec") actions.Add((V(a, "Command") + " " + V(a, "Arguments")).Trim());
            else if (a.Name.LocalName == "ComHandler") actions.Add("COM " + V(a, "ClassId"));
            else actions.Add(a.Name.LocalName);
        }

        var triggers = new List<string>();
        bool idle = false;
        foreach (var tr in E(root, "Triggers")?.Elements() ?? Enumerable.Empty<XElement>())
        {
            string n = tr.Name.LocalName.Replace("Trigger", "");
            if (n == "Idle") idle = true;
            if (V(tr, "Enabled") == "false") n += " (off)";
            triggers.Add(n);
        }
        if (V(settings, "RunOnlyIfIdle") == "true") idle = true;
        if (E(settings, "MaintenanceSettings") is not null) { idle = true; triggers.Add("Automatic maintenance"); }

        string runAs = V(principal, "UserId");
        if (runAs.Length == 0) runAs = V(principal, "GroupId");
        runAs = runAs switch
        {
            "S-1-5-18" => "SYSTEM",
            "S-1-5-19" => "LOCAL SERVICE",
            "S-1-5-20" => "NETWORK SERVICE",
            "S-1-5-32-545" => "Users",
            "S-1-5-32-544" => "Administrators",
            _ => runAs,
        };

        return new TaskDetails
        {
            Path = t.Path,
            Enabled = t.Enabled,
            State = t.State,
            Author = V(reg, "Author"),
            RunAs = runAs,
            Actions = actions,
            Triggers = triggers,
            IdleTriggered = idle,
            Hidden = V(settings, "Hidden") == "true",
            LastRun = t.LastRun,
            LastResult = t.LastResult,
            NextRun = t.NextRun,
        };
    }
}
