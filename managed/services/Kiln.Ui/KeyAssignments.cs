// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>One slot in a binding's immutable <see cref="KeyBinding.Assignments"/> snapshot.
/// Keep its ID stable when changing or reordering defaults.</summary>
public sealed class KeyAssignment
{
    internal KeyAssignment(string id, KeyChord defaultKey, KeyChord key, bool overridden, bool second = false)
    {
        Id = id;
        Default = defaultKey;
        Key = key;
        IsOverridden = overridden;
        Second = second;
    }

    /// <summary>Stable slot ID, e.g. "keyboard", "keyboard.num" or "controller". The player's second key on an action is
    /// "keyboard.extra" or "controller.extra" (since 1.0), unless the action declares that ID itself.</summary>
    public string Id { get; }
    /// <summary>The pad column, even when the slot is empty.</summary>
    public bool IsController => Id.StartsWith("controller", StringComparison.Ordinal);
    /// <summary>The mod's current default.</summary>
    public KeyChord Default { get; }
    /// <summary>The effective chord, including <see cref="KeyChord.None"/> for a cleared slot.</summary>
    public KeyChord Key { get; }
    /// <summary>True for a player choice, even if it matches the current default.</summary>
    public bool IsOverridden { get; }

    /// <summary>Kiln's slot for the player's second key ("keyboard.extra", "controller.extra"; since 1.0): listed only while it
    /// holds a key.</summary>
    internal bool Second { get; }
}

/// <summary>One mutually exclusive choice, such as which map tool is active. Share one instance across
/// <see cref="KeyBinding.SetContext"/> calls. Different instances are independent, even with identical labels.</summary>
public sealed class KeyContext
{
    private string? _active;

    /// <summary>The value Kiln sets <see cref="Active"/> from: the name a data pack writes in its key's <c>context.of</c>
    /// ("game.screen"), a config entry's in full ("config.&lt;config id&gt;/&lt;path&gt;"). Null for a context made in code.
    /// Since 1.0.</summary>
    public string? Follows { get; internal init; }

    /// <summary>Which value can fire now, or null to activate none. Compared ordinally. Any thread. Kiln sets it for a context
    /// that <see cref="Follows"/> a value, each time that value changes; what a mod sets there holds until then. Such a context
    /// is Kiln's, shared by every data pack's keys on that value: a late call (your mod has unloaded: its own thread, a timer
    /// or an await that resumes after the unload) does not change it (since 1.0).</summary>
    public string? Active
    {
        get => Volatile.Read(ref _active);
        set
        {
            // a late write would steer every pack's keys on the value until it next changes, and nobody would take it back
            if (Follows is not null && !ModContext.TryCaller("KeyContext.Active", out _)) return;
            Volatile.Write(ref _active, value);
        }
    }

    /// <summary>Kiln's own write of <see cref="Active"/> for a context that <see cref="Follows"/> a value (UiKeyContexts):
    /// no caller to check.</summary>
    internal void SetFollowed(string? value) => Volatile.Write(ref _active, value);

    /// <summary>Sets <see cref="Active"/> from what this context follows, if that changed (any thread); null for one made in code.</summary>
    internal Action? Refresh { get; init; }

    /// <summary>What a key press goes by: the followed value as it is now, not as it was at the last tick (a paused world has none).</summary>
    internal string? AtPress()
    {
        Refresh?.Invoke();
        return Active;
    }
}

internal sealed record KeyScope(KeyContext Context, string Value)
{
    public bool Excludes(KeyScope? other) => other is not null && Context == other.Context && Value != other.Value;
}

public sealed partial class KeyBinding
{
    /// <summary>Read-only snapshot in column order, primary first in each column. Read again after edits. Since 1.0 every
    /// action except a click modifier and the chat log's key also has Kiln's "keyboard.extra" and "controller.extra" slots
    /// (a window key only "keyboard.extra") for a second key the player sets on the Keys page or with <see cref="KeyBindings.RebindSlot"/>; one
    /// is listed only while it holds a key, after all the action's own slots ("keyboard.extra" first), so no index of the
    /// action's own slots ever moves and <c>[^1]</c> is a second key once the player sets one. An action that declares one of
    /// these IDs keeps it as its own slot, in its place.</summary>
    public IReadOnlyList<KeyAssignment> Assignments => Keys.Items;

    internal volatile KeyScope? Scope;
    internal bool ClickModifier { get; init; }
    internal KeyAssignment[] Defaults { get; }

    /// <summary>Restrict this action to one value of a shared selector. Pass null to remove the restriction.
    /// Changing the active value affects dispatch, while the Keys page shows all possible conflicts.
    /// <see cref="Context"/> and <see cref="ContextValue"/> read it back.</summary>
    /// <seealso cref="Context"/>
    /// <seealso cref="ContextValue"/>
    public void SetContext(KeyContext? context, string? value = null)
    {
        if (context is null) Scope = null;
        else
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            Scope = new KeyScope(context, value);
        }
    }

    /// <summary>The selector the last <see cref="SetContext"/> restricted this action to (the same instance), or null: never
    /// restricted, or restricted again with null. Kept after <see cref="Dispose"/>. Any thread; a <see cref="SetContext"/> on
    /// another thread at the same time can land between this read and <see cref="ContextValue"/>. The words the Keys page
    /// shows the player for when the action works are <see cref="ContextLabel"/>, which <see cref="SetContext"/> does not
    /// set. Since 1.0.</summary>
    /// <seealso cref="SetContext"/>
    /// <seealso cref="ContextValue"/>
    /// <seealso cref="ContextLabel"/>
    [AnyThread]
    public KeyContext? Context => Scope?.Context;

    /// <summary>The value of <see cref="Context"/> this action fires for (the <c>value</c> the last <see cref="SetContext"/>
    /// took, as given), or null when <see cref="Context"/> is null. Any thread. Since 1.0.</summary>
    /// <seealso cref="SetContext"/>
    /// <seealso cref="Context"/>
    [AnyThread]
    public string? ContextValue => Scope?.Value;

    // Match once per action, including when several slots resolve to the same physical key on this layout.
    internal bool Matches(uint vk, uint scan, KeyMods mods, bool pad)
    {
        var items = Assignments;
        for (var i = 0; i < items.Count; ++i)
        {
            var key = items[i].Key;
            if (!key.IsNone && KeyNames.MatchesKey(key.VirtualKey, vk, scan) &&
                (pad ? key.Mods == mods : KeyNames.ModsFit(key.Mods, mods, vk, AnyModifiers))) return true;
        }
        return false;
    }
}

public static partial class KeyBindings
{
    internal const string Keyboard = "keyboard", Controller = "controller";
    private const string AllSlots = "*", Inherit = "inherit";

    /// <summary>Kiln's slots for the player's second key on an action (since 1.0), None by default.</summary>
    internal const string KeyboardSecond = "keyboard.extra", ControllerSecond = "controller.extra";

    /// <summary>Register one action with extra defaults. The original key occupies "keyboard" or "controller".
    /// The opposite primary and additional named slots ("keyboard.num", "controller.alt") may be supplied in
    /// <paramref name="additionalKeys"/>. A key of "None" leaves its slot selectable. Never writes player settings.
    /// Kiln adds "keyboard.extra" and "controller.extra" for the player's second key (since 1.0; see
    /// <see cref="KeyBinding.Assignments"/>) unless they are given here.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // the calling assembly
    public static KeyBinding RegisterSlots(string id, string defaultKey, IReadOnlyDictionary<string, string> additionalKeys,
        Action? onPress, string? description = null, string? category = null)
    {
        ArgumentNullException.ThrowIfNull(additionalKeys);
        return RegisterCore(System.Reflection.Assembly.GetCallingAssembly(), id, KeyChord.Parse(defaultKey), additionalKeys, onPress, description, category);
    }

    /// <summary>Register just the held part of a fixed left-click gesture. The player chooses Ctrl, Shift, Alt
    /// or None. In your own click handler select the target context and check <see cref="KeyBinding.IsDown"/>.
    /// Kiln never binds the click. The modifier passes to the game by default.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // the calling assembly
    public static KeyBinding RegisterClickModifier(string id, string defaultKey, string? description = null, string? category = null)
    {
        var key = KeyChord.Parse(defaultKey);
        if (!ValidModifier(key)) throw new ArgumentException("Expected Ctrl, Shift, Alt or None.", nameof(defaultKey));
        return RegisterCore(System.Reflection.Assembly.GetCallingAssembly(), id, key, null, null, description, category, clickModifier: true);
    }

    internal static bool ValidModifier(KeyChord key) =>
        key.Mods == KeyMods.None && key.VirtualKey is 0 or 0x10 or 0x11 or 0x12;

    /// <summary>The slots of an action: its own (<paramref name="extra"/> checked), then with <paramref name="second"/> Kiln's
    /// for the player's second key that the action does not declare itself ("controller.extra" not on a keyboard-only one).</summary>
    internal static KeyAssignment[] DefineSlots(KeyChord first, IReadOnlyDictionary<string, string>? extra, bool keyboardOnly = false,
        bool second = false)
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
        KeyAssignment[] own = keyboardOnly ? [primary] : [primary, .. more.Where(s => !s.IsController),
            new KeyAssignment(Controller, pad, pad, false), .. more.Where(s => s.IsController)];
        if (!second) return own;
        // after every own slot, so no index of the action's own slots moves when the player sets one
        var seconds = new List<KeyAssignment>(2);
        foreach (var id in keyboardOnly ? new[] { KeyboardSecond } : new[] { KeyboardSecond, ControllerSecond })
            if (!more.Any(s => s.Id == id)) seconds.Add(new KeyAssignment(id, KeyChord.None, KeyChord.None, false, second: true));
        return [.. own, .. seconds];
    }

    /// <summary>Set one registered slot. "None" clears it. Returns false for an unknown slot or an invalid key, and for a late
    /// call (your mod has unloaded; since 1.0), which changes and saves nothing. "keyboard.extra" and "controller.extra" set
    /// the action's second key (since 1.0; see <see cref="KeyBinding.Assignments"/>).</summary>
    public static bool RebindSlot(string id, string slot, string key) =>
        KeyChord.TryParse(key, out var chord) && MayChangeKeys("KeyBindings.RebindSlot") &&
        EditSlot(id, slot, chord, saveNow: true);

    /// <summary>Inherit this slot's current and future defaults again. Other choices stay intact. False for a late call (your
    /// mod has unloaded; since 1.0), which changes and saves nothing. On "keyboard.extra" or "controller.extra" it removes the
    /// action's second key (since 1.0).</summary>
    public static bool ResetSlot(string id, string slot) =>
        MayChangeKeys("KeyBindings.ResetSlot") && EditSlot(id, slot, null, saveNow: true);

    internal static bool EditSlot(string id, string slot, KeyChord? key, bool saveNow, long token = 0)
    {
        if (string.IsNullOrEmpty(slot) || OneKey(id) || id == MenuId) return false;
        return Set(id, key ?? KeyChord.None, null, saveNow, slot, reset: key is null, token);
    }

    // Sparse player choices. Absence means inherit, None means explicitly clear. A wildcard preserves
    // an old action-wide unbind even for slots that have yet to be added. Never infer intent from defaults.
    private static Dictionary<string, Dictionary<string, string>> _choices = new(StringComparer.Ordinal);

    private static Dictionary<string, string> Legacy(string? saved, string? savedPad)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (KeyChord.TryParse(saved, out var key))
        {
            // Before the second map the player chose one key for the entire action.
            // An old pad-only record must not silently enable extra keyboard shortcuts.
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

    private static Dictionary<string, string> Choices(string id) =>
        _choices.TryGetValue(id, out var overrides) ? overrides : Legacy(_saved.GetValueOrDefault(id), _savedPad.GetValueOrDefault(id));

    private static KeySlots Effective(KeyAssignment[] defaults, Dictionary<string, string> choices, bool click = false, bool window = false)
    {
        var items = new List<KeyAssignment>(defaults.Length);
        var cleared = string.Equals(choices.GetValueOrDefault(AllSlots), "None", StringComparison.OrdinalIgnoreCase);
        KeyChord keyboard = default, pad = default;
        foreach (var d in defaults)
        {
            var slot = d;
            var text = choices.GetValueOrDefault(slot.Id);
            // a window key's second key that it cannot take (a hand-edited mouse button) is ignored, never its first key
            if (KeyChord.TryParse(text, out var value) && (value.IsNone || value.IsPad == slot.IsController) && (!click || ValidModifier(value)) &&
                !(window && slot.Second && !WindowKeySupports(value)))
                slot = new KeyAssignment(slot.Id, slot.Default, value, true, slot.Second);
            else if (cleared && text != Inherit)
                // Only an explicit reset can opt a slot back in. Ignore malformed overrides.
                slot = new KeyAssignment(slot.Id, slot.Default, KeyChord.None, true, slot.Second);
            if (slot.Second && slot.Key.IsNone) continue;  // a second key is listed while it holds one
            items.Add(slot);
            if (slot.IsController && pad.IsNone) pad = slot.Key;
            if (!slot.IsController && keyboard.IsNone) keyboard = slot.Key;
        }
        return new KeySlots(keyboard, pad) { Items = items.AsReadOnly() };
    }

    /// <summary>A binding's slots before any player choice: <paramref name="defaults"/> without the free second keys.</summary>
    internal static IReadOnlyList<KeyAssignment> Listed(KeyAssignment[] defaults) =>
        Array.AsReadOnly(defaults.Where(s => !s.Second || !s.Key.IsNone).ToArray());

    private static KeySlots SavedKeys(KeyBinding b)
    {
        var choices = Choices(b.Id);
        var keys = Effective(b.Defaults, choices, b.ClickModifier, b.WindowOnly);
        if (b.WindowOnly && (!WindowKeySupports(keys.Keyboard) ||
            (KeyChord.TryParse(choices.GetValueOrDefault(Controller), out var old) && old.IsPad)))
            // the first key is one a window key cannot take: its default, and the second key stays the player's
            return Effective(b.Defaults, new(choices.Where(c => c.Key == KeyboardSecond), StringComparer.Ordinal), window: true);
        if (OneKey(b.Id) && !keys.Keyboard.IsNone && !keys.Pad.IsNone)
            return Effective(b.Defaults, new() { [Keyboard] = keys.Keyboard.ToString(), [Controller] = "None" });
        return keys;
    }

    // Downgrade projection: a reader that does not know LS/RS as modifiers must see an explicit
    // clear, never a bare button or its own fallback default. Named alternatives stay in slots.
    private static void Keep(string id, KeyBinding? binding, Dictionary<string, string> choices)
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
}
