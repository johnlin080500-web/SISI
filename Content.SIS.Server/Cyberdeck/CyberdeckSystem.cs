// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Medical.Common.Body;
using Content.Shared.ActionBlocker;
using Content.Shared.Administration.Logs;
using Content.Shared.Body;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Database;
using Content.Shared.DoAfter;
using Content.Shared.GameTicking;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Mobs.Systems;
using Content.Shared.Popups;
using Content.Shared.Physics;
using Content.Shared.SurveillanceCamera.Components;
using Content.Shared.Verbs;
using Content.SIS.Shared.Cyberdeck;
using Content.Trauma.Common.Effects;
using Robust.Shared.Containers;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.SIS.Server.Cyberdeck;

public sealed partial class CyberdeckSystem : EntitySystem
{
    private static readonly ProtoId<OrganCategoryPrototype> DeckCategory = "SisCyberdeck";
    private static readonly string[] Slots = ["drive_1", "drive_2"];

    [Dependency] private BodySystem _body = default!;
    [Dependency] private SharedDoAfterSystem _doAfter = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private ActionBlockerSystem _blocker = default!;
    [Dependency] private MobStateSystem _mob = default!;
    [Dependency] private ItemSlotsSystem _slots = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private IGameTiming _time = default!;
    [Dependency] private ISharedAdminLogManager _logs = default!;

    [Dependency] private SharedEyeSystem _eye = default!;
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private CommonSparksSystem _sparks = default!;

    private readonly Dictionary<EntityUid, CameraView> _cameraViews = new();
    private readonly List<EntityUid> _expiredViews = new();
    private readonly List<EntityUid> _expiredScans = new();
    private readonly Dictionary<EntityUid, Scan> _scans = new();
    private readonly Dictionary<EntityUid, TimeSpan> _nextRecovery = new();
    private readonly Dictionary<EntityUid, Operation> _pending = new();

    private readonly record struct Operation(CyberdeckDoAfterEvent Event, EntityUid Deck, EntityUid? Drive, Quickhack? Hack, EntityUid? Organ);
    private readonly record struct CameraView(EntityUid Deck, EntityUid Camera);
    private readonly record struct Scan(EntityUid Deck, EntityUid Target, TimeSpan Expires, List<EntityUid> Organs);
    private readonly record struct Program(LocId Name, int Cost, float Seconds);

    private static readonly Dictionary<Quickhack, Program> Programs = new()
    {
        [Quickhack.Open] = new("cyberdeck-open", 3, 1.5f),
        [Quickhack.Close] = new("cyberdeck-close", 3, 1.5f),
        [Quickhack.Bolt] = new("cyberdeck-bolt", 4, 2),
        [Quickhack.Unbolt] = new("cyberdeck-unbolt", 4, 2),
        [Quickhack.EnableCamera] = new("cyberdeck-enable-camera", 3, 2),
        [Quickhack.TogglePowerSwitch] = new("cyberdeck-toggle-power-switch", 3, 2),
        [Quickhack.ToggleAtmosMode] = new("cyberdeck-toggle-atmos-mode", 4, 2),
        [Quickhack.ToggleAtmos] = new("cyberdeck-toggle-atmos", 3, 2),
        [Quickhack.DisableCamera] = new("cyberdeck-disable-camera", 3, 2),
        [Quickhack.ViewCamera] = new("cyberdeck-view-camera", 4, 2),
        [Quickhack.ToggleBreaker] = new("cyberdeck-toggle-breaker", 6, 3),
        [Quickhack.Vend] = new("cyberdeck-vend", 3, 1.5f),
        [Quickhack.EmagAccess] = new("cyberdeck-emag-access", 6, 3),
        [Quickhack.EmagElectronics] = new("cyberdeck-emag-electronics", 8, 4),
        [Quickhack.ShortCircuit] = new("cyberdeck-short-circuit", 4, 2),
        [Quickhack.Overheat] = new("cyberdeck-overheat", 5, 2.5f),
        [Quickhack.BorgFault] = new("cyberdeck-borg-fault", 6, 3),
        [Quickhack.Detonate] = new("cyberdeck-detonate", 12, 5),
    };

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<RoundRestartCleanupEvent>(OnRoundRestart);
        SubscribeNetworkEvent<CyberdeckMenuChoice>(OnMenuChoice);
    }

    private void OnRoundRestart(RoundRestartCleanupEvent args)
    {
        _scans.Clear();
        _pending.Clear();
        _nextRecovery.Clear();
        _cameraViews.Clear();
        _knownCameras.Clear();
        _menus.Clear();
    }

    [SubscribeLocalEvent]
    private void OnVerbs(Entity<CyberdeckUserComponent> ent, ref GetVerbsEvent<InnateVerb> args)
    {
        var user = ent.Owner;
        var target = args.Target;
        if (_cameraViews.TryGetValue(user, out var viewing) && viewing.Camera == target)
        {
            args.Verbs.Add(new InnateVerb { Text = Loc.GetString("cyberdeck-disconnect"), Act = () => EndCameraView(user) });
            if (TryDeck(user, out var currentDeck))
                args.Verbs.Add(new InnateVerb { Text = Loc.GetString("cyberdeck-wheel"), Act = () => OpenWheel(user, currentDeck, default) });
            return;
        }

        if (!TryDeck(user, out var deck) || !CanReach(user, target, deck.Comp.ScanRange))
            return;

        if (target == user)
        {
            args.Verbs.Add(new InnateVerb
            {
                Text = Loc.GetString("cyberdeck-wheel"),
                Act = () => OpenWheel(user, deck, _scans.GetValueOrDefault(user).Target),
            });
            if (_cameraViews.ContainsKey(user))
            {
                args.Verbs.Add(new InnateVerb
                {
                    Text = Loc.GetString("cyberdeck-disconnect"),
                    Act = () => EndCameraView(user),
                });
            }

            args.Verbs.Add(new InnateVerb
            {
                Text = Loc.GetString("cyberdeck-ram", ("ram", deck.Comp.Ram), ("max", deck.Comp.MaxRam)),
                Disabled = true,
            });

            foreach (var id in Slots)
            {
                if (!_slots.TryGetSlot(deck.Owner, id, out var slot) || slot.Item is not {} item)
                    continue;

                args.Verbs.Add(new InnateVerb
                {
                    Text = Loc.GetString("cyberdeck-eject", ("item", Name(item)), ("slot", id == Slots[0] ? 1 : 2)),
                    Category = VerbCategory.Eject,
                    Act = () =>
                    {
                        if (TryDeck(user, out var current) && current.Owner == deck.Owner &&
                            CanReach(user, user, deck.Comp.ScanRange) && slot.Item == item)
                            _slots.TryEjectToHands(deck.Owner, slot, user);
                    },
                });
            }
            return;
        }

        args.Verbs.Add(new InnateVerb
        {
            Text = Loc.GetString("cyberdeck-scan"),
            Act = () => Start(user, deck, target, null),
        });

        if (!HasScan(user, deck.Owner, target))
            return;

        args.Verbs.Add(new InnateVerb { Text = Loc.GetString("cyberdeck-wheel"), Act = () => OpenWheel(user, deck, target) });
        var category = new VerbCategory("cyberdeck-programs", null);
        foreach (var (hack, program) in Programs)
        {
            if (hack == Quickhack.ViewCamera || FindDrive(deck.Owner, hack) == null || !Compatible(target, hack))
                continue;

            var insufficient = deck.Comp.Ram < program.Cost;
            if (hack == Quickhack.Detonate)
            {
                var priority = 0;
                foreach (var organ in _scans[user].Organs)
                {
                    var order = priority--;
                    if (!IsCyberneticOrgan(target, organ))
                        continue;

                    args.Verbs.Add(new InnateVerb
                    {
                        Category = category,
                        Icon = ProgramIcon(hack),
                        Priority = order,
                        Text = Loc.GetString("cyberdeck-organ-program",
                            ("program", Loc.GetString(program.Name)), ("organ", Name(organ)), ("ram", program.Cost)),
                        Disabled = insufficient,
                        Message = ProgramTooltip(program, insufficient),
                        Act = () => Start(user, deck, target, hack, organ),
                    });
                }
                continue;
            }

            args.Verbs.Add(new InnateVerb
            {
                Category = category,
                Icon = ProgramIcon(hack),
                Text = Loc.GetString("cyberdeck-program", ("program", Loc.GetString(program.Name)), ("ram", program.Cost)),
                Disabled = insufficient,
                Message = ProgramTooltip(program, insufficient),
                Act = () => Start(user, deck, target, hack),
            });
        }
    }

    private string ProgramTooltip(Program program, bool insufficient)
        => insufficient ? Loc.GetString("cyberdeck-no-ram") : Loc.GetString($"{program.Name.Id}-description");

    [SubscribeLocalEvent]
    private void OnInsert(Entity<QuickhackDriveComponent> ent, ref AfterInteractEvent args)
    {
        if (args.Handled || !args.CanReach || args.Target is not {} wearer ||
            !CanReach(args.User, wearer, SharedInteractionSystem.InteractionRange) ||
            !_hands.TryGetActiveItem(args.User, out var held) || held != ent.Owner ||
            !TryDeck(wearer, out var deck))
            return;

        args.Handled = true;
        if (!_slots.TryInsertEmpty(deck.Owner, ent.Owner, args.User))
            _popup.PopupEntity(Loc.GetString("cyberdeck-insert-failed"), wearer, args.User);
    }

    [SubscribeLocalEvent]
    private void OnDeckInit(Entity<CyberdeckComponent> ent, ref ComponentInit args)
    {
        ent.Comp.MaxRam = Math.Max(0, ent.Comp.MaxRam);
        ent.Comp.Ram = Math.Clamp(ent.Comp.Ram, 0, ent.Comp.MaxRam);
    }

    [SubscribeLocalEvent]
    private void OnDeckTerminating(Entity<CyberdeckComponent> ent, ref EntityTerminatingEvent args)
    {
        _nextRecovery.Remove(ent.Owner);
        var destination = _transform.GetMoverCoordinates(ent.Owner);
        if (!destination.EntityId.IsValid() || TerminatingOrDeleted(destination.EntityId))
            return;

        foreach (var slot in Slots)
        {
            if (_containers.TryGetContainer(ent.Owner, slot, out var container))
                _containers.EmptyContainer(container, force: true, destination: destination);
        }
    }

    [SubscribeLocalEvent]
    private void OnDeckRemoved(Entity<CyberdeckComponent> ent, ref OrganGotRemovedEvent args)
    {
        _logs.Add(LogType.Action, $"{ToPrettyString(ent.Owner)} was removed from {ToPrettyString(args.Target.Owner)}");
    }

    [SubscribeLocalEvent]
    private void OnUserShutdown(Entity<CyberdeckUserComponent> ent, ref ComponentShutdown args)
    {
        _scans.Remove(ent.Owner);
        _menus.Remove(ent.Owner);
        _knownCameras.Remove(ent.Owner);
        _pending.Remove(ent.Owner);
        EndCameraView(ent.Owner);
        SendVisual(ent.Owner, null, TimeSpan.Zero, 0);
    }

    [SubscribeLocalEvent]
    private void OnPlayerDetached(Entity<CyberdeckUserComponent> ent, ref PlayerDetachedEvent args)
    {
        _scans.Remove(ent.Owner);
        _menus.Remove(ent.Owner);
        _knownCameras.Remove(ent.Owner);
        _pending.Remove(ent.Owner);
        EndCameraView(ent.Owner);
        SendVisual(ent.Owner, null, TimeSpan.Zero, 0);
    }

    private void EndCameraView(EntityUid user)
    {
        if (_cameraViews.Remove(user, out var view) &&
            TryComp<EyeComponent>(user, out var eye) && eye.Target == view.Camera)
            _eye.SetTarget(user, null, eye);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        foreach (var (user, scan) in _scans)
        {
            if (_time.CurTime >= scan.Expires || !TryDeck(user, out var deck) || scan.Deck != deck.Owner)
                _expiredScans.Add(user);
        }

        foreach (var user in _expiredScans)
        {
            _scans.Remove(user);
            if (!_pending.TryGetValue(user, out var pending) || pending.Hack != null)
                SendVisual(user, null, TimeSpan.Zero, 0);
        }
        _expiredScans.Clear();

        foreach (var (user, view) in _cameraViews)
        {
            if (!HasComp<ActorComponent>(user) ||
                !TryDeck(user, out var deck) || deck.Owner != view.Deck ||
                FindDrive(deck.Owner, Quickhack.ViewCamera) == null ||
                !CanReachCamera(user, view.Camera, deck.Comp.CameraRange) ||
                !Compatible(view.Camera, Quickhack.ViewCamera))
                _expiredViews.Add(user);
        }

        foreach (var user in _expiredViews)
            EndCameraView(user);

        _expiredViews.Clear();

        var query = EntityQueryEnumerator<CyberdeckComponent>();
        while (query.MoveNext(out var uid, out var deck))
        {
            if (deck.Ram >= deck.MaxRam)
                continue;

            if (!_nextRecovery.TryGetValue(uid, out var next))
            {
                _nextRecovery[uid] = _time.CurTime + deck.RecoveryInterval;
                continue;
            }

            if (_time.CurTime < next)
                continue;

            deck.Ram++;
            if (deck.Ram < deck.MaxRam)
                _nextRecovery[uid] = next + deck.RecoveryInterval;
            else
                _nextRecovery.Remove(uid);
        }
    }

    private bool TryDeck(EntityUid user, out Entity<CyberdeckComponent> deck)
    {
        if (_body.GetOrgan(user, DeckCategory) is {} uid &&
            TryComp<CyberdeckComponent>(uid, out var component) && !TerminatingOrDeleted(uid) &&
            HasComp<EnabledOrganComponent>(uid))
        {
            deck = (uid, component);
            return true;
        }

        deck = default;
        return false;
    }

    private bool CanReach(EntityUid user, EntityUid target, float range)
    {
        if (TerminatingOrDeleted(user) || TerminatingOrDeleted(target) ||
            !_mob.IsAlive(user) || !_blocker.CanInteract(user, target))
            return false;

        return user == target || (Transform(user).GridUid == Transform(target).GridUid &&
            _containers.IsInSameOrTransparentContainer(user, target) &&
            _interaction.InRangeUnobstructed(user, target, range, CollisionGroup.Opaque));
    }

    private bool HasScan(EntityUid user, EntityUid deck, EntityUid target)
        => _scans.TryGetValue(user, out var scan) && scan.Deck == deck &&
            scan.Target == target && scan.Expires > _time.CurTime;

    private EntityUid? FindDrive(EntityUid deck, Quickhack hack)
    {
        foreach (var slot in Slots)
        {
            if (_slots.GetItemOrNull(deck, slot) is {} drive && DriveHasProgram(drive, hack))
                return drive;
        }

        return null;
    }

    private bool DriveHasProgram(EntityUid drive, Quickhack hack)
        => !TerminatingOrDeleted(drive) && TryComp<QuickhackDriveComponent>(drive, out var programs) &&
            programs.Programs.Contains(hack);

    private bool HasDrive(EntityUid deck, EntityUid? drive, Quickhack hack)
        => drive is {} item && DriveHasProgram(item, hack) &&
            (_slots.GetItemOrNull(deck, Slots[0]) == item || _slots.GetItemOrNull(deck, Slots[1]) == item);

    private void Start(EntityUid user, Entity<CyberdeckComponent> deck, EntityUid target, Quickhack? hack, EntityUid? organ = null)
    {
        if ((hack != Quickhack.ViewCamera && _cameraViews.ContainsKey(user)) || _pending.ContainsKey(user) || !TryDeck(user, out var installed) || installed.Owner != deck.Owner ||
            !CanAccessProgramTarget(user, deck.Comp, target, hack))
            return;

        EntityUid? drive = null;
        var delay = deck.Comp.ScanTime;
        var cost = 0;

        if (hack is {} id)
        {
            if (!Programs.TryGetValue(id, out var program) || (id != Quickhack.ViewCamera && !HasScan(user, deck.Owner, target)) ||
                (organ is {} selected && !_scans[user].Organs.Contains(selected)) ||
                !CanExecute(target, id, organ) || (drive = FindDrive(deck.Owner, id)) == null || deck.Comp.Ram < program.Cost)
                return;

            delay = TimeSpan.FromSeconds(program.Seconds);
            cost = program.Cost;
        }

        var targetTransform = Transform(target);
        var map = targetTransform.MapUid;
        var grid = targetTransform.GridUid;
        var operation = new CyberdeckDoAfterEvent();
        _pending[user] = new Operation(operation, deck.Owner, drive, hack, organ);
        deck.Comp.Ram -= cost;
        if (!_doAfter.TryStartDoAfter(new DoAfterArgs(EntityManager, user, delay, operation, user, target)
            {
                BreakOnMove = false,
                BreakOnHandChange = false,
                CancelDuplicate = false,
                DistanceThreshold = null,
                ExtraCheck = () => _pending.TryGetValue(user, out var pending) && pending.Event == operation &&
                    TryDeck(user, out var current) && current.Owner == deck.Owner &&
                    CanAccessProgramTarget(user, deck.Comp, target, hack) &&
                    targetTransform.MapUid == map && targetTransform.GridUid == grid &&
                    (hack is not {} program || (HasDrive(deck.Owner, drive, program) && CanExecute(target, program, organ))),
            }))
        {
            _pending.Remove(user);
            deck.Comp.Ram += cost;
            return;
        }

        if (hack == null && _pending.ContainsKey(user))
            SendVisual(user, target, _time.CurTime + delay + deck.Comp.ScanLifetime, deck.Comp.ScanRange);

        if (cost > 0)
        {
            _nextRecovery.TryAdd(deck.Owner, _time.CurTime + deck.Comp.RecoveryInterval);
            if (hack == Quickhack.Detonate && _pending.ContainsKey(user))
                _sparks.DoSparks(target, user: user);
            _logs.Add(LogType.Action, $"{ToPrettyString(user)} started {hack} on {ToPrettyString(target)} for {cost} RAM");
        }
    }

    [SubscribeLocalEvent]
    private void OnComplete(Entity<CyberdeckUserComponent> ent, ref CyberdeckDoAfterEvent args)
    {
        if (!_pending.TryGetValue(ent.Owner, out var operation) || operation.Event != args)
            return;

        _pending.Remove(ent.Owner);
        if (args.Cancelled || args.Target is not {} target ||
            !TryDeck(ent.Owner, out var deck) || deck.Owner != operation.Deck ||
            !CanAccessProgramTarget(ent.Owner, deck.Comp, target, operation.Hack))
        {
            if (operation.Hack == null)
                SendVisual(ent.Owner, null, TimeSpan.Zero, 0);
            else if (!TerminatingOrDeleted(ent.Owner))
                _popup.PopupEntity(Loc.GetString("cyberdeck-upload-interrupted"), ent.Owner, ent.Owner);
            return;
        }

        if (operation.Hack is not {} hack)
        {
            if (HasComp<SurveillanceCameraComponent>(target))
            {
                if (!_knownCameras.TryGetValue(ent.Owner, out var cameras))
                    _knownCameras.Add(ent.Owner, cameras = new());
                cameras.Add(target);
            }

            var expires = _time.CurTime + deck.Comp.ScanLifetime;
            var organs = GetCybernetics(target);
            _scans[ent.Owner] = new Scan(deck.Owner, target, expires, organs);
            SendVisual(ent.Owner, target, expires, deck.Comp.ScanRange);
            var available = new List<string>();
            foreach (var (id, program) in Programs)
            {
                if (!Compatible(target, id))
                    continue;

                if (id == Quickhack.Detonate)
                {
                    foreach (var organ in organs)
                        available.Add(Name(organ));
                }
                else
                {
                    available.Add(Loc.GetString(program.Name));
                }
            }

            _popup.PopupEntity(available.Count == 0
                ? Loc.GetString("cyberdeck-scan-empty")
                : Loc.GetString("cyberdeck-scan-result", ("programs", string.Join(", ", available))), target, ent.Owner);
            _logs.Add(LogType.Action, $"{ToPrettyString(ent.Owner)} scanned {ToPrettyString(target)} with {ToPrettyString(deck.Owner)}");
            return;
        }

        if (!HasDrive(deck.Owner, operation.Drive, hack) || !CanExecute(target, hack, operation.Organ) ||
            !Execute(ent.Owner, target, deck, hack, operation.Organ))
        {
            _popup.PopupEntity(Loc.GetString("cyberdeck-upload-failed"), ent.Owner, ent.Owner);
            return;
        }

        _logs.Add(LogType.Action, $"{ToPrettyString(ent.Owner)} completed {hack} on {ToPrettyString(target)}");
    }

    private void SendVisual(EntityUid user, EntityUid? target, TimeSpan expires, float range)
    {
        if (TryComp<ActorComponent>(user, out var actor))
            RaiseNetworkEvent(new CyberdeckVisualEvent(GetNetEntity(user), GetNetEntity(target), expires, range), actor.PlayerSession);
    }

}
