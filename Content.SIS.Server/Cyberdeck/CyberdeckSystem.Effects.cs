// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Medical.Shared.Body;
using Content.Medical.Shared.Cybernetics;
using Content.Server.Power.Components;
using Content.Server.Power.EntitySystems;
using Content.Shared.Access.Components;
using Content.Shared.Damage.Components;
using Content.Shared.Damage.Systems;
using Content.Shared.Destructible;
using Content.Shared.Doors.Components;
using Content.Shared.Doors.Systems;
using Content.Shared.Emag.Systems;
using Content.Shared.Emp;
using Content.Shared.Gibbing;
using Content.Shared.Power.EntitySystems;
using Content.Shared.Silicons.Borgs.Components;
using Content.Shared.Stunnable;
using Content.Shared.SurveillanceCamera.Components;
using Content.Shared.Tag;
using Content.Shared.VendingMachines;
using Content.Shared.VendingMachines.Components;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Content.Shared.Database;
using Content.SIS.Shared.Cyberdeck;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;

namespace Content.SIS.Server.Cyberdeck;

public sealed partial class CyberdeckSystem
{
    [Dependency] private SharedDoorSystem _doors = default!;
    [Dependency] private ApcSystem _apc = default!;
    [Dependency] private SharedEmpSystem _emp = default!;
    [Dependency] private SharedPowerReceiverSystem _power = default!;
    [Dependency] private SharedVendingMachineSystem _vendor = default!;
    [Dependency] private EmagSystem _emag = default!;
    [Dependency] private TagSystem _tags = default!;

    [Dependency] private BodyPartSystem _parts = default!;
    [Dependency] private DamageableSystem _damage = default!;
    [Dependency] private SharedStunSystem _stun = default!;
    [Dependency] private SharedDestructibleSystem _destructible = default!;
    [Dependency] private GibbingSystem _gibbing = default!;
    [Dependency] private SharedAudioSystem _audio = default!;

    private static readonly SoundSpecifier DetonationSound = new SoundPathSpecifier("/Audio/Effects/explosion_small1.ogg");
    private static readonly EntProtoId DetonationFlash = "FireFlashEffect";
    private static readonly ProtoId<TagPrototype> EmagImmune = "EmagImmune";

    private bool Compatible(EntityUid target, Quickhack hack)
    {
        return hack switch
        {
            Quickhack.Open or Quickhack.Close => HasComp<AirlockComponent>(target) && HasComp<DoorComponent>(target),
            Quickhack.Bolt or Quickhack.Unbolt => HasComp<AirlockComponent>(target) && HasComp<DoorBoltComponent>(target),
            Quickhack.DisableCamera or Quickhack.ViewCamera => TryComp<SurveillanceCameraComponent>(target, out var camera) && camera.Active,
            Quickhack.ToggleBreaker => HasComp<ApcComponent>(target) && HasComp<PowerNetworkBatteryComponent>(target),
            Quickhack.Vend => TryComp<VendingMachineComponent>(target, out var vendor) && !vendor.Broken &&
                HasComp<VendingMachineEjectComponent>(target) && _power.IsPowered(target) && FindStock(vendor) != null,
            Quickhack.EmagAccess => !_tags.HasTag(target, EmagImmune) &&
                ((HasComp<AirlockComponent>(target) && HasComp<DoorComponent>(target)) || HasComp<AccessReaderComponent>(target)),
            Quickhack.EmagElectronics => !_tags.HasTag(target, EmagImmune) &&
                (HasComp<ApcComponent>(target) || HasComp<VendingMachineComponent>(target)),
            Quickhack.ShortCircuit or Quickhack.Overheat => HasComp<DamageableComponent>(target) &&
                (HasComp<BorgChassisComponent>(target) || HasComp<AirlockComponent>(target) ||
                 HasComp<ApcComponent>(target) || HasComp<SurveillanceCameraComponent>(target) ||
                 HasComp<VendingMachineComponent>(target) || GetCybernetics(target).Count != 0),
            Quickhack.BorgFault => HasComp<BorgChassisComponent>(target),
            Quickhack.Detonate => GetCybernetics(target).Count != 0,
            _ => false,
        };
    }

    private bool CanExecute(EntityUid target, Quickhack hack, EntityUid? organ)
        => hack == Quickhack.Detonate
            ? organ is {} selected && IsCyberneticOrgan(target, selected)
            : Compatible(target, hack);

    private List<EntityUid> GetCybernetics(EntityUid body)
    {
        var result = new List<EntityUid>();
        foreach (var organ in _body.EnumerateOrgans<CyberneticsComponent>(body))
        {
            if (IsCyberneticOrgan(body, organ.Owner))
                result.Add(organ.Owner);
        }

        return result;
    }

    private bool IsCyberneticOrgan(EntityUid body, EntityUid organ)
    {
        // A surgery upgrade can add Cybernetics at runtime to an otherwise organic limb.
        return !TerminatingOrDeleted(organ) && _body.GetBody(organ) == body &&
            HasComp<CyberneticsComponent>(organ) &&
            MetaData(organ).EntityPrototype?.Components.ContainsKey("Cybernetics") == true &&
            _parts.GetParentPart(organ) != null;
    }

    private static string? FindStock(VendingMachineComponent vendor)
    {
        foreach (var (id, entry) in vendor.Inventory)
        {
            if (entry.Amount > 0)
                return id;
        }

        return null;
    }

    private bool Execute(EntityUid user, EntityUid target, Entity<CyberdeckComponent> deck, Quickhack hack, EntityUid? organ)
    {
        switch (hack)
        {
            case Quickhack.Open:
                return _doors.TryOpen(target);
            case Quickhack.Close:
                return _doors.TryClose(target);
            case Quickhack.Bolt:
            case Quickhack.Unbolt:
                if (!TryComp<DoorBoltComponent>(target, out var bolts))
                    return false;

                return _doors.TrySetBoltDown((target, bolts), hack == Quickhack.Bolt, user);
            case Quickhack.DisableCamera:
                return _emp.TryEmpEffects(target, 0, deck.Comp.CameraDisableTime, user);
            case Quickhack.ViewCamera:
                if (!HasComp<ActorComponent>(user) || !TryComp<EyeComponent>(user, out var eye) || eye.Target != null)
                    return false;

                _cameraViews[user] = new CameraView(deck.Owner, target, _time.CurTime + deck.Comp.CameraViewTime);
                _eye.SetTarget(user, target, eye);
                return true;
            case Quickhack.ToggleBreaker:
                var attempt = new ApcToggleMainBreakerAttemptEvent();
                RaiseLocalEvent(target, ref attempt);
                if (attempt.Cancelled)
                    return false;

                _apc.ApcToggleBreaker(target, user: user);
                return true;
            case Quickhack.Vend:
                if (!TryComp<VendingMachineComponent>(target, out var vendor) ||
                    !TryComp<VendingMachineEjectComponent>(target, out var eject) ||
                    eject.Ejecting || FindStock(vendor) is not {} id)
                    return false;

                _vendor.TryEjectVendorItem(target, InventoryType.Regular, id, true, user, vendor, eject);
                return true;
            case Quickhack.EmagAccess:
            case Quickhack.EmagElectronics:
                return _emag.TryEmagEffect(deck.Owner, user, target,
                    hack == Quickhack.EmagAccess ? EmagType.Access : EmagType.Interaction);
            case Quickhack.ShortCircuit:
                _sparks.DoSparks(target, user: user);
                return _damage.TryChangeDamage(target, deck.Comp.ShockDamage, origin: user);
            case Quickhack.Overheat:
                Spawn(DetonationFlash, Transform(target).Coordinates);
                return _damage.TryChangeDamage(target, deck.Comp.HeatDamage, origin: user);
            case Quickhack.BorgFault:
                _sparks.DoSparks(target, user: user);
                return _stun.TryAddStunDuration(target, deck.Comp.BorgStunTime, visualized: true);
            case Quickhack.Detonate:
                return organ is {} selected && Detonate(user, target, selected, deck.Comp);
            default:
                return false;
        }
    }

    private bool Detonate(EntityUid user, EntityUid target, EntityUid organ, CyberdeckComponent deck)
    {
        if (!IsCyberneticOrgan(target, organ) ||
            _parts.GetParentPart(organ) is not {} parent ||
            !_destructible.CanDestroy(organ) ||
            !_parts.RemoveOrgan(parent, organ))
            return false;

        // Medical removal moves a prosthesis's children into its severed-organ container.
        // Empty all containers before destroying the selected entity so the children and items survive.
        var destination = _transform.GetMoverCoordinates(organ);
        foreach (var container in _containers.GetAllContainers(organ))
            _containers.EmptyContainer(container, force: true, destination: destination);

        _gibbing.Gib(organ, user: user);
        _damage.TryChangeDamage(parent, deck.DetonationDamage, origin: user);
        Spawn(DetonationFlash, Transform(target).Coordinates);
        _audio.PlayPvs(DetonationSound, target);
        _sparks.DoSparks(target, user: user);
        _logs.Add(LogType.Action, LogImpact.High,
            $"{ToPrettyString(user)} detonated {ToPrettyString(organ)} installed in {ToPrettyString(target)}");
        return true;
    }
}
