// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Medical.Common.Body;
using Content.Medical.Shared.Body;
using Content.Shared.Administration.Logs;
using Content.Shared.Buckle.Components;
using Content.Shared.Database;
using Content.Shared.Body;
using Content.Shared.DoAfter;
using Content.Shared.Examine;
using Content.Shared.Forensics.Systems;
using Content.Shared.Interaction;
using Content.Shared.Popups;
using Robust.Shared.Audio.Systems;
using System.Linq;

namespace Content.Goobstation.Shared.Autosurgeon;

// There might be some goidacode inside, I warned you.
// It should also maybe be in _Shitmed instead of here, but who cares.
public sealed partial class AutoSurgeonSystem : EntitySystem
{
    [Dependency] private ISharedAdminLogManager _admin = default!;
    [Dependency] private BodySystem _body = default!;
    [Dependency] private BodyPartSystem _part = default!;
    [Dependency] private ForensicsSystem _forensics = default!;
    [Dependency] private INetManager _net = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedDoAfterSystem _doAfter = default!;
    [Dependency] private SharedPopupSystem _popup = default!;

    [SubscribeLocalEvent]
    private void OnStrapped(Entity<AutoSurgeonComponent> ent, ref StrappedEvent args)
    {
        ent.Comp.ActiveSound = _audio.Stop(ent.Comp.ActiveSound);

        var user = args.User;
        var name = Name(ent);
        if (ent.Comp.Used)
        {
            _popup.PopupEntity($"{name} уже был использован!", ent, user, PopupType.SmallCaution); // SIS-TODO: Анхаркод локали
            return;
        }

        var target = args.Buckle.Owner;
        if (!HasComp<BodyComponent>(target))
        {
            _popup.PopupEntity($"{Name(target)} нельзя оперировать!", ent, user, PopupType.SmallCaution); // SIS-TODO: Анхаркод локали
            return;
        }

        var requiresInstallation = ent.Comp.Entries.Any(entry => entry.InstallInEmptySlot);
        if (requiresInstallation && _net.IsClient)
            return;

        if (!_doAfter.TryStartDoAfter(new DoAfterArgs(
                EntityManager,
                ent.Owner,
                ent.Comp.DoAfterTime,
                new AutoSurgeonDoAfterEvent(),
                ent.Owner,
                target: target,
                used: ent.Owner)
            {
                BreakOnMove = true,
                DistanceThreshold = 0.1f,
                MovementThreshold = 0.1f,
            }, out var operation))
            return;

        if (requiresInstallation)
            ent.Comp.Installation = operation;

        _popup.PopupEntity($"Вы запускаете {name}...", ent, user, PopupType.Medium); // SIS-TODO: Анхаркод локали

        _forensics.TransferDna(ent.Owner, target);

        if (_net.IsClient) // Fuck sound networking
            return;

        if (_audio.PlayPvs(ent.Comp.Sound, ent) is {} sound)
            ent.Comp.ActiveSound = sound.Entity;
    }

    [SubscribeLocalEvent]
    private void OnUnstrapped(Entity<AutoSurgeonComponent> ent, ref UnstrappedEvent args)
    {
        if (ent.Comp.Installation is {} operation)
        {
            ent.Comp.Installation = null;
            _doAfter.Cancel(operation);
        }

        // Existing replacement operations retain their original behavior.
        _audio.Stop(ent.Comp.ActiveSound);
        ent.Comp.ActiveSound = null;
    }

    [SubscribeLocalEvent]
    private void OnDoAfter(Entity<AutoSurgeonComponent> ent, ref AutoSurgeonDoAfterEvent args)
    {
        _audio.Stop(ent.Comp.ActiveSound);
        ent.Comp.ActiveSound = null;

        if (args.Cancelled || ent.Comp.Used || args.Target is not {} target)
            return;

        var requiresInstallation = ent.Comp.Entries.Any(entry => entry.InstallInEmptySlot);
        if (requiresInstallation && (_net.IsClient ||
            !TryComp<BuckleComponent>(target, out var buckle) || buckle.BuckledTo != ent.Owner))
            return;

        ent.Comp.Installation = null;
        var installed = false;

        var coords = Transform(target).Coordinates;
        foreach (var entry in ent.Comp.Entries)
        {
            if (_body.GetOrgan(target, entry.TargetCategory) is not {} organ)
                continue;

            if (entry.InstallInEmptySlot)
            {
                if (TryInstallInEmptySlot(target, organ, entry))
                {
                    installed = true;
                    _admin.Add(LogType.Action,
                        $"{ToPrettyString(ent.Owner)} installed {entry.NewOrganProto} in {ToPrettyString(target)}");
                }
                continue;
            }

            if (entry.NewOrganProto is {} proto)
            {
                if (!TryComp<BodyPartComponent>(organ, out var part))
                {
                    Log.Error($"{ToPrettyString(ent)} had non-part {ToPrettyString(organ)} for {entry.TargetCategory} it tried to add {proto} to!");
                    continue;
                }

                var parent = (organ, part);
                var newPart = PredictedSpawnAtPosition(proto, coords);
                if (_body.GetCategory(newPart) is not {} category || !_part.HasOrganSlot(parent, category))
                {
                    // you are missing its slot sorry chud
                    PredictedDel(newPart);
                    continue;
                }

                if (_part.GetOrgan(parent, category) is {} oldPart)
                    _part.RemoveOrgan(parent, oldPart);

                if (!_part.InsertOrgan(parent, newPart))
                    Log.Error($"{ToPrettyString(ent)} failed to install {ToPrettyString(newPart)} into {ToPrettyString(target)}!");
                continue;
            }

            // If we didn't replace it, then we try to upgrade it.

            // TODO: continue if all OrganComponents are present on the organ
            if (entry.OrganComponents is {} organComps)
                EntityManager.AddComponents(organ, organComps);

            if (entry.UserComponents is {} comps)
            {
                var components = EnsureComp<OrganComponentsComponent>(organ);
                // add any extra components to the user and update the organ so if it's transplanted to someone else they get it too
                var added = new ComponentRegistry();
                components.OnAdd ??= new();
                foreach (var (name, data) in comps)
                {
                    if (components.OnAdd.TryAdd(name, data))
                        added.Add(name, data);
                }
                Dirty(organ, components);
                EntityManager.AddComponents(target, added);
            }
        }

        if (requiresInstallation && !installed)
        {
            _popup.PopupEntity(Loc.GetString("autosurgeon-implant-install-failed"), ent, target, PopupType.SmallCaution);
            return;
        }

        if (ent.Comp.OneTimeUse)
            ent.Comp.Used = true;
        Dirty(ent);
    }

    private bool TryInstallInEmptySlot(EntityUid target, EntityUid parentUid, AutoSurgeonEntry entry)
    {
        if (entry.NewOrganProto is not {} proto ||
            !TryComp<BodyPartComponent>(parentUid, out var part) ||
            _body.GetBody(parentUid) != target)
            return false;

        var parent = (parentUid, part);
        var implant = Spawn(proto, Transform(target).Coordinates);
        if (_body.GetCategory(implant) is not {} category ||
            category == entry.TargetCategory ||
            _body.GetOrgan(target, category) != null)
        {
            Del(implant);
            return false;
        }

        var addedSlot = !_part.HasOrganSlot(parent, category) && _part.TryAddSlot(parent, category);
        if (_part.InsertOrgan(parent, implant))
            return true;

        if (addedSlot)
            _part.TryRemoveSlot(parent, category);

        Del(implant);
        return false;
    }

    [SubscribeLocalEvent]
    private void OnExamined(Entity<AutoSurgeonComponent> ent, ref ExaminedEvent args)
    {
        var key = ent.Comp.Used ? "un" : "";
        args.PushMarkup(Loc.GetString($"gun-cartridge-{key}spent"));
    }
}

[Serializable, NetSerializable]
public sealed partial class AutoSurgeonDoAfterEvent : SimpleDoAfterEvent;
