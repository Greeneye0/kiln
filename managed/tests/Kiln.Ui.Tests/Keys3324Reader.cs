// SPDX-License-Identifier: MIT
// 0.2.0-dev.33.24's keybinds.json reader and writer, copied for KeyExtraSlotTests' downgrade proof: what a player's 33.24 (or
// 33.25: main 49ef8805ed has no change in these two files) does with a keybinds.json Kiln 1.0 wrote. Copied from tag
// v0.2.0-dev.33.24 (37c70badf4):
//   managed/services/Kiln.Ui/KeyAssignments.cs  blob 5a9e7327e1  KeyAssignment, DefineSlots, ValidModifier, Legacy, Choices,
//                                                                Effective, SavedKeys, Keep, EditSlot
//   managed/services/Kiln.Ui/KeyBindings.cs     blob b7ab18083a  KeySlots, ResetCore, Set, Load, Save (JSON shape)
//   managed/services/Kiln.Ui/KeyBindingsWindow.cs                WindowKeySupports
// Method bodies are as on the tag. The only changes, each marked "33.24 copy:", are: state per instance instead of static,
// JSON text in and out instead of the file, no lock, no log, no save on a worker, and the Kiln menu's key left out (not a
// binding; nothing here writes it). KeyChord, KeyMods, MouseKeys and ChatLogKey.Id are Kiln's own: unchanged since 33.24
// (git diff v0.2.0-dev.33.24 -- KeyBindings.cs starts at KeyBinding, line 384).
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln.KeyExtraSlotTests;

internal sealed class Keys3324
{
    // 33.24 copy: KeyAssignments.cs:6-26, the public type (internal here)
    internal sealed class KeyAssignment
    {
        internal KeyAssignment(string id, KeyChord defaultKey, KeyChord key, bool overridden)
        {
            Id = id;
            Default = defaultKey;
            Key = key;
            IsOverridden = overridden;
        }

        public string Id { get; }
        public bool IsController => Id.StartsWith("controller", StringComparison.Ordinal);
        public KeyChord Default { get; }
        public KeyChord Key { get; }
        public bool IsOverridden { get; }
    }

    // 33.24 copy: KeyBindings.cs:529-544
    internal sealed record KeySlots(KeyChord Keyboard, KeyChord Pad)
    {
        public static readonly KeySlots None = new(KeyChord.None, KeyChord.None);
        public KeyChord Key => Keyboard.IsNone ? Pad : Keyboard;
        public static KeySlots Of(KeyChord key) => key.IsPad ? new(KeyChord.None, key) : new(key, KeyChord.None);
        public KeyChord On(bool pad) => pad ? Pad : Keyboard;
        public IReadOnlyList<KeyAssignment> Items { get; init; } = [];
    }

    /// <summary>33.24 copy: the parts of a 33.24 KeyBinding these methods read (its id, defaults, kind and keys).</summary>
    internal sealed class KeyBinding
    {
        public required string Id { get; init; }
        public required KeyAssignment[] Defaults { get; init; }
        public bool ClickModifier { get; init; }
        public bool WindowOnly { get; init; }
        public KeySlots Keys { get; set; } = KeySlots.None;
    }

    internal const string Keyboard = "keyboard", Controller = "controller";
    private const string AllSlots = "*", Inherit = "inherit";
    internal const string MenuId = "kiln.menu";

    // 33.24 copy: instance state (KeyBindings' statics)
    private readonly List<KeyBinding> _all = [];
    private Dictionary<string, string> _saved = new(StringComparer.Ordinal);
    private Dictionary<string, string> _savedPad = new(StringComparer.Ordinal);
    private Dictionary<string, Dictionary<string, string>> _choices = new(StringComparer.Ordinal);

    /// <summary>33.24 copy: true when Load fell back to defaults for the whole file (its catch).</summary>
    public bool WholeFileReset { get; private set; }

    /// <summary>33.24's RegisterCore for a binding (defaults, then the saved keys), without the caller checks.</summary>
    public KeyBinding Register(string id, string defaultKey, IReadOnlyDictionary<string, string>? additional = null,
        bool clickModifier = false, bool window = false)
    {
        var chord = KeyChord.Parse(defaultKey);
        var b = new KeyBinding { Id = id, Defaults = DefineSlots(chord, additional, clickModifier || window), ClickModifier = clickModifier, WindowOnly = window };
        b.Keys = SavedKeys(b);
        _all.Add(b);
        return b;
    }

    private KeyBinding? Find(string id) => _all.FirstOrDefault(b => b.Id == id);

    private static bool OneKey(string id) => id == ChatLogKey.Id;

    // 33.24 copy: KeyBindingsWindow.cs:47
    internal static bool WindowKeySupports(KeyChord key) => !key.IsPad && !MouseKeys.IsButton(key.VirtualKey) && !MouseKeys.IsWheel(key.VirtualKey);

    // 33.24 copy: KeyAssignments.cs:107-108
    internal static bool ValidModifier(KeyChord key) =>
        key.Mods == KeyMods.None && key.VirtualKey is 0 or 0x10 or 0x11 or 0x12;

    // 33.24 copy: KeyAssignments.cs:110-133
    internal static KeyAssignment[] DefineSlots(KeyChord first, IReadOnlyDictionary<string, string>? extra, bool keyboardOnly = false)
    {
        var keyboard = first.IsPad ? KeyChord.None : first;
        var pad = first.IsPad ? first : KeyChord.None;
        var more = new List<KeyAssignment>();
        if (extra is not null)
        {
            foreach (var (id, text) in extra)
            {
                var controller = id == Controller || id.StartsWith("controller.", StringComparison.Ordinal);
                if ((!controller && id != Keyboard && !id.StartsWith("keyboard.", StringComparison.Ordinal)) ||
                    id.EndsWith('.') || id.Any(char.IsWhiteSpace) || id == (first.IsPad ? Controller : Keyboard))
                    throw new ArgumentException($"Invalid or duplicate slot '{id}'. Use keyboard.name or controller.name.");
                if (!KeyChord.TryParse(text, out var key) || (!key.IsNone && key.IsPad != controller))
                    throw new ArgumentException($"Invalid key '{text}' for slot '{id}'.");
                if (id == Controller) pad = key;
                else if (id == Keyboard) keyboard = key;
                else more.Add(new KeyAssignment(id, key, key, false));
            }
        }
        var primary = new KeyAssignment(Keyboard, keyboard, keyboard, false);
        if (keyboardOnly) return [primary];
        return [primary, .. more.Where(s => !s.IsController), new KeyAssignment(Controller, pad, pad, false),
            .. more.Where(s => s.IsController)];
    }

    // 33.24 copy: KeyAssignments.cs:143-147 (RebindSlot / ResetSlot go through it)
    public bool EditSlot(string id, string slot, KeyChord? key)
    {
        if (string.IsNullOrEmpty(slot) || OneKey(id) || id == MenuId) return false;
        return Set(id, key ?? KeyChord.None, null, slot, reset: key is null);
    }

    // 33.24 copy: KeyAssignments.cs:153-175
    private static Dictionary<string, string> Legacy(string? saved, string? savedPad)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (KeyChord.TryParse(saved, out var key))
        {
            if (savedPad is null)
            {
                result[AllSlots] = "None";
                if (!key.IsNone) result[key.IsPad ? Controller : Keyboard] = key.ToString();
                return result;
            }
            if (key.IsNone && KeyChord.TryParse(savedPad, out var other) && other.IsNone)
            {
                result[AllSlots] = "None";
                return result;
            }
            result[Keyboard] = key.IsPad ? "None" : key.ToString();
        }
        if (KeyChord.TryParse(savedPad, out var pad) && (pad.IsNone || pad.IsPad)) result[Controller] = pad.ToString();
        return result;
    }

    // 33.24 copy: KeyAssignments.cs:177-178
    private Dictionary<string, string> Choices(string id) =>
        _choices.TryGetValue(id, out var overrides) ? overrides : Legacy(_saved.GetValueOrDefault(id), _savedPad.GetValueOrDefault(id));

    // 33.24 copy: KeyAssignments.cs:180-199
    private static KeySlots Effective(KeyAssignment[] defaults, Dictionary<string, string> choices, bool click = false)
    {
        var items = new KeyAssignment[defaults.Length];
        var cleared = string.Equals(choices.GetValueOrDefault(AllSlots), "None", StringComparison.OrdinalIgnoreCase);
        KeyChord keyboard = default, pad = default;
        for (var i = 0; i < items.Length; i++)
        {
            var slot = defaults[i];
            var text = choices.GetValueOrDefault(slot.Id);
            if (KeyChord.TryParse(text, out var value) && (value.IsNone || value.IsPad == slot.IsController) && (!click || ValidModifier(value)))
                slot = new KeyAssignment(slot.Id, slot.Default, value, true);
            else if (cleared && text != Inherit)
                // Only an explicit reset can opt a slot back in. Ignore malformed overrides.
                slot = new KeyAssignment(slot.Id, slot.Default, KeyChord.None, true);
            items[i] = slot;
            if (slot.IsController && pad.IsNone) pad = slot.Key;
            if (!slot.IsController && keyboard.IsNone) keyboard = slot.Key;
        }
        return new KeySlots(keyboard, pad) { Items = Array.AsReadOnly(items) };
    }

    // 33.24 copy: KeyAssignments.cs:201-211
    private KeySlots SavedKeys(KeyBinding b)
    {
        var choices = Choices(b.Id);
        var keys = Effective(b.Defaults, choices, b.ClickModifier);
        if (b.WindowOnly && (!WindowKeySupports(keys.Keyboard) ||
            (KeyChord.TryParse(choices.GetValueOrDefault(Controller), out var old) && old.IsPad)))
            return Effective(b.Defaults, []);
        if (OneKey(b.Id) && !keys.Keyboard.IsNone && !keys.Pad.IsNone)
            return Effective(b.Defaults, new() { [Keyboard] = keys.Keyboard.ToString(), [Controller] = "None" });
        return keys;
    }

    // 33.24 copy: KeyAssignments.cs:215-225
    private void Keep(string id, KeyBinding? binding, Dictionary<string, string> choices)
    {
        _choices[id] = choices;
        var keys = binding is null ? Effective(DefineSlots(default, null), choices) : SavedKeys(binding);
        if (binding is not null) binding.Keys = keys;
        var keyboard = keys.Items[0].Key;
        var pad = keys.Items.FirstOrDefault(s => s.Id == Controller)?.Key ?? KeyChord.None;
        if ((pad.Mods & (KeyMods.PadLS | KeyMods.PadRS)) != 0) pad = KeyChord.None;
        _saved[id] = (keyboard.IsNone ? pad : keyboard).ToString();
        _savedPad[id] = pad.ToString();
    }

    // 33.24 copy: KeyBindings.cs:629-647 (33.24 copy: the menu's branch and the save left out)
    public void Reset(string id)
    {
        if (Find(id) is not { } b) return;
        _saved.Remove(id);
        _savedPad.Remove(id);
        _choices.Remove(id);
        b.Keys = SavedKeys(b);
    }

    /// <summary>33.24's Rebind(id, key) (Set with no slot).</summary>
    public bool Rebind(string id, string key) => KeyChord.TryParse(key, out var c) && Set(id, c, null);

    // 33.24 copy: KeyBindings.cs:649-695 (33.24 copy: no saveNow, token or lock; the menu's key is not a binding here)
    private bool Set(string id, KeyChord key, bool? pad, string? slot = null, bool reset = false)
    {
        if (!KeyChord.TryParse(key.ToString(), out var parsed) || parsed != key) return false;
        if (id == MenuId && (MouseKeys.IsWheel(key.VirtualKey) || key.IsPad)) return false;
        if (id == ChatLogKey.Id && ChatLogKey.Refused(key)) return false;
        KeyBinding? b;
        {
            b = Find(id);
            if (b is { WindowOnly: true } && !WindowKeySupports(key)) return false;
            if (b is { ClickModifier: true } && !ValidModifier(key)) return false;
            {
                if (slot is not null)
                {
                    var target = b?.Defaults.FirstOrDefault(s => s.Id == slot);
                    if (target is null || (!key.IsNone && key.IsPad != target.IsController)) return false;
                }
                var choices = Choices(id);
                if (b is { WindowOnly: true }) choices.Remove(Controller);
                if (slot is null && ((key.IsNone && pad is null) || OneKey(id)))
                {
                    choices.Clear();
                    choices[AllSlots] = "None";
                }
                if (!key.IsNone || slot is not null || pad.HasValue)
                {
                    slot ??= (key.IsPad || (key.IsNone && pad == true)) ? Controller : Keyboard;
                    if (!reset) choices[slot] = key.ToString();
                    else if (choices.ContainsKey(AllSlots)) choices[slot] = Inherit;
                    else choices.Remove(slot);
                }
                Keep(id, b, choices);
            }
        }
        return b != null || id == MenuId;
    }

    // 33.24 copy: KeyBindings.cs:765-817 (33.24 copy: the file's text is given; no path, lock or log)
    public void Load(string text)
    {
        {
            _choices = new(StringComparer.Ordinal);
            _saved = new Dictionary<string, string>(StringComparer.Ordinal);
            _savedPad = new Dictionary<string, string>(StringComparer.Ordinal);
            {
                try
                {
                    using var file = JsonDocument.Parse(text, new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true,
                    });
                    var root = file.RootElement;
                    if (root.TryGetProperty("bindings", out var keys)) Read(keys, _saved);
                    if (root.TryGetProperty("controller", out var pads)) Read(pads, _savedPad);
                    if (root.TryGetProperty("slots", out var slots) && slots.ValueKind == JsonValueKind.Object)
                        foreach (var action in slots.EnumerateObject())
                            if (action.Value.ValueKind == JsonValueKind.Object)
                            {
                                var choices = new Dictionary<string, string>(StringComparer.Ordinal);
                                Read(action.Value, choices);
                                _choices[action.Name] = choices;
                            }
                }
                catch (Exception)
                {
                    _choices.Clear();
                    _saved.Clear();
                    _savedPad.Clear();
                    WholeFileReset = true;  // 33.24 copy: UiEngine.Log(LogLevel.Warn, "... (using defaults)")
                }
            }
            foreach (var b in _all) b.Keys = SavedKeys(b);
        }

        static void Read(JsonElement node, Dictionary<string, string> into)
        {
            if (node.ValueKind == JsonValueKind.Object)
                foreach (var item in node.EnumerateObject())
                    if (item.Value.ValueKind == JsonValueKind.String) into[item.Name] = item.Value.GetString()!;
        }
    }

    // 33.24 copy: KeyBindings.cs:822-860 (33.24 copy: returns the text WriteAtomic would write)
    public string Save()
    {
        Dictionary<string, string> copy, pads;
        var slots = new JsonObject();
        {
            foreach (var (id, choices) in _choices.OrderBy(p => p.Key, StringComparer.Ordinal))
                slots[id] = Of(choices);
            copy = new Dictionary<string, string>(_saved);
            pads = new Dictionary<string, string>(_savedPad);
        }
        static JsonObject Of(Dictionary<string, string> d) =>
            new(d.OrderBy(kv => kv.Key).Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value)));
        var o = new JsonObject
        {
            ["comment"] = "Kiln key bindings: id -> key (F8, Ctrl+K, Shift+Mouse4, Ctrl+WheelUp, None). Edited by the Kiln menu (Keys).",
            ["bindings"] = Of(copy),
        };
        if (pads.Count > 0) o["controller"] = Of(pads);
        if (slots.Count != 0) o["slots"] = slots;
        return o.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }
}
