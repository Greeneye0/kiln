// SPDX-License-Identifier: MIT
// The owner's game: its cache of the server's view of its pets (channel kiln:pets v1), and the built-in bar and recovery
// markers drawn from one captured snapshot per frame (19d §4.8, §5.4). Drawing never sends or waits; disabling the bar
// changes nothing in the game. A vanilla server, or one without Kiln.Pets, sends nothing: no bar.
namespace Kiln;

/// <summary>
/// This game's view of its owner's pets, as the server sends it, and the built-in pet bar. Read <see cref="Snapshot"/> to
/// draw a HUD of your own (and turn the built-in one off with <see cref="Configure"/>). Since 0.2.0-dev.32.
/// </summary>
/// <remarks>
/// <para>Client only. The server sends each owner a full, bounded snapshot of their own pets on the channel <c>kiln:pets</c>
/// (never anyone else's, never a delta). It carries no entity to resolve and changes no gameplay: a HUD is only a picture.
/// A vanilla server, or one without Kiln.Pets, sends nothing: <see cref="State"/> stays
/// <see cref="PetViewState.Disconnected"/> and there is no bar.</para>
/// <para>Threads: <see cref="Snapshot"/>, <see cref="State"/>, <see cref="Options"/> and <see cref="Configure"/> are safe from
/// any thread, including the render thread; read <see cref="Snapshot"/> once per frame and use that one value. The two events
/// are posted on the client main thread. To act on a pet (summon, order, revive), send the player's choice to the server
/// and call <see cref="Pets"/> there: this class has no request methods.</para>
/// </remarks>
/// <example>
/// Turn the built-in bar off and draw a line per pet yourself:
/// <code>
/// PetsClient.Configure(new PetHudOptions(Enabled: false));
/// Events.On&lt;RenderFrameEvent&gt;(f =&gt;
/// {
///     if (PetsClient.State != PetViewState.Current || PetsClient.Snapshot is not { } view) return;
///     float y = 40 * f.Scale;
///     foreach (PetViewEntry pet in view.Entries)
///     {
///         f.Draw.Text(20 * f.Scale, y, $"{pet.DisplayName}  {pet.Current}/{pet.Maximum}  {pet.Life}", new Color(240, 240, 240, 255), 14 * f.Scale);
///         y += 18 * f.Scale;
///     }
/// });
/// </code>
/// </example>
/// <seealso cref="Pets"/>
/// <seealso cref="PetOwnerView"/>
/// <seealso cref="PetOwnerViewChangedEvent"/>
/// <seealso href="https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/services/pets.md">Pets service</seealso>
[ClientOnly]
public static class PetsClient
{
    private static readonly PetViewCache Cache = new();
    private static PetHudOptions _options = new();
    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
    private static NetChannel? _channel;
    private static PetViewState _posted = PetViewState.Disconnected;
    private static readonly object Gate = new();
    private static readonly PetCommandClient Commands = new();

    /// <summary>The latest view, or null (none received, disconnected). One immutable snapshot: read it once per frame. It may be
    /// stale: check <see cref="State"/> before drawing it as current.</summary>
    /// <exception cref="KilnUnavailableException"><c>pets.hud.client</c> is off (no channel or no renderer here: a
    /// dedicated server, a game without Kiln.Network).</exception>
    [AnyThread, RequiresCapability(Pets.Caps.HudClient)]
    public static PetOwnerView? Snapshot
    {
        get
        {
            RequireHud("PetsClient.Snapshot");
            return Cache.View;
        }
    }

    /// <summary>Whether <see cref="Snapshot"/> is current, stale (no keepalive for 3 s) or there is none. The built-in bar draws
    /// only while it is <see cref="PetViewState.Current"/>.</summary>
    [AnyThread]
    public static PetViewState State
    {
        get
        {
            lock (Gate)
            {
                Cache.Tick(Now);
                return Cache.State;
            }
        }
    }

    /// <summary>The built-in bar's options on this game: the defaults until <see cref="Configure"/> sets others.</summary>
    [AnyThread]
    public static PetHudOptions Options => Volatile.Read(ref _options);

    /// <summary>Sets where and whether the built-in bar draws (this game only; never a server state). Not saved: set it again each
    /// session (a mod's <c>OnLoad</c>). Posts <see cref="PetHudOptionsChangedEvent"/>.</summary>
    /// <param name="options">The options: whether the bar and the recovery markers draw, and the bar's place and width.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">An anchor outside 0..1, a width outside 80..600, or a value that is not finite.</exception>
    /// <exception cref="KilnUnavailableException"><c>pets.hud.client</c> is off (no built-in bar here).</exception>
    /// <example><code>
    /// PetsClient.Configure(new PetHudOptions(AnchorX: 0.02, AnchorY: 0.5, WidthPixels: 260));   // move it left and up
    /// PetsClient.Configure(new PetHudOptions(Enabled: false, RecoveryMarkers: false));         // hide it all
    /// </code></example>
    [AnyThread, RequiresCapability(Pets.Caps.HudClient)]
    public static void Configure(PetHudOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!double.IsFinite(options.AnchorX) || options.AnchorX is < 0 or > 1) throw new ArgumentException($"AnchorX {options.AnchorX} is outside 0..1", nameof(options));
        if (!double.IsFinite(options.AnchorY) || options.AnchorY is < 0 or > 1) throw new ArgumentException($"AnchorY {options.AnchorY} is outside 0..1", nameof(options));
        if (!double.IsFinite(options.WidthPixels) || options.WidthPixels is < 80 or > 600) throw new ArgumentException($"WidthPixels {options.WidthPixels} is outside 80..600", nameof(options));
        RequireHud("PetsClient.Configure");
        Volatile.Write(ref _options, options);
        Events.Enqueue(new PetHudOptionsChangedEvent(options));
    }

    private static double Now => Clock.Elapsed.TotalSeconds;

    // the row the members declare: any thread (a read of the capability registry; the reason text is the row's own)
    private static void RequireHud(string api)
    {
        if (PetsRuntime.TestRows || Capabilities.Is(Pets.Caps.HudClient)) return;
        throw ServiceCaps.Unavailable(Pets.Caps.HudClient, $"{api}: this game shows no pets");
    }

    /// <summary>Sends a command for one of this game's owner's pets to the server (channel <c>kiln:pets</c>): an explicit
    /// action of the player (a key, a button of your HUD), never something a frame sends by itself. The server runs it as
    /// the owner's own request, with every rule of the pet (only the owner's pets, its target rule, its revive cost), unless a
    /// mod refuses it there (<see cref="PetCommandRequestedEvent"/>). The task ends with the server's answer (client main
    /// thread), or <c>NoAnswer</c> after 10 s (a server without Kiln.Pets' commands), <c>Disconnected</c>, or <c>NotSent</c>
    /// (no Kiln server). Resending the same <see cref="PetCommand.RequestId"/> is the same request.</summary>
    /// <exception cref="ArgumentException">No pet, no request id, an unknown kind, an attack without a target, or a
    /// cancel without the revive's request.</exception>
    [ClientOnly, RequiresCapability(Pets.Caps.Commands)]
    public static Task<PetCommandAnswer> Send(PetCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Pet.IsNone) throw new ArgumentException("no pet", nameof(command));
        if (command.RequestId == Guid.Empty) throw new ArgumentException("a command needs a request id (a new Guid per action)", nameof(command));
        if (!Enum.IsDefined(command.Kind)) throw new ArgumentException($"{command.Kind} is not a pet command", nameof(command));
        if (command.Kind == PetCommandKind.Attack && command.Target.IsNone) throw new ArgumentException("an attack needs a target", nameof(command));
        if (command.Kind == PetCommandKind.CancelRevive && command.ReviveRequest == Guid.Empty)
            throw new ArgumentException("a cancel names the revive's request (PetViewEntry.ReviveRequest)", nameof(command));
        var channel = _channel;
        return Commands.Send(command, bytes => channel is not null && Network.Server is { State: NetPeerState.Ready } server &&
                                               channel.SendRaw(server, PetCommandCodec.CommandMessage, bytes));
    }

    /// <summary>Opens the channel on a game client (server: the publisher's own side) and subscribes the bar.</summary>
    internal static void Start()
    {
        lock (Gate)
        {
            if (_channel is not null || !Network.Available) return;
            try
            {
                _channel = Network.Channel("kiln:pets", "1", required: false, maxMessageBytes: PetViewCodec.MaxBytes);
                _channel.OnRaw(OnRaw);
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException)
            {
                PetsRuntime.Log(LogLevel.Warn, $"Kiln.Pets: the channel kiln:pets did not open: {e.Message}");
            }
        }
    }

    internal static NetChannel? Channel => _channel;

    // client main thread: a snapshot from the server (only the server peer's are taken), or a command's answer; server tick
    // thread: an owner's command (PetsRuntime's host)
    private static void OnRaw(NetContext ctx, ushort id, ReadOnlySpan<byte> body)
    {
        if (id == PetCommandCodec.CommandMessage && !ctx.Sender.IsServer)
        {
            PetsRuntime.ReceiveCommand(ctx.Sender, body);
            return;
        }
        if (id == PetCommandCodec.AnswerMessage && ctx.Sender.IsServer)
        {
            if (PetCommandCodec.ReadAnswer(body, out var bad) is { } answer) Commands.Answer(answer);
            else PetsRuntime.Log(LogLevel.Debug, $"Kiln.Pets: a pet command's answer was refused: {bad}");
            return;
        }
        if (id == PetViewCodec.OrdersMessage && ctx.Sender.IsServer)
        {
            if (PetViewCodec.ReadOrders(body, out var why) is { } orders) Receive(orders);
            else PetsRuntime.Log(LogLevel.Debug, $"Kiln.Pets: a view's order states were refused: {why}");
            return;
        }
        if (id != PetViewCodec.ViewMessage || !ctx.Sender.IsServer) return;
        var view = PetViewCodec.Read(body, out var error);
        if (view is null)
        {
            PetsRuntime.Log(LogLevel.Debug, $"Kiln.Pets: a pet view was refused: {error}");
            return;
        }
        Receive(view);
    }

    internal static void Receive(PetViewOrders orders)
    {
        lock (Gate) Cache.Orders(orders);
    }

    internal static bool Receive(PetOwnerView view)
    {
        bool taken;
        lock (Gate)
        {
            taken = Cache.Accept(view, Now);
            if (taken) view = Cache.View!;   // with its order states
        }
        if (!taken) return false;
        Events.Enqueue(new PetOwnerViewChangedEvent(view));
        PostState();
        return true;
    }

    internal static void Disconnected()
    {
        bool had;
        lock (Gate) had = Cache.Clear();
        Commands.Disconnected();
        if (had) PostState();
    }

    private static void PostState()
    {
        var now = State;
        if (now == _posted) return;
        _posted = now;
        Events.Enqueue(new PetViewStateChangedEvent(now));
    }

    internal static void ResetForTests()
    {
        lock (Gate) Cache.Clear();
        _options = new PetHudOptions();
        _posted = PetViewState.Disconnected;
    }

    // render thread: the bar and the markers, from one captured snapshot; nothing is sent or awaited here
    internal static void Draw(RenderFrameEvent f)
    {
        if (Network.Server is not { State: NetPeerState.Ready })
        {
            if (Cache.View is not null) Disconnected();
            return;
        }
        var state = State;
        if (state != _posted) PostState();
        if (state != PetViewState.Current) return;   // stale or none: the bar is hidden until the next snapshot
        var view = Cache.View;
        var o = Options;
        foreach (var row in PetHudLayout.Rows(view, o, f.Width, f.Height, f.Scale))
        {
            var d = f.Draw;
            d.FillRect(row.X, row.Y, row.X + row.Width, row.Y + row.BarHeight, new Color(0, 0, 0, 160), 3);
            var fill = row.Entry.Life == PetLife.Downed ? new Color(150, 60, 60, 220) : new Color(70, 190, 90, 230);
            d.FillRect(row.X, row.Y, row.X + row.Width * row.Fraction, row.Y + row.BarHeight, fill, 3);
            if (row.Entry.Transition == PetTransition.Reviving && row.Entry.ReviveDuration > TimeSpan.Zero)
            {
                var p = Math.Clamp((float)(row.Entry.ReviveElapsed / row.Entry.ReviveDuration), 0f, 1f);
                d.FillRect(row.X, row.Y + row.BarHeight, row.X + row.Width * p, row.Y + row.BarHeight + 2 * f.Scale, new Color(80, 200, 255, 230));
            }
            d.Text(row.X + 4 * f.Scale, row.Y + 1, $"{row.Entry.DisplayName}  {row.Entry.Current}/{row.Entry.Maximum}  {row.Status}", new Color(240, 240, 240, 255), 12 * f.Scale);
        }
        if (!o.RecoveryMarkers || view is null || !f.Camera.Valid) return;
        foreach (var e in view.Entries)
            if (e.ShowMarker && e.Presence == PetPresence.RecoveryAnchor && e.RecoveryAnchor is { } a)
            {
                // a UI marker only: never a target or an interaction entity
                f.World.Circle(a, 0.8, new Color(80, 220, 255, 220));
                f.World.Label(a, e.DisplayName, new Color(80, 220, 255, 255));
            }
    }
}

/// <summary>This game got a new view of its owner's pets. Client main thread. Since 0.2.0-dev.32.</summary>
[ClientOnly]
public sealed class PetOwnerViewChangedEvent : KilnEvent
{
    internal PetOwnerViewChangedEvent(PetOwnerView view) => View = view;
    /// <summary>The new view.</summary>
    public PetOwnerView View { get; }
}

/// <summary>This game's view went current, stale or away. Client main thread. Since 0.2.0-dev.32.</summary>
[ClientOnly]
public sealed class PetViewStateChangedEvent : KilnEvent
{
    internal PetViewStateChangedEvent(PetViewState state) => State = state;
    /// <summary>The state now.</summary>
    public PetViewState State { get; }
}

/// <summary>The built-in bar's options changed (<see cref="PetsClient.Configure"/>). Client main thread. Since 0.2.0-dev.32.</summary>
[ClientOnly]
public sealed class PetHudOptionsChangedEvent : KilnEvent
{
    internal PetHudOptionsChangedEvent(PetHudOptions options) => Options = options;
    /// <summary>The options now.</summary>
    public PetHudOptions Options { get; }
}
