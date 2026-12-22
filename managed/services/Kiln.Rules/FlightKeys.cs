// SPDX-License-Identifier: MIT
// Character flight's flight key (game client; since 0.2.0-dev.32.37, asked for by a controller player on 12-10). The
// player picks how character flight takes off in Settings > Kiln > Character flight (character-flight-client.json; the
// creative menu's Character flight panel shows the same pick as chips):
//  - Jump (the default): airborne, the character takes off, as before;
//  - Flight key: Kiln's flight key turns flight on and off, so a jump stays a jump while it is off. While it is on, the
//    character walks, runs and sprints on the ground and takes off as soon as it leaves the ground; Kiln's up and down
//    keys (controller Y and B by default, rebindable on Kiln's Keys page) climb and sink.
// A server's rule set may ask for the flight key too (PlayerRules.CharacterFlightTakeoff): the server's KILN_RULES_FLIGHT_KEY
// then counts like the player's own pick here.
// The pick and the key's state go to the server over kiln:rules (RulesNet message 4); the server's rules decide whether
// there is a flight at all and send KILN_RULES_FLIGHT_KEY / FLIGHT_ON to both worlds (RulesRuntime.WithFlightKey). Up and
// down press the game's own Jump and Sneak in this game's input (kiln.client.game_input), so they reach the server in the
// replicated input like a held key: no extra message per press, nothing the server has to trust.
//
// The flight keys fire only while the flight key take-off is in effect (the pick, or the server's rule), and a flight key
// press is kept from the game only when it turns Kiln's flight on or off: Pad:RB+LS is also Creative Mode's (Nexus 146)
// flight key, and a controller player who never picked the flight key keeps every button as the game (and that mod) has it.
// Turning the key on does not lift the character by itself (no automatic jump): the request asked to walk and sprint on
// the ground while flight is on, and a jump pressed before the server's FLIGHT_ON reaches this game would be a plain jump
// (and a second press in the air the glider). Up (or jump) takes off.
//
// With a build tool out (the Construction Hammer, a blueprint, a pickaxe: equipment slot BuildTool), flight could not sink or
// go faster by the game's own keys (0.2.0-dev.33.4, the 12-12 report: with the hammer out Kiln's flight did not answer sneak
// or sprint, default or rebound; Creative Mode flew on its own keys). Flight reads only the game's Sneak and Sprint bits of the
// replicated input (flight.cpp mover_pre), and with a build tool out they do not arrive; which layer of the game drops them
// (its key handling, as the build mode's own use of those keys suggests, or a program on the way) was not traced, so the keys
// below do not depend on it. They are Kiln's own bindings (keyboard C and LeftShift by default, the keys Creative Mode uses; the
// Keys page's Controller column takes a button), read by Kiln's key dispatch before the game's. While the rules fly the
// character, a build tool is held and the character is flying, a held sink key presses the game's Sneak and a held fast key its
// Sprint at the input sample (kiln.client.game_input), so they reach the server and the prediction in the replicated input like
// the game's own keys; nothing else changes. The keys never consume the key: the game still sees it, and build mode keeps every
// use it has for it. Without a build tool the game's own sneak and sprint work as before and Kiln adds nothing. The first press
// logs the game's own sneak and sprint at that sample (kiln.log), which says on a real client whether the game drops them.
namespace Kiln;

/// <summary>Kiln's config "character-flight" (client): kiln/config/character-flight-client.json (Settings > Kiln > Character flight).</summary>
[Comment("Character flight in this game (when a server or creative mode lets your character fly).")]
internal sealed class FlightSettings
{
    [Comment("How character flight takes off. Jump: a jump (or a step off a ledge) starts the flight, as before. FlightKey: " +
             "Kiln's flight key (controller RB + left stick click, keyboard F6) turns flight on and off, so a jump stays a jump; " +
             "while it is on you walk and sprint on the ground and fly as soon as you leave it, and the up and down keys " +
             "(controller Y and B by default) climb and sink. Keys: Kiln menu > Keys. A server's own rule may choose for you.")]
    public CharacterFlightTakeoff Takeoff { get; set; } = CharacterFlightTakeoff.Jump;
}

internal static class FlightKeys
{
    public const string ToggleId = "kiln.flight.toggle", KeyboardToggleId = "kiln.flight.toggle.keyboard", UpId = "kiln.flight.up",
        DownId = "kiln.flight.down", SinkId = "kiln.flight.sink", FastId = "kiln.flight.fast";
    // The controller's toggle is Creative Mode's own flight chord (hold RB, press the left stick); the keyboard's is in the
    // function row with Kiln's other keys (F7 the creative menu, F9 ShroudForge), away from the game's play keys.
    public const string ToggleDefault = "Pad:RB+LS", KeyboardToggleDefault = "F6", UpDefault = "Pad:Y", DownDefault = "Pad:B";
    // The keyboard's sink and fast keys for a flight with a build tool out: Creative Mode's own (C sinks, Left Shift flies fast).
    public const string SinkDefault = "C", FastDefault = "LeftShift";
    internal const string ConfigName = "character-flight";

    private static readonly object Lock = new();
    private static ModConfig<FlightSettings>? _config;
    private static KeyBinding? _toggle, _keyboardToggle, _upKey, _downKey, _sinkKey, _fastKey;
    private static IDisposable? _sample;
    private static bool _started, _sampleTried;
    private static int _told;  // the first build tool press is logged once
    private static volatile bool _on, _up, _down, _steer, _sink, _fast, _build;

    /// <summary>The player's pick (Jump until the config is read).</summary>
    public static CharacterFlightTakeoff Takeoff => _config?.Value.Takeoff is { } t && Enum.IsDefined(t) ? t : CharacterFlightTakeoff.Jump;

    /// <summary>The creative menu's chips: the pick changed. False when the config is not there (no UI, a server).</summary>
    public static bool SetTakeoff(CharacterFlightTakeoff takeoff)
    {
        if (_config is not { } c || !Enum.IsDefined(takeoff)) return false;
        if (c.Value.Takeoff == takeoff) return true;
        c.Value.Takeoff = takeoff;
        c.Save();
        if (!Active(takeoff, RulesNet.Local.Flags)) _on = false;  // a server's rule for the flight key keeps it (Keep)
        return true;
    }

    /// <summary>Game client only: the config, the four keys and the client tick.</summary>
    public static void Start()
    {
        lock (Lock)
        {
            if (_started) return;
            _started = true;
        }
        try
        {
            if (!Client.IsClient || !Ui.Available) return;
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException)
        {
            return;  // no Kiln.Ui (a dedicated server's host folder)
        }
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // Kiln's, not the mod whose tick happened to start it
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            _config = Config.Find(ConfigName + "-client") as ModConfig<FlightSettings> ??
                      Config.Register<FlightSettings>(ConfigKind.Client, ConfigName);
            var category = KilnText.T("flight.key.category");
            _toggle = KeyBindings.Register(ToggleId, ToggleDefault, Toggle, KilnText.T("flight.key.toggle"), category);
            _keyboardToggle = KeyBindings.Register(KeyboardToggleId, KeyboardToggleDefault, Toggle, KilnText.T("flight.key.toggle_keyboard"), category);
            _upKey = KeyBindings.Register(UpId, UpDefault, null, KilnText.T("flight.key.up"), category);
            _downKey = KeyBindings.Register(DownId, DownDefault, null, KilnText.T("flight.key.down"), category);
            _upKey.OnPress = () => _up = true;
            _upKey.OnRelease = () => _up = false;
            _downKey.OnPress = () => _down = true;
            _downKey.OnRelease = () => _down = false;
            _upKey.Enabled = _downKey.Enabled = false;  // only while the flight key has flight on: the buttons are the game's otherwise
            // the keys for a flight with a build tool out: never kept from the game (build mode keeps its own use of them),
            // and off until the rules carry flight (Follow/Tick)
            _sinkKey = KeyBindings.Register(SinkId, SinkDefault, null, KilnText.T("flight.key.sink"), category);
            _fastKey = KeyBindings.Register(FastId, FastDefault, null, KilnText.T("flight.key.fast"), category);
            _sinkKey.Consume = _fastKey.Consume = false;
            _sinkKey.AnyModifiers = _fastKey.AnyModifiers = true;  // Left Shift held for fast, then C: both, a fast sink
            _sinkKey.OnPress = () => _sink = true;
            _sinkKey.OnRelease = () => _sink = false;
            _fastKey.OnPress = () => _fast = true;
            _fastKey.OnRelease = () => _fast = false;
            _sinkKey.Enabled = _fastKey.Enabled = false;
            Follow(Takeoff, 0);  // the toggles too: only once the flight key take-off is in effect
            KilnText.Changed += Relabel;
            Client.Tick += Tick;
            RulesRuntime.Log(LogLevel.Info, $"character flight: take-off by {Takeoff} (Settings > Kiln > Character flight); flight key " +
                                            $"{_toggle.Key} / {_keyboardToggle.Key}, up {_upKey.Key}, down {_downKey.Key}");
        }
        catch (Exception e)
        {
            RulesRuntime.Log(LogLevel.Warn, $"character flight's flight key unavailable: {e.Message}");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    private static void Relabel()
    {
        try
        {
            var category = KilnText.T("flight.key.category");
            foreach (var (b, key) in new[]
                     {
                         (_toggle, "flight.key.toggle"), (_keyboardToggle, "flight.key.toggle_keyboard"), (_upKey, "flight.key.up"),
                         (_downKey, "flight.key.down"), (_sinkKey, "flight.key.sink"), (_fastKey, "flight.key.fast"),
                     })
                if (b is not null)
                {
                    b.Description = KilnText.T(key);
                    b.Category = category;
                }
        }
        catch (Exception)
        {
            // no UI
        }
    }

    /// <summary>The flight key take-off is in effect for this game: the player's pick, or the server's rule
    /// (<paramref name="flags"/>: KILN_RULES_* of RulesNet.Local carries KILN_RULES_FLIGHT_KEY). Only then do the flight
    /// keys fire at all.</summary>
    internal static bool Active(CharacterFlightTakeoff pick, uint flags) =>
        pick == CharacterFlightTakeoff.FlightKey || (flags & RulesNative.FlightKey) != 0;

    /// <summary>A press of the flight key turns Kiln's flight on or off now: the server's rules carry character flight by
    /// the flight key. Only then is the press kept from the game (and from another mod on the same chord).</summary>
    internal static bool Acts(uint flags) =>
        (flags & (RulesNative.CharacterFlight | RulesNative.FlightKey)) == (RulesNative.CharacterFlight | RulesNative.FlightKey);

    /// <summary>What a press of the flight key does: the next state of the key, and the text to show (a KilnText key, null
    /// for none), from the player's pick and the rules this game applies now (<paramref name="flags"/>: KILN_RULES_* of
    /// RulesNet.Local). <paramref name="quiet"/>: say nothing when the press does nothing for Kiln (Creative Mode runs here,
    /// whose own flight key is the same controller chord).</summary>
    internal static (bool On, string? Toast) Toggle(bool on, CharacterFlightTakeoff pick, uint flags, bool quiet = false)
    {
        if (Acts(flags)) return on ? (false, "flight.toast.off") : (true, "flight.toast.on");
        if (quiet || !Active(pick, flags)) return (false, null);
        // the pick is the flight key, but this server's rules do not fly the player by it
        return (false, (flags & RulesNative.CharacterFlight) == 0 ? "flight.toast.no_flight" : "flight.toast.jump_here");
    }

    /// <summary>Whether the up and down keys steer now: the server's rules for this game say the flight key has flight on.</summary>
    internal static bool Steers(uint flags) =>
        (flags & (RulesNative.CharacterFlight | RulesNative.FlightKey | RulesNative.FlightOn)) ==
        (RulesNative.CharacterFlight | RulesNative.FlightKey | RulesNative.FlightOn);

    /// <summary>What a sample presses: up is the game's Jump (climb, and a take-off from the ground), down its Sneak (sink,
    /// and the landing), only while the keys steer.</summary>
    internal static (bool Jump, bool Sneak) Presses(bool steers, bool up, bool down) => (steers && up, steers && down);

    /// <summary>The rules this game applies fly the character (character flight or NoClip): Kiln's sink and fast keys are
    /// on only then.</summary>
    internal static bool Flies(uint flags) => (flags & (RulesNative.CharacterFlight | RulesNative.NoClip)) != 0;

    /// <summary>The number of keen::EquipmentSlotType.BuildTool (the Construction Hammer, blueprints, pickaxes and water
    /// containers) in <paramref name="values"/>, the enum's names and numbers from the running build's reflection; null when
    /// the build has no such name or no reflection. By name, never a number compiled in: a game update renumbers enums.</summary>
    internal static byte? ResolveBuildToolSlot(IReadOnlyList<(string Name, long Value)>? values)
    {
        if (values is null) return null;
        foreach (var (name, value) in values)
            if (name == "BuildTool") return value is >= 0 and <= byte.MaxValue ? (byte)value : null;
        return null;
    }

    /// <summary>The held item is a build tool (<paramref name="equipSlot"/>: its <c>ItemInfo.EquipSlot</c>; null for none or an
    /// item the catalog does not know; <paramref name="buildToolSlot"/>: <see cref="ResolveBuildToolSlot"/>'s answer, null
    /// when the build's reflection cannot say, which reads as no build tool).</summary>
    internal static bool IsBuildTool(byte? equipSlot, byte? buildToolSlot) => equipSlot is not null && equipSlot == buildToolSlot;

    /// <summary>What a sample presses for a flight with a build tool out: the game's Sneak for a held sink key and its Sprint
    /// for a held fast key, only while the rules fly the character (<paramref name="flies"/>), a build tool is held and the
    /// character is flying (<paramref name="flying"/>: the game's locomotion state is BuildingFlying; null when it cannot be
    /// read, which counts as flying: the rules and the keys have asked for it). Without a build tool the game's own keys work
    /// and nothing is pressed, and neither on the ground (<c>flying</c> false): a build mode's own use of those keys stays.</summary>
    internal static (bool Sneak, bool Sprint) BuildToolPresses(bool flies, bool buildTool, bool? flying, bool sink, bool fast) =>
        flies && buildTool && flying != false ? (sink, fast) : (false, false);

    /// <summary>The key's state after the rules changed: when flight leaves the rules (turned off, a building area left,
    /// another server) or the flight key take-off is no longer in effect, the key is off again, so flight never starts by
    /// itself later. (The key only turns on while the rules carry flight by the key: <see cref="Toggle(bool, CharacterFlightTakeoff, uint, bool)"/>.)</summary>
    internal static bool Keep(bool on, CharacterFlightTakeoff pick, uint flags) =>
        on && Active(pick, flags) && (flags & RulesNative.CharacterFlight) != 0;

    // The toggles fire only while the flight key take-off is in effect, and keep the press from the game only when it acts.
    private static void Follow(CharacterFlightTakeoff pick, uint flags)
    {
        var active = Active(pick, flags);
        var acts = active && Acts(flags);
        foreach (var b in new[] { _toggle, _keyboardToggle })
        {
            if (b is null) continue;
            if (b.Enabled != active) b.Enabled = active;
            if (b.Consume != acts) b.Consume = acts;
        }
    }

    private static void Toggle()
    {
        var flags = RulesNet.Local.Flags;
        bool quiet;
        try
        {
            quiet = CreativeFlame.Running;  // the same chord is Creative Mode's flight key: a press that does nothing here is its
        }
        catch (Exception)
        {
            quiet = false;
        }
        var (on, toast) = Toggle(_on, Takeoff, flags, quiet);
        _on = on;
        if (!on) Steer(false);  // up and down stop at once, not a tick later
        RulesNet.SetLocalInput(new(Takeoff, _on));
        if (toast is null) return;
        var key = _upKey?.Key.ToString() ?? UpDefault;
        var down = _downKey?.Key.ToString() ?? DownDefault;
        try
        {
            Hud.Toast(KilnText.T(toast, ("up", key), ("down", down)), toast is "flight.toast.on" or "flight.toast.off" ? ToastKind.Info : ToastKind.Warning, 3);
        }
        catch (Exception)
        {
            // no HUD: kiln.log has the rules line
        }
    }

    // The sink and fast keys follow the rules: they listen only while the rules fly the character, and the input sample is hooked
    // at the first time they do (a game whose rules never fly the character never hooks game input for them).
    private static void FollowBuildKeys(bool flies)
    {
        if (flies == _build) return;
        _build = flies;
        if (_sinkKey is not null) _sinkKey.Enabled = flies;
        if (_fastKey is not null) _fastKey.Enabled = flies;
        if (!flies) _sink = _fast = false;  // a held key's release no longer reaches a disabled key
        if (flies) EnsureSample();
    }

    private static void Steer(bool steers)
    {
        if (steers == _steer) return;
        _steer = steers;
        if (_upKey is not null) _upKey.Enabled = steers;
        if (_downKey is not null) _downKey.Enabled = steers;
        if (!steers) _up = _down = false;  // a held button's release no longer reaches a disabled key
        if (steers) EnsureSample();
    }

    // The client's tick: the keys follow the rules this game applies, and the pick and key go to the server when they change.
    private static void Tick(in TickInfo _)
    {
        try
        {
            var flags = RulesNet.Local.Flags;
            var pick = Takeoff;
            if (_on && !Keep(_on, pick, flags)) _on = false;
            Follow(pick, flags);
            Steer(Steers(flags) && _on);
            FollowBuildKeys(Flies(flags));
            // On is sent whatever the pick: a server's rule may ask for the flight key for a player who picked Jump
            RulesNet.SetLocalInput(new(pick, _on));
        }
        catch (Exception)
        {
            // no rules channel yet
        }
    }

    // keen::EquipmentSlotType.BuildTool of this build, by name from kiln.types (read once the reflection is there)
    private static byte? _buildToolSlot;

    private static byte? BuildToolSlot()
    {
        if (_buildToolSlot is { } known) return known;
        if (!GameTypes.Available) return null;
        var slot = ResolveBuildToolSlot(GameTypes.Find("keen::EquipmentSlotType")?.EnumValues);
        _buildToolSlot = slot;
        return slot;
    }

    // The sample's held item is a build tool (Kiln.Items' catalog: equipment slot BuildTool).
    private static bool HoldsBuildTool(in GameInputSample s)
    {
        try
        {
            return s.HeldItem is { } id && IsBuildTool(Items.Get(id)?.EquipSlot, BuildToolSlot());
        }
        catch (Exception)
        {
            return false;  // no catalog: nothing is pressed, the game's own keys stay as they are
        }
    }

    // Whether the local character is in the flying locomotion state (the game's BuildingFlying, the state Kiln's flight and
    // NoClip put it in); null when the game cannot say.
    private static bool? FlyingNow(EntityId player)
    {
        try
        {
            return PlayerStates.Check(player, PlayerStateId.LocomotionBuildingFlying);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Game input is hooked at its first use: once someone flies with the flight key, or the rules fly the character (the sink
    // and fast keys with a build tool out).
    private static void EnsureSample()
    {
        if (_sampleTried) return;
        _sampleTried = true;
        _sample = GameInput.ServiceOnSample("kiln.rules.flight-keys", static (ref GameInputSample s) =>
        {
            var (jump, sneak) = Presses(_steer, _up, _down);
            if (jump) s.Press(GameAction.Jump);
            if (sneak) s.Press(GameAction.Sneak);
            if (_build && (_sink || _fast))  // cheap first: the held item and the state are read only while a key is down
            {
                var (sink, fast) = BuildToolPresses(true, HoldsBuildTool(in s), FlyingNow(s.Player), _sink, _fast);
                if ((sink || fast) && Interlocked.Exchange(ref _told, 1) == 0)
                    RulesRuntime.Log(LogLevel.Info, $"character flight: a build tool is out ({s.HeldItem}), so the sink and fast keys press the game's " +
                                                    $"sneak and sprint (the game's own: sneak {(s.IsHeld(GameAction.Sneak) ? "held" : "not held")}, " +
                                                    $"sprint {(s.IsHeld(GameAction.Sprint) ? "held" : "not held")} at this sample)");
                if (sink) s.Press(GameAction.Sneak);
                if (fast) s.Press(GameAction.Sprint);
            }
        }, out var why);
        RulesRuntime.Log(_sample is null ? LogLevel.Warn : LogLevel.Info, _sample is null
            ? $"character flight: the up and down keys cannot press the game's jump and sneak here ({why}); jump and sneak still climb and sink"
            : "character flight: the up and down keys press the game's jump and sneak (kiln.client.game_input)");
    }
}
