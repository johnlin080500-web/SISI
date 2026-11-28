// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Goobstation.Shared.Autosurgeon;
using Content.IntegrationTests.Tests.Interaction;
using Content.Server.SurveillanceCamera;
using Content.Shared.Body;
using Content.Shared.Buckle;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Interaction;
using Content.Shared.Verbs;
using Content.Shared.SurveillanceCamera.Components;
using Content.SIS.Shared.Cyberdeck;
using Robust.Shared.Containers;
using Robust.Shared.Timing;
using System.Linq;

namespace Content.IntegrationTests.Tests._SIS;

public sealed class CyberdeckTest : InteractionTest
{
    private static readonly ProtoId<OrganCategoryPrototype> Head = "Head";
    private static readonly ProtoId<OrganCategoryPrototype> Deck = "SisCyberdeck";

    protected override string PlayerPrototype => "MobHuman";

    [Test]
    public async Task InstallsAndUsesCyberdeckThroughNativeInteractions()
    {
        var windowCoords = SEntMan.GetCoordinates(TargetCoords);
        var beyondWindow = windowCoords.Offset(new Vector2(1, 0));
        await SetTile(Plating, SEntMan.GetNetCoordinates(beyondWindow), MapData.Grid);
        var airlock = await SpawnEntity("Airlock", beyondWindow);
        var verbs = SEntMan.System<SharedVerbSystem>();
        var coords = SEntMan.GetCoordinates(PlayerCoords);
        var cancelled = await SpawnEntity("SisAutosurgeonCyberdeck", coords);
        var surgeon = await SpawnEntity("SisAutosurgeonCyberdeck", coords);
        var duplicate = await SpawnEntity("SisAutosurgeonCyberdeck", coords);
        var body = SEntMan.System<BodySystem>();
        var buckle = SEntMan.System<SharedBuckleSystem>();
        var tickRate = Server.ResolveDependency<IGameTiming>().TickRate;
        var ticks = (int) Math.Ceiling(tickRate * 0.5);
        EntityUid? head = null;
        EntityUid? implant = null;

        await Server.WaitAssertion(() =>
        {
            foreach (var device in new[] { cancelled, surgeon, duplicate })
            {
                var component = SEntMan.GetComponent<AutoSurgeonComponent>(device);
                Assert.That(component.DoAfterTime, Is.EqualTo(TimeSpan.FromSeconds(15)));
                component.DoAfterTime = TimeSpan.FromSeconds(0.25);
            }

            head = body.GetOrgan(SPlayer, Head);
            Assert.That(head, Is.Not.Null);
            Assert.That(buckle.TryBuckle(SPlayer, SPlayer, cancelled), Is.True);
            buckle.Unbuckle(SPlayer, SPlayer);
        });

        await RunTicks(ticks);
        await Server.WaitAssertion(() =>
        {
            Assert.That(body.GetOrgan(SPlayer, Deck), Is.Null);
            Assert.That(SEntMan.GetComponent<AutoSurgeonComponent>(cancelled).Used, Is.False);
            Assert.That(buckle.TryBuckle(SPlayer, SPlayer, surgeon), Is.True);
        });

        await RunTicks(ticks);
        await Server.WaitAssertion(() =>
        {
            implant = body.GetOrgan(SPlayer, Deck);
            Assert.That(implant, Is.Not.Null);
            Assert.That(body.GetOrgan(SPlayer, Head), Is.EqualTo(head));
            Assert.That(SEntMan.GetComponent<AutoSurgeonComponent>(surgeon).Used, Is.True);
            Assert.That(SEntMan.GetComponent<CyberdeckComponent>(implant!.Value).Ram, Is.EqualTo(12));
            Assert.That(SEntMan.GetComponent<ItemSlotsComponent>(implant.Value).Slots.Count, Is.EqualTo(2));
            buckle.Unbuckle(SPlayer, SPlayer);
            Assert.That(buckle.TryBuckle(SPlayer, SPlayer, duplicate), Is.True);
        });

        await RunTicks(ticks);
        await Server.WaitAssertion(() =>
        {
            Assert.That(body.GetOrgan(SPlayer, Deck), Is.EqualTo(implant));
            Assert.That(body.GetOrgan(SPlayer, Head), Is.EqualTo(head));
            Assert.That(SEntMan.GetComponent<AutoSurgeonComponent>(duplicate).Used, Is.False);
            buckle.Unbuckle(SPlayer, SPlayer);
        });

        var wall = await SpawnEntity("WallSolid", windowCoords);
        await Server.WaitAssertion(() =>
        {
            var blocked = verbs.GetLocalVerbs(airlock, SPlayer, typeof(InnateVerb));
            Assert.That(blocked.Any(verb => verb.Text == Loc.GetString("cyberdeck-scan")), Is.False);
            SEntMan.DeleteEntity(wall);
        });
        await SpawnEntity("Window", windowCoords);

        await Server.WaitAssertion(() =>
        {
            var menu = verbs.GetLocalVerbs(airlock, SPlayer, typeof(InnateVerb));
            var scan = menu.Single(verb => verb.Text == Loc.GetString("cyberdeck-scan"));
            verbs.ExecuteVerb(scan, SPlayer, airlock);
        });

        var scanTicks = (int) Math.Ceiling(tickRate * 2.5);
        await RunTicks(scanTicks);
        await Server.WaitAssertion(() =>
        {
            var menu = verbs.GetLocalVerbs(airlock, SPlayer, typeof(InnateVerb));
            Assert.That(menu.Any(verb => verb.Category?.Text == Loc.GetString("cyberdeck-programs")), Is.False);
        });

        var driveNet = await PlaceInHands("SisQuickhackDriveEngineering");
        await Server.WaitAssertion(() =>
        {
            var drive = SEntMan.GetEntity(driveNet);
            var interaction = SEntMan.System<SharedInteractionSystem>();
            interaction.InteractUsing(SPlayer, drive, SPlayer, SEntMan.GetCoordinates(PlayerCoords), true);
        });

        await RunTicks(2);
        await Server.WaitAssertion(() =>
        {
            var drive = SEntMan.GetEntity(driveNet);
            var slots = SEntMan.System<ItemSlotsSystem>();
            Assert.That(slots.GetItemOrNull(implant!.Value, "drive_1"), Is.EqualTo(drive));
            var deck = SEntMan.GetComponent<CyberdeckComponent>(implant.Value);
            var openText = Loc.GetString("cyberdeck-program", ("program", Loc.GetString("cyberdeck-open")), ("ram", 3));
            var menu = verbs.GetLocalVerbs(airlock, SPlayer, typeof(InnateVerb));
            var open = menu.Single(verb => verb.Text == openText);
            verbs.ExecuteVerb(open, SPlayer, airlock);
            verbs.ExecuteVerb(open, SPlayer, airlock);
            Assert.That(deck.Ram, Is.EqualTo(9));

            SEntMan.DeleteEntity(implant.Value);
            Assert.That(SEntMan.EntityExists(drive), Is.True);
            Assert.That(SEntMan.System<SharedContainerSystem>().IsEntityInContainer(drive), Is.False);
            Assert.That(body.GetOrgan(SPlayer, Deck), Is.Null);
        });

        var camera = await SpawnEntity("SurveillanceCameraEngineering", beyondWindow.Offset(new Vector2(0, 1)));
        await Server.WaitAssertion(() =>
        {
            var cameras = SEntMan.System<SurveillanceCameraSystem>();
            var component = SEntMan.GetComponent<SurveillanceCameraComponent>(camera);
            cameras.SetRemoteDisabled((camera, component), true);
            cameras.SetActive(camera, true, component);
            Assert.That(component.Active, Is.False, "A power cycle must not override a remote shutdown.");

            cameras.SetRemoteDisabled((camera, component), false);
            cameras.SetActive(camera, true, component);
            Assert.That(component.Active, Is.True);
        });
    }
}
