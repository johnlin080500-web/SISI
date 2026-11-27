// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared.Damage;
using Content.Shared.DoAfter;
using Robust.Shared.Serialization;

namespace Content.SIS.Shared.Cyberdeck;

[RegisterComponent]
public sealed partial class CyberdeckComponent : Component
{
    [DataField] public int MaxRam = 12;
    [DataField] public int Ram = 12;
    [DataField] public TimeSpan RecoveryInterval = TimeSpan.FromSeconds(5);
    [DataField] public float ScanRange = 7;
    [DataField] public TimeSpan ScanTime = TimeSpan.FromSeconds(2);
    [DataField] public TimeSpan ScanLifetime = TimeSpan.FromSeconds(15);
    [DataField] public TimeSpan CameraDisableTime = TimeSpan.FromSeconds(20);
    [DataField] public TimeSpan CameraViewTime = TimeSpan.FromSeconds(15);
    [DataField] public TimeSpan BorgStunTime = TimeSpan.FromSeconds(3);
    [DataField] public DamageSpecifier ShockDamage = new() { DamageDict = new() { ["Shock"] = 15 } };
    [DataField] public DamageSpecifier HeatDamage = new() { DamageDict = new() { ["Heat"] = 20 } };
    [DataField] public DamageSpecifier DetonationDamage = new() { DamageDict = new() { ["Heat"] = 20, ["Blunt"] = 10 } };
}

[RegisterComponent]
public sealed partial class CyberdeckUserComponent : Component;

[RegisterComponent]
public sealed partial class QuickhackDriveComponent : Component
{
    [DataField(required: true)]
    public List<Quickhack> Programs = new();
}

public enum Quickhack : byte
{
    Open,
    Close,
    Bolt,
    Unbolt,
    DisableCamera,
    ViewCamera,
    ToggleBreaker,
    Vend,
    EmagAccess,
    EmagElectronics,
    ShortCircuit,
    Overheat,
    BorgFault,
    Detonate,
}

[Serializable, NetSerializable]
public sealed partial class CyberdeckDoAfterEvent : SimpleDoAfterEvent;

[Serializable, NetSerializable]
public sealed class CyberdeckVisualEvent(NetEntity @operator, NetEntity? target, TimeSpan expires, float range) : EntityEventArgs
{
    public readonly NetEntity Operator = @operator;
    public readonly NetEntity? Target = target;
    public readonly TimeSpan Expires = expires;
    public readonly float Range = range;
}
