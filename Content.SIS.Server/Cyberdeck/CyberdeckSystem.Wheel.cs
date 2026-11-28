// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared.Verbs;
using Content.SIS.Shared.Cyberdeck;
using Robust.Shared.Player;
using Robust.Shared.Utility;

namespace Content.SIS.Server.Cyberdeck;

public sealed partial class CyberdeckSystem
{
    [Dependency] private SharedVerbSystem _verbs = default!;

    private readonly Dictionary<EntityUid, HashSet<EntityUid>> _knownCameras = new();
    private readonly Dictionary<EntityUid, Wheel> _menus = new();

    private sealed record Wheel(Guid Ticket, List<Action> Actions);

    private void OpenWheel(EntityUid user, Entity<CyberdeckComponent> deck, EntityUid target)
    {
        if (!TryComp<ActorComponent>(user, out var actor))
            return;

        var labels = new List<CyberdeckWheelOption>();
        var actions = new List<Action>();
        if (!_cameraViews.ContainsKey(user) && target.IsValid() && HasScan(user, deck.Owner, target) && CanReach(user, target, deck.Comp.ScanRange))
        {
            var category = Loc.GetString("cyberdeck-programs");
            foreach (var verb in _verbs.GetLocalVerbs(target, user, typeof(InnateVerb)))
            {
                if (verb.Category?.Text != category || verb.Disabled || verb.Act is not {} action)
                    continue;

                labels.Add(new CyberdeckWheelOption(verb.Text, false, verb.Icon));
                actions.Add(action);
            }
        }

        if (FindDrive(deck.Owner, Quickhack.ViewCamera) != null && _knownCameras.TryGetValue(user, out var cameras))
        {
            var program = Programs[Quickhack.ViewCamera];
            cameras.RemoveWhere(camera => TerminatingOrDeleted(camera));
            foreach (var camera in cameras)
            {
                if ((_cameraViews.TryGetValue(user, out var view) && view.Camera == camera) ||
                    !CanReachCamera(user, camera, deck.Comp.CameraRange) || !Compatible(camera, Quickhack.ViewCamera))
                    continue;

                labels.Add(new CyberdeckWheelOption(
                    Loc.GetString("cyberdeck-program", ("program", Name(camera)), ("ram", program.Cost)), true));
                actions.Add(() => Start(user, deck, camera, Quickhack.ViewCamera));
            }
        }

        if (_cameraViews.ContainsKey(user))
        {
            labels.Add(new CyberdeckWheelOption(Loc.GetString("cyberdeck-disconnect"), true, ProgramIcon(Quickhack.Close)));
            actions.Add(() => EndCameraView(user));
        }

        if (actions.Count == 0)
        {
            _popup.PopupEntity(Loc.GetString("cyberdeck-wheel-empty"), user, user);
            return;
        }

        var ticket = Guid.NewGuid();
        _menus[user] = new Wheel(ticket, actions);
        RaiseNetworkEvent(new CyberdeckWheel(ticket, labels.ToArray()), actor.PlayerSession);
    }

    private static SpriteSpecifier ProgramIcon(Quickhack hack) => new SpriteSpecifier.Texture(new(
        "/Textures/Interface/VerbIcons/" + (hack switch
        {
            Quickhack.Open => "open.svg.192dpi.png",
            Quickhack.Close => "close.svg.192dpi.png",
            Quickhack.Bolt or Quickhack.Unbolt => "anchor.svg.192dpi.png",
            Quickhack.DisableCamera or Quickhack.EnableCamera => "human-head-eyes.svg.192dpi.png",
            Quickhack.ToggleAtmos => "bubbles.svg.192dpi.png",
            Quickhack.ToggleAtmosMode => "flip.svg.192dpi.png",
            Quickhack.ToggleBreaker or Quickhack.TogglePowerSwitch => "Spare/poweronoff.svg.192dpi.png",
            Quickhack.Vend => "eject.svg.192dpi.png",
            Quickhack.Overheat => "burn.svg.192dpi.png",
            Quickhack.Detonate => "delete.svg.192dpi.png",
            _ => "debug.svg.192dpi.png",
        })));

    private void OnMenuChoice(CyberdeckMenuChoice message, EntitySessionEventArgs args)
    {
        if (args.SenderSession.AttachedEntity is not {} user ||
            !_menus.TryGetValue(user, out var menu) || menu.Ticket != message.Ticket ||
            (uint) message.Index >= (uint) menu.Actions.Count)
            return;

        _menus.Remove(user);
        menu.Actions[message.Index]();
    }

    private bool CanAccessProgramTarget(EntityUid user, CyberdeckComponent deck, EntityUid target, Quickhack? hack)
        => hack == Quickhack.ViewCamera
            ? _knownCameras.TryGetValue(user, out var cameras) && cameras.Contains(target) &&
                CanReachCamera(user, target, deck.CameraRange)
            : CanReach(user, target, deck.ScanRange);

    private bool CanReachCamera(EntityUid user, EntityUid camera, float range)
    {
        if (TerminatingOrDeleted(user) || TerminatingOrDeleted(camera) || !_mob.IsAlive(user) ||
            !_blocker.CanInteract(user, null) || Transform(user).MapUid != Transform(camera).MapUid)
            return false;

        return (_transform.GetWorldPosition(user) - _transform.GetWorldPosition(camera)).LengthSquared() <= range * range;
    }
}
