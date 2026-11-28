// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared.GameTicking;
using Content.Shared.Interaction;
using Content.Shared.Physics;
using Content.Client.Graphics;
using Content.Client.UserInterface.Controls;
using Robust.Client.GameObjects;
using Content.SIS.Shared.Cyberdeck;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Shared.Enums;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;


namespace Content.SIS.Client.Cyberdeck;

public sealed partial class CyberdeckVisualSystem : EntitySystem
{
    [Dependency] private IGameTiming _time = default!;
    [Dependency] private IOverlayManager _overlays = default!;
    [Dependency] private IPlayerManager _players = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private SpriteSystem _sprites = default!;
    private SimpleRadialMenu? _wheel;
    private const string OutlineId = "SisCyberdeckTarget";
    private static readonly ProtoId<ShaderPrototype> Outline = "SisCyberdeckOutline";

    private CyberdeckOverlay? _overlay;
    private EntityUid? _operator;
    private EntityUid? _target;
    private TimeSpan _expires;
    private float _range;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeNetworkEvent<CyberdeckVisualEvent>(OnVisual);
        SubscribeNetworkEvent<CyberdeckWheel>(OnWheel);
        SubscribeNetworkEvent<RoundRestartCleanupEvent>(_ => CloseInterface());
        SubscribeNetworkEvent<RoundEndMessageEvent>(_ => CloseInterface());
        SubscribeLocalEvent<LocalPlayerDetachedEvent>(_ => CloseInterface());
    }

    public override void Shutdown()
    {
        CloseInterface();
        base.Shutdown();
    }

    public override void Update(float frameTime)
    {
        if (_overlay != null && !CanDisplay())
            Clear();
    }

    private void OnVisual(CyberdeckVisualEvent args)
    {
        if (!TryGetEntity(args.Operator, out var user) || user != _players.LocalEntity)
            return;

        Clear();
        if (!TryGetEntity(args.Target, out var target) || args.Expires <= _time.CurTime)
            return;

        _operator = user;
        _target = target;
        if (TryComp<SpriteComponent>(target, out var sprite))
        {
            _sprites.SetPostShader((target.Value, sprite), new SpriteComponent.PostShaderArgs(OutlineId, _prototypes.Index(Outline).Instance())
            {
                After = ContentPostShaderIds.AfterBaseEffects,
            });
        }
        _expires = args.Expires;
        _range = args.Range;
        _overlay = new CyberdeckOverlay(this, _prototypes);
        _overlays.AddOverlay(_overlay);
    }

    private bool CanDisplay()
        => _time.CurTime < _expires && _operator is {} user && user == _players.LocalEntity &&
            _target is {} target && !TerminatingOrDeleted(user) && !TerminatingOrDeleted(target) &&
            _interaction.InRangeUnobstructed(user, target, _range, CollisionGroup.Opaque);

    private void Clear()
    {
        if (_overlay != null)
        {
            _overlays.RemoveOverlay(_overlay);
            _overlay.Dispose();
        }

        if (_target is {} target && TryComp<SpriteComponent>(target, out var sprite))
            _sprites.RemovePostShader((target, sprite), OutlineId);

        _overlay = null;
        _operator = null;
        _target = null;
    }

    private void CloseInterface()
    {
        _wheel?.Close();
        Clear();
    }

    private void OnWheel(CyberdeckWheel message)
    {
        _wheel?.Close();
        var menu = new SimpleRadialMenu();
        _wheel = menu;
        var programs = new List<RadialMenuOptionBase>();
        var cameras = new List<RadialMenuOptionBase>();
        for (var index = 0; index < message.Options.Length; index++)
        {
            var option = message.Options[index];
            var items = option.Camera ? cameras : programs;
            items.Add(new RadialMenuActionOption<int>(
                choice => RaiseNetworkEvent(new CyberdeckMenuChoice(message.Ticket, choice)), index)
            {
                IconSpecifier = RadialMenuIconSpecifier.With(option.Icon) ?? RadialMenuIconSpecifier.With((EntProtoId) (option.Camera
                    ? "SurveillanceCameraEngineering"
                    : "SisQuickhackDriveEngineering")),
                ToolTip = option.Label,
                Order = index,
            });
        }

        if (cameras.Count > 0)
            programs.Add(new RadialMenuNestedLayerOption(cameras)
            {
                IconSpecifier = RadialMenuIconSpecifier.With((EntProtoId) "SurveillanceCameraEngineering"),
                ToolTip = Loc.GetString("cyberdeck-wheel-cameras"),
            });

        menu.SetButtons(programs);
        menu.OnClose += () =>
        {
            if (_wheel == menu)
                _wheel = null;
        };
        menu.Open();
        menu.OpenOverMouseScreenPosition();
    }

    private sealed class CyberdeckOverlay : Overlay
    {
        private static readonly ProtoId<ShaderPrototype> Shader = "SisCyberdeckCrt";
        private readonly CyberdeckVisualSystem _system;
        private readonly ShaderInstance _shader;

        public override OverlaySpace Space => OverlaySpace.WorldSpace;
        public override bool RequestScreenTexture => true;

        public CyberdeckOverlay(CyberdeckVisualSystem system, IPrototypeManager prototypes)
        {
            _system = system;
            _shader = prototypes.Index(Shader).InstanceUnique();
        }

        protected override void DisposeBehavior()
        {
            _shader.Dispose();
            base.DisposeBehavior();
        }

        protected override bool BeforeDraw(in OverlayDrawArgs args)
            => _system.CanDisplay() &&
                _system.TryComp<EyeComponent>(_system._operator, out var eye) && args.Viewport.Eye == eye.Eye;

        protected override void Draw(in OverlayDrawArgs args)
        {
            if (ScreenTexture == null)
                return;

            var handle = args.WorldHandle;
            _shader.SetParameter("SCREEN_TEXTURE", ScreenTexture);
            handle.UseShader(_shader);
            handle.DrawRect(args.WorldBounds, Color.White);
            handle.UseShader(null);
        }
    }
}
