// SPDX-License-Identifier: MIT
// GameUserSettings (1.0): what the player set in the game's own options, read from the game's settings file
// (Steam\userdata\<account>\1203620\remote\user_settings.json): the keys and controller buttons of the actions GameInput
// names, and the volumes. Which file, what it holds and the defaults are as GreeneyeDS's Town Portals and Air Time read
// them (MIT, Copyright (c) 2026 Greeneye0).
//
// Nothing is read until a mod asks. The disk is never read on the game's thread: a call hands back the last look and,
// when that is older than two seconds, starts the next one on the pool. A change event is one client-tick handler of the
// subscribing mod, so it ends with the mod and nothing compares without a listener.
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Kiln;

/// <summary>What one action is bound to in the game's own controls (<see cref="GameUserSettings.TryGetBinding"/>). Since
/// 1.0.</summary>
/// <param name="Action">The action, as <see cref="GameInput"/> names it.</param>
/// <param name="Keys">The keys and mouse buttons (up to two; the left and right mouse buttons are virtual keys 1 and 2);
/// empty when the player left it without one; null when this client does not know them: the player never changed them and
/// Kiln does not know the game's default for this action, or set only something Kiln has no key for.</param>
/// <param name="Pad">The controller buttons; null when this client does not know them: the game's controller presets are not
/// in its settings, so without the player's own scheme only Interact is known.</param>
public sealed record GameBinding(GameAction Action, IReadOnlyList<KeyChord>? Keys, PadButtons? Pad)
{
    /// <summary>The keys, to show in a hint: "E", "Left mouse button or F", "not bound", or "unknown".</summary>
    public string DisplayName => Keys == null ? "unknown" : Keys.Count == 0 ? "not bound" : string.Join(" or ", Keys.Select(Name));

    private static string Name(KeyChord key) => key.VirtualKey switch
    {
        1 => "Left mouse button",
        2 => "Right mouse button",
        _ => key.ToString(),
    };
}

/// <summary>The volumes of the game's sound options, each 0 to 1. What a sound of the game plays at is
/// <paramref name="Master"/> times its own. Since 1.0.</summary>
/// <param name="Master">Master volume.</param>
/// <param name="Game">Game sounds.</param>
/// <param name="Voice">Voices.</param>
public readonly record struct GameVolumes(float Master, float Game, float Voice);

/// <summary>What the player set in the game's own options: key and controller bindings and volumes, hosting or joined,
/// without Kiln or the mod on the server. Every answer can be unknown: false until the game's settings file has been read
/// (the first call starts that), where there is none, and on a dedicated server. Since 1.0.</summary>
public static class GameUserSettings
{
    private const long LookEveryMs = 2000;
    private const long MaxFile = 4 * 1024 * 1024;

    // what one look at the file found; Key: the parsed values, to tell a change from another setting's
    internal sealed record Look(IReadOnlyDictionary<GameAction, GameBinding> Bindings, GameVolumes Volumes, string Key);

    private static Look? _last;
    private static long _lookedAt = long.MinValue / 2;
    private static int _looking;

    /// <summary>Tests: the settings file, and the looks run on the asking thread.</summary>
    internal static Func<string?>? PathForTests;

    /// <summary>The keys and buttons <paramref name="action"/> is bound to. False while this client cannot tell. Any
    /// thread. Since 1.0.</summary>
    /// <remarks>With keyboard and mouse the game aims a bow, a staff or a wand with its Block key (the right mouse button
    /// unless the player changed it), so <see cref="GameAction.SecondaryAttack"/> and <see cref="GameAction.Block"/> have the
    /// same <see cref="GameBinding.Keys"/>; on a controller they are two buttons.</remarks>
    /// <example><code>
    /// if (GameUserSettings.TryGetBinding(GameAction.Interact, out var use))
    ///     hint.Text = "Open: " + use.DisplayName;
    /// </code></example>
    [AnyThread, ClientOnly]
    public static bool TryGetBinding(GameAction action, out GameBinding binding)
    {
        if (Current() is { } look && look.Bindings.TryGetValue(action, out var found))
        {
            binding = found;
            return true;
        }
        binding = new GameBinding(action, null, null);
        return false;
    }

    /// <summary>The volumes of the game's sound options. False while this client cannot tell. Any thread. Since 1.0.
    /// </summary>
    /// <example><code>
    /// if (GameUserSettings.TryGetVolumes(out var volume))
    ///     Play(volume.Master * volume.Game);
    /// </code></example>
    [AnyThread, ClientOnly]
    public static bool TryGetVolumes(out GameVolumes volumes)
    {
        volumes = default;
        if (Current() is not { } look) return false;
        volumes = look.Volumes;
        return true;
    }

    /// <summary>Calls <paramref name="changed"/> on the game's main thread when a binding or a volume changes while the
    /// player is in a world (looked at every two seconds). Dispose the result to stop; it also stops when the mod unloads.
    /// Since 1.0.</summary>
    /// <example><code>
    /// var watching = GameUserSettings.OnChanged(() => RedrawHints());
    /// </code></example>
    [ClientOnly]
    public static IDisposable OnChanged(Action changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        const string api = "GameUserSettings.OnChanged";
        // The listener is the calling mod's, from its own thread too, so that it ends with the mod: the handler's code is
        // Kiln's, which Client.Tick alone would take for Kiln's own.
        if (!UiModCalls.TryThreadsMod(api, out var thread)) return UiModCalls.Nothing();
        var mod = thread;
        if (mod == null && !UiModCalls.TryCaller(api, changed, out mod)) return UiModCalls.Nothing();
        UiModCalls.RequireAlive(mod);
        if (mod is { Alive: false }) return UiModCalls.Nothing();
        var watch = new Watch(changed);
        if (thread != null || mod == null) Client.Tick += watch.Tick;
        else
        {
            ModContext.CurrentMod = mod;
            try { Client.Tick += watch.Tick; }
            finally { ModContext.CurrentMod = null; }
        }
        return watch;
    }

    internal sealed class Watch(Action changed) : IDisposable
    {
        private string? _seen = Current()?.Key;
        private long _next;
        private bool _gone;

        public void Tick(in TickInfo tick) => Step(Environment.TickCount64);

        internal void Step(long now)
        {
            if (_gone || now < _next) return;
            _next = now + LookEveryMs;
            if (Current() is not { } look) return;
            var before = _seen;
            _seen = look.Key;
            if (before != null && before != look.Key) changed();  // the first read is not a change
        }

        public void Dispose()
        {
            _gone = true;
            Client.Tick -= Tick;
        }
    }

    // The last look, starting the next one when it is due.
    internal static Look? Current()
    {
        if (Client.IsDedicatedServer) return null;
        if (PathForTests != null)
        {
            Read();
            return _last;
        }
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lookedAt) >= LookEveryMs && Interlocked.CompareExchange(ref _looking, 1, 0) == 0)
        {
            Interlocked.Exchange(ref _lookedAt, now);
            ThreadPool.UnsafeQueueUserWorkItem(static _ =>
            {
                try { Read(); }
                finally { Volatile.Write(ref _looking, 0); }
            }, null);
        }
        return Volatile.Read(ref _last);
    }

    // The disk: never on the game's thread.
    private static void Read()
    {
        try
        {
            var path = PathForTests != null ? PathForTests() : FindInSteam();
            if (path == null || !File.Exists(path) || new FileInfo(path).Length > MaxFile)
            {
                Volatile.Write(ref _last, null);
                return;
            }
            // shared with writers: the game may save its settings, or Steam replace them, in the middle of this read
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            var look = Parse(reader.ReadToEnd());
            if (look != null) Volatile.Write(ref _last, look);  // a file the game is writing now: the look before stands
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            // held by another program for a moment: the look before stands
        }
    }

    private static string? FindInSteam()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var steam = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
        var account = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam\ActiveProcess", "ActiveUser", null) is int id
            ? unchecked((uint)id) : 0;
        foreach (var users in UserFolders(Environment.GetEnvironmentVariable("STEAM_COMPAT_CLIENT_INSTALL_PATH"), steam))
            if (FileOf(users, account) is { } file) return file;
        return null;
    }

    // Steam's userdata folders. Under Proton that is Steam's own folder outside the prefix (`outside`, a Linux path), which
    // the prefix's registry does not name.
    internal static IEnumerable<string> UserFolders(string? outside, string? steam)
    {
        if (outside?.StartsWith('/') == true) yield return "Z:" + outside.Replace('/', '\\') + @"\userdata";
        if (!string.IsNullOrWhiteSpace(steam)) yield return steam + @"\userdata";
    }

    // The settings file of the Steam account signed in now: another account's would be somebody else's keys, so without a
    // file of its own nothing is known. Where the account is not named (0: under Proton always), the newest of those that
    // played on this PC.
    internal static string? FileOf(string users, uint account)
    {
        if (account != 0)
        {
            var own = Path.Combine(users, account.ToString(CultureInfo.InvariantCulture), "1203620", "remote", "user_settings.json");
            return File.Exists(own) ? own : null;
        }
        if (!Directory.Exists(users)) return null;
        string? best = null;
        var bestTime = DateTime.MinValue;
        foreach (var user in Directory.EnumerateDirectories(users))
        {
            var path = Path.Combine(user, "1203620", "remote", "user_settings.json");
            if (!File.Exists(path)) continue;
            var written = File.GetLastWriteTimeUtc(path);
            if (written <= bestTime) continue;
            (best, bestTime) = (path, written);
        }
        return best;
    }

    // GameAction -> the game's own action names (keen::GameplayAction), first found wins. Aiming is the game's Block with
    // keyboard and mouse and RangedCombatArm on a controller (docs/re/game-input.md "Aiming").
    private static readonly (GameAction Action, string[] Keyboard, string[] Pad)[] Actions =
    [
        (GameAction.PrimaryAttack, ["MainhandAction"], ["MainhandAction"]),
        (GameAction.SecondaryAttack, ["Block"], ["RangedCombatArm"]),
        (GameAction.Block, ["Block"], ["Block"]),
        (GameAction.Dodge, ["Evade"], ["Evade"]),
        (GameAction.Jump, ["Jump"], ["Jump"]),
        (GameAction.Interact, ["ContextualAction", "ContextualAction_Tap"], ["ContextualAction", "ContextualAction_Tap"]),
        (GameAction.Sneak, ["Sneak"], ["Sneak"]),
        (GameAction.Sprint, ["Sprint"], ["Sprint"]),
        (GameAction.Special, ["SpecialAbility", "SpecialAbility_Tap"], ["SpecialAbility", "SpecialAbility_Tap"]),
        (GameAction.Glide, ["Glider"], ["Glider"]),
        (GameAction.SecondaryButton, ["Block"], ["RangedCombatArm"]),
    ];

    // The game's defaults Kiln knows; the file holds only what the player changed.
    private static uint[]? DefaultKeys(GameAction action) => action switch
    {
        GameAction.PrimaryAttack => [1],
        GameAction.SecondaryAttack or GameAction.Block or GameAction.SecondaryButton => [2],
        GameAction.Jump or GameAction.Glide => [0x20],
        GameAction.Interact => ['E'],
        _ => null,
    };

    internal static Look? Parse(string text)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true }); }
        catch (JsonException) { return null; }
        try { return Parse(document); }
        catch (InvalidOperationException) { return null; }  // a string that is no text (half a surrogate pair)
        finally { document.Dispose(); }
    }

    private static Look? Parse(JsonDocument document)
    {
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        var input = Member(root, "input");
        var keyboard = Member(Member(Member(input, "keyboardMouse"), "bindings"), "gameplay");
        var gamepad = Member(input, "gamepad");
        var selected = Text(Member(gamepad, "selectedPresetId"));
        var preset = selected is "PresetA" or "PresetB";
        var custom = Member(gamepad, "bindings");
        var basis = preset ? selected : Text(Member(custom, "customBasePresetId"));
        // a preset is the game's own list; the file's list is the Custom scheme's
        var pad = preset ? default : Member(custom, "gameplay");
        var bindings = new Dictionary<GameAction, GameBinding>();
        var key = new StringBuilder();
        foreach (var (action, names, padNames) in Actions)
        {
            var set = Entry(keyboard, names);
            IReadOnlyList<KeyChord>? keys = set.ValueKind == JsonValueKind.Object
                ? KeysOf(set)
                : DefaultKeys(action)?.Select(vk => new KeyChord(vk, KeyMods.None)).ToArray();
            // Preset A has Interact on Y, Preset B on X; what else a preset binds is not in the file
            var buttons = PadOf(Entry(pad, padNames));
            if (buttons == null && action == GameAction.Interact) buttons = basis == "PresetB" ? PadButtons.X : PadButtons.Y;
            bindings[action] = new GameBinding(action, keys, buttons);
            key.Append(keys == null ? "?" : string.Join(',', keys.Select(k => k.VirtualKey))).Append('/')
                .Append(buttons is { } b ? ((uint)b).ToString(CultureInfo.InvariantCulture) : "?").Append(';');
        }
        var volumes = new GameVolumes(Volume(root, "masterVolume"), Volume(root, "gameVolume"), Volume(root, "voiceVolume"));
        key.Append(CultureInfo.InvariantCulture, $"{volumes.Master};{volumes.Game};{volumes.Voice}");
        return new Look(bindings, volumes, key.ToString());
    }

    private static JsonElement Member(JsonElement of, string name) =>
        of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // The action's entry {id, action} of a bindings list, as its "action".
    private static JsonElement Entry(JsonElement list, string[] names)
    {
        if (list.ValueKind != JsonValueKind.Array) return default;
        foreach (var name in names)
            foreach (var item in list.EnumerateArray())
                if (Text(Member(item, "id")) == name) return Member(item, "action");
        return default;
    }

    // {primary|secondary: {operation: {type, id}}}; an empty slot has the type "None" or "Invalid" and no id. Null when
    // all the player set is something Kiln has no key for (the mouse wheel): bound, but not known to what.
    private static KeyChord[]? KeysOf(JsonElement action)
    {
        var keys = new List<KeyChord>(2);
        var other = false;
        foreach (var slot in (ReadOnlySpan<string>)["primary", "secondary"])
        {
            var operation = Member(Member(action, slot), "operation");
            if (Text(Member(operation, "type")) is not { } type || type is "None" or "Invalid" ||
                Text(Member(operation, "id")) is not { Length: > 0 } id) continue;
            var vk = VirtualKey(type, id);
            if (vk != 0) keys.Add(new KeyChord(vk, KeyMods.None));
            else other = true;
        }
        return other && keys.Count == 0 ? null : [.. keys];
    }

    // every button named anywhere in the entry; null when it names none
    private static PadButtons? PadOf(JsonElement node)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.String:
                return PadButton(node.GetString()!);
            case JsonValueKind.Object:
            case JsonValueKind.Array:
                PadButtons? found = null;
                if (node.ValueKind == JsonValueKind.Object)
                    foreach (var member in node.EnumerateObject()) found = Join(found, PadOf(member.Value));
                else
                    foreach (var item in node.EnumerateArray()) found = Join(found, PadOf(item));
                return found;
            default:
                return null;
        }
        static PadButtons? Join(PadButtons? a, PadButtons? b) => a == null ? b : b == null ? a : a | b;
    }

    // keen::GamepadButton's names
    private static PadButtons? PadButton(string name) => name switch
    {
        "FaceTop" => PadButtons.Y,
        "FaceBottom" => PadButtons.A,
        "FaceLeft" => PadButtons.X,
        "FaceRight" => PadButtons.B,
        "DpadUp" => PadButtons.Up,
        "DpadDown" => PadButtons.Down,
        "DpadLeft" => PadButtons.Left,
        "DpadRight" => PadButtons.Right,
        "SystemRight" => PadButtons.Start,
        "SystemLeft" => PadButtons.Back,
        "LeftStickPress" => PadButtons.LeftStick,
        "RightStickPress" => PadButtons.RightStick,
        "ShoulderLeftUpper" => PadButtons.LB,
        "ShoulderRightUpper" => PadButtons.RB,
        "ShoulderLeftLower" => PadButtons.LT,
        "ShoulderRightLower" => PadButtons.RT,
        _ => null,
    };

    // The game's key and mouse button names as Windows virtual keys; 0 unknown.
    internal static uint VirtualKey(string type, string id)
    {
        if (type == "MouseButton")
            return id switch
            {
                "Left" or "MouseLeft" or "Button1" => 1,
                "Right" or "MouseRight" or "Button2" => 2,
                "Middle" or "MouseMiddle" or "Button3" => 4,
                "Button4" or "X1" => 5,
                "Button5" or "X2" => 6,
                _ => 0,
            };
        if (type != "Key") return 0;
        if (id.Length == 1 && id[0] is >= 'A' and <= 'Z') return id[0];
        if (id.Length == 7 && id.StartsWith("Number", StringComparison.Ordinal) && char.IsAsciiDigit(id[6])) return id[6];
        if (id.Length == 8 && id.StartsWith("KeyPad_", StringComparison.Ordinal) && char.IsAsciiDigit(id[7])) return 0x60u + (uint)(id[7] - '0');
        if (id.Length >= 2 && id[0] == 'F' && uint.TryParse(id.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var f) && f is >= 1 and <= 24)
            return 0x70 + f - 1;
        return id switch
        {
            "Return" or "KeyPad_Enter" => 0x0D, "Escape" => 0x1B, "Backspace" => 0x08, "Tab" => 0x09, "Space" => 0x20,
            "Minus" => 0xBD, "Equals" => 0xBB, "LeftBracket" => 0xDB, "RightBracket" => 0xDD, "Backslash" or "NonUsHash" => 0xDC,
            "Semicolon" => 0xBA, "Apostrophe" => 0xDE, "Grave" => 0xC0, "Comma" => 0xBC, "Period" => 0xBE, "Slash" => 0xBF,
            "Capslock" => 0x14, "Insert" => 0x2D, "Home" => 0x24, "PageUp" => 0x21, "Delete" => 0x2E, "End" => 0x23,
            "PageDown" => 0x22, "Right" => 0x27, "Left" => 0x25, "Down" => 0x28, "Up" => 0x26,
            "LeftControl" => 0xA2, "LeftShift" => 0xA0, "LeftAlt" => 0xA4, "RightControl" => 0xA3, "RightShift" => 0xA1,
            "RightAlt" => 0xA5, "KeyPad_Plus" => 0x6B, "KeyPad_Minus" => 0x6D, "KeyPad_Multiply" => 0x6A,
            "KeyPad_Divide" => 0x6F, "KeyPad_Period" => 0x6E,
            _ => 0,
        };
    }

    // The first property of that name anywhere; quoted "0"/"1" or the float's bits in 8 hex digits. A volume the file
    // does not name is the game's full volume.
    private static float Volume(JsonElement root, string name)
    {
        if (Find(root, name, 0) is not { } value) return 1;
        var text = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        float volume;
        if (text.Length == 8 && uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var bits))
            volume = BitConverter.UInt32BitsToSingle(bits);
        else if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out volume))
            return 1;
        return float.IsFinite(volume) ? Math.Clamp(volume, 0, 1) : 1;
    }

    private static JsonElement? Find(JsonElement node, string name, int depth)
    {
        if (depth > 32) return null;
        if (node.ValueKind == JsonValueKind.Object)
        {
            if (node.TryGetProperty(name, out var here)) return here;
            foreach (var member in node.EnumerateObject())
                if (Find(member.Value, name, depth + 1) is { } found) return found;
        }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var item in node.EnumerateArray())
                if (Find(item, name, depth + 1) is { } found) return found;
        return null;
    }
}
