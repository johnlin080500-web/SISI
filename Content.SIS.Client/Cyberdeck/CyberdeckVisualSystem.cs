// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared.GameTicking;
using Content.Shared.Interaction;
using Content.SIS.Shared.Cyberdeck;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Shared.Enums;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;
using System.Numerics;

namespace Content.SIS.Client.Cyberdeck;

public sealed partial class CyberdeckVisualSystem : EntitySystem
{
    [Dependency] private IGameTiming _time = default!;
    [Dependency] private IOverlayManager _overlays = default!;
    [Dependency] private IPlayerManager _players = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private SharedTransformSystem _transform = default!;

    private CyberdeckOverlay? _overlay;
    private EntityUid? _operator;
    private EntityUid? _target;
    private TimeSpan _expires;
    private float _range;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeNetworkEvent<CyberdeckVisualEvent>(OnVisual);
        SubscribeNetworkEvent<RoundRestartCleanupEvent>(_ => Clear());
        SubscribeNetworkEvent<RoundEndMessageEvent>(_ => Clear());
        SubscribeLocalEvent<LocalPlayerDetachedEvent>(_ => Clear());
    }

    public override void Shutdown()
    {
        Clear();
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
        _expires = args.Expires;
        _range = args.Range;
        _overlay = new CyberdeckOverlay(this, _prototypes);
        _overlays.AddOverlay(_overlay);
    }

    private bool CanDisplay()
        => _time.CurTime < _expires && _operator is {} user && user == _players.LocalEntity &&
            _target is {} target && !TerminatingOrDeleted(user) && !TerminatingOrDeleted(target) &&
            _interaction.InRangeUnobstructed(user, target, _range);

    private void Clear()
    {
        if (_overlay != null)
        {
            _overlays.RemoveOverlay(_overlay);
            _overlay.Dispose();
        }

        _overlay = null;
        _operator = null;
        _target = null;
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
            if (ScreenTexture == null || _system._target is not {} target)
                return;

            var viewport = args.Viewport;
            var world = _system._transform.GetWorldPosition(target);
            var center = viewport.WorldToLocal(world);
            center.Y = viewport.Size.Y - center.Y;
            var edge = viewport.WorldToLocal(world + new Vector2(0.48f, 0));
            edge.Y = viewport.Size.Y - edge.Y;
            var radius = Math.Max(1, Vector2.Distance(center, edge));

            var handle = args.WorldHandle;
            _shader.SetParameter("SCREEN_TEXTURE", ScreenTexture);
            _shader.SetParameter("target_center", center);
            _shader.SetParameter("target_radius", radius);
            handle.UseShader(_shader);
            handle.DrawRect(args.WorldBounds, Color.White);
            handle.UseShader(null);
        }
    }
}
