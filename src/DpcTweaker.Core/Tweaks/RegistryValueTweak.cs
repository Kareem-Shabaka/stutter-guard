using DpcTweaker.Core.Infra;
using DpcTweaker.Core.Model;
using Microsoft.Win32;

namespace DpcTweaker.Core.Tweaks;

/// <summary>
/// The registry reads and writes one value row performs. It exists as a seam only so the self-test can
/// drive <see cref="RegistryValueTweak.Apply"/> - record, write, mark, read back - without a live key;
/// every production path gets <see cref="RegistryValueIo"/>, which is <see cref="RegistryOps"/> unchanged.
/// </summary>
internal interface IRegistryValueIo
{
    RegValue Read(string keyPath, string name);
    void Write(string keyPath, string name, RegistryValueKind kind, object value);
    void DeleteValue(string keyPath, string name);
}

/// <summary>The real one: the live registry, through <see cref="RegistryOps"/>.</summary>
internal sealed class RegistryValueIo : IRegistryValueIo
{
    public static readonly RegistryValueIo Instance = new();

    public RegValue Read(string keyPath, string name) => RegistryOps.Read(keyPath, name);
    public void Write(string keyPath, string name, RegistryValueKind kind, object value) => RegistryOps.Write(keyPath, name, kind, value);
    public void DeleteValue(string keyPath, string name) => RegistryOps.DeleteValue(keyPath, name);
}

/// <summary>One registry value set to a target (or removed), with journal + .reg backup.</summary>
public sealed class RegistryValueTweak : TweakBase
{
    private readonly Func<string?>? _notApplicable;
    private readonly IRegistryValueIo _io;

    public RegistryValueTweak(TweakInfo info, Journal journal, string keyPath, string name,
        RegistryValueKind kind, object? target, Func<string?>? notApplicable = null)
        : this(info, journal, keyPath, name, kind, target, notApplicable, null)
    {
    }

    internal RegistryValueTweak(TweakInfo info, Journal journal, string keyPath, string name,
        RegistryValueKind kind, object? target, Func<string?>? notApplicable, IRegistryValueIo? io)
        : base(info, journal)
    {
        KeyPath = keyPath;
        Name = name;
        Kind = kind;
        Target = target;
        _notApplicable = notApplicable;
        _io = io ?? RegistryValueIo.Instance;
    }

    public string KeyPath { get; }
    public string Name { get; }
    public RegistryValueKind Kind { get; }

    /// <summary>The value to write, or null to remove the value.</summary>
    public object? Target { get; }

    public bool RemoveMode => Target is null;

    public string TargetDisplay => RemoveMode
        ? "(not set)"
        : new RegValue(true, Kind, Target).Display;

    public bool Matches(RegValue v)
    {
        if (RemoveMode) return !v.Exists;
        if (!v.Exists) return false;
        return Kind switch
        {
            RegistryValueKind.DWord => v.Kind == RegistryValueKind.DWord && v.AsDword() == new RegValue(true, Kind, Target).AsDword(),
            RegistryValueKind.QWord => v.Kind == RegistryValueKind.QWord && v.AsQword() == new RegValue(true, Kind, Target).AsQword(),
            _ => string.Equals(v.Serialize(), new RegValue(true, Kind, Target).Serialize(), StringComparison.Ordinal),
        };
    }

    protected override Probe Read()
    {
        var cur = _io.Read(KeyPath, Name);
        string? na = _notApplicable?.Invoke();
        return new Probe(Matches(cur), cur.Display, TargetDisplay, na);
    }

    public override void Apply(TweakContext ctx)
    {
        string? na = _notApplicable?.Invoke();
        if (na is not null) throw new InvalidOperationException(na);

        ctx.Backup.ExportKeyOnce(KeyPath);
        var cur = _io.Read(KeyPath, Name);
        string target = KeyPath + "|" + Name;
        ctx.Journal.RecordOriginal(Info.Id, "reg", target, cur.Exists,
            cur.Exists ? cur.Kind.ToString() : null, cur.Exists ? cur.Serialize() : null);

        if (RemoveMode) _io.DeleteValue(KeyPath, Name);
        else _io.Write(KeyPath, Name, Kind, Target!);
        // The write landed, so say so before the read-back below: Windows accepts a write and still
        // reports something else afterwards, and that throw would otherwise roll the before-state away
        // while the value stays live - the same Invariant-1 hole SG-E-03 and SG-E-09 closed.
        ctx.Journal.MarkWritten(Info.Id, "reg", target);
        // The write landed, so say so before the read-back below: Windows accepts a write and still
        // reports something else afterwards, and that throw would otherwise roll the before-state away
        // while the value stays live - the same Invariant-1 hole SG-E-03 and SG-E-09 closed.

        var back = _io.Read(KeyPath, Name);
        if (!Matches(back)) throw new InvalidOperationException($"Wrote {Name}, but it reads back as {back.Display}.");
        Log.Info($"Set {KeyPath}\\{Name} = {TargetDisplay} (was {cur.Display})");
    }
}
