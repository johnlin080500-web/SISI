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
using Content.Server.SurveillanceCamera;
using Content.Server.Atmos.Piping.Unary.Components;
using Content.Server.Atmos.Piping.Unary.EntitySystems;
using Content.Shared.Atmos.Components;
using Content.Shared.Atmos.EntitySystems;
using Content.Shared.Atmos.Piping.Binary.Components;
using Content.Shared.Atmos.Piping.Binary.Systems;
using Content.Shared.Atmos.Piping.Trinary.Components;
using Content.Shared.Atmos.Piping.Trinary.EntitySystems;
using Content.Shared.Gibbing;
using Content.Shared.Power.Components;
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
    [Dependency] private SurveillanceCameraSystem _cameras = default!;
    [Dependency] private GasVentPumpSystem _vents = default!;
    [Dependency] private GasVentScrubberSystem _scrubbers = default!;
    [Dependency] private SharedGasPressurePumpSystem _pressurePumps = default!;
    [Dependency] private SharedGasVolumePumpSystem _pumps = default!;
    [Dependency] private SharedGasMixerSystem _mixers = default!;
    [Dependency] private SharedGasFilterSystem _filters = default!;
    [Dependency] private SharedGasValveSystem _valves = default!;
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
            Quickhack.DisableCamera => TryComp<SurveillanceCameraComponent>(target, out var camera) && !camera.RemotelyDisabled,
            Quickhack.EnableCamera => TryComp<SurveillanceCameraComponent>(target, out var disabledCamera) && disabledCamera.RemotelyDisabled,
            Quickhack.ViewCamera => TryComp<SurveillanceCameraComponent>(target, out var activeCamera) && activeCamera.Active,
            Quickhack.ToggleAtmos => HasComp<GasVentPumpComponent>(target) || HasComp<GasVentScrubberComponent>(target) ||
                HasComp<GasValveComponent>(target) || HasComp<GasVolumePumpComponent>(target) ||
                HasComp<GasMixerComponent>(target) || HasComp<GasFilterComponent>(target) ||
                HasComp<GasPressurePumpComponent>(target),
            Quickhack.ToggleAtmosMode => HasComp<GasVentPumpComponent>(target) || HasComp<GasVentScrubberComponent>(target),
            Quickhack.TogglePowerSwitch => HasComp<PowerSwitchComponent>(target) &&
                TryComp<SharedApcPowerReceiverComponent>(target, out var power) && power.NeedsPower,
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
            case Quickhack.EnableCamera:
                if (!TryComp<SurveillanceCameraComponent>(target, out var camera))
                    return false;

                _cameras.SetRemoteDisabled((target, camera), hack == Quickhack.DisableCamera);
                return true;
            case Quickhack.ToggleAtmos:
                if (TryComp<GasVentPumpComponent>(target, out var vent))
                    _vents.ToggleEnabled((target, vent));
                else if (TryComp<GasVentScrubberComponent>(target, out var scrubber))
                    _scrubbers.ToggleEnabled((target, scrubber));
                else if (TryComp<GasValveComponent>(target, out var valve))
                    _valves.Toggle(target, valve);
                else if (TryComp<GasVolumePumpComponent>(target, out var pump))
                    _pumps.SetEnabled((target, pump), !pump.Enabled, user);
                else if (TryComp<GasPressurePumpComponent>(target, out var pressurePump))
                    _pressurePumps.SetEnabled((target, pressurePump), !pressurePump.Enabled, user);
                else if (TryComp<GasMixerComponent>(target, out var mixer))
                    _mixers.SetEnabled((target, mixer), !mixer.Enabled, user);
                else if (TryComp<GasFilterComponent>(target, out var filter))
                    _filters.SetEnabled((target, filter), !filter.Enabled, user);
                else
                    return false;
                return true;
            case Quickhack.ToggleAtmosMode:
                if (TryComp<GasVentPumpComponent>(target, out var modeVent))
                    _vents.ToggleMode((target, modeVent));
                else if (TryComp<GasVentScrubberComponent>(target, out var modeScrubber))
                    _scrubbers.ToggleMode((target, modeScrubber));
                else
                    return false;
                return true;
            case Quickhack.TogglePowerSwitch:
                return _power.TogglePower(target, user: user);
            case Quickhack.ViewCamera:
                if (!HasComp<ActorComponent>(user) || !TryComp<EyeComponent>(user, out var eye) ||
                    (eye.Target != null && (!_cameraViews.TryGetValue(user, out var oldView) || eye.Target != oldView.Camera)))
                    return false;

                _cameraViews[user] = new CameraView(deck.Owner, target);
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
