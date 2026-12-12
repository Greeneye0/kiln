// SPDX-License-Identifier: MIT
// EMF mods' keys on the Keys page (docs/kiln/kiln-menu.md "Keys", docs/kiln/emf.md "Settings"). A `keybind` setting of a loaded
// EMF mod is one keyboard key by name ("F3", "E", "Numpad7", "0xba"); the mod reads it with GetAsyncKeyState, so it has no
// modifiers, no mouse button and no controller button. The page offers no unbind for these settings. Such a key is
// not a KeyBinding (no chord, no OnPress, nothing in keybinds.json): the page lists these as rows of their own beside the
// bindings (KeysModel.Build's `emf` rows, KeyAction.Emf) and changes them the way the Settings page changes the same field: through
// EmfSettingsStore.Change, kiln-emf's `set <mod> <key> <value>` command. The names are emf::keys::parse_key's
// (native/plugins/emf/include/emf/keys.hpp), in one table (EmfKeys.Named) that EmfKeysTests pins against that header.
using System.Globalization;
using System.Text.Json;

namespace Kiln;

/// <summary>EMF's key names and Kiln's keys, both ways. EMF's parse_key also takes virtual-key numbers such as "0x71" or "113".</summary>
internal static class EmfKeys
{
    /// <summary>keys.hpp named_keys: the names besides letters, digits and F1-F24, with the virtual key each means (matched
    /// ignoring case; the first of a key's names is the one written).</summary>
    internal static readonly (string Name, uint Vk)[] Named =
    [
        ("Space", 0x20), ("Tab", 0x09), ("Enter", 0x0D), ("Backspace", 0x08), ("Insert", 0x2D), ("Delete", 0x2E), ("Home", 0x24),
        ("End", 0x23), ("PageUp", 0x21), ("PageDown", 0x22), ("Up", 0x26), ("Down", 0x28), ("Left", 0x25), ("Right", 0x27),
        ("Shift", 0x10), ("Ctrl", 0x11), ("Alt", 0x12), ("CapsLock", 0x14), ("Pause", 0x13),
        ("Numpad0", 0x60), ("Numpad1", 0x61), ("Numpad2", 0x62), ("Numpad3", 0x63), ("Numpad4", 0x64), ("Numpad5", 0x65),
        ("Numpad6", 0x66), ("Numpad7", 0x67), ("Numpad8", 0x68), ("Numpad9", 0x69), ("NumpadAdd", 0x6B), ("NumpadSubtract", 0x6D),
        ("NumpadMultiply", 0x6A), ("NumpadDivide", 0x6F), ("NumpadDecimal", 0x6E),
    ];

    /// <summary>parse_key refuses a number of the mouse buttons (up to 0x06), of the left and right modifier keys (0xA0 to
    /// 0xA5) and beyond 0xFE.</summary>
    internal static bool NumberOk(uint vk) => vk is > 0x06 and <= 0xFE && vk is not (>= 0xA0 and <= 0xA5);

    /// <summary>The key a setting's text means, as parse_key reads it; null for text it does not read (shown as it is, never a
    /// clash). Never throws.</summary>
    public static KeyChord? Parse(string? text)
    {
        var t = text?.Trim();
        if (string.IsNullOrEmpty(t)) return null;
        uint vk;
        if (t.Length == 1 && (t[0] is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9')) vk = char.ToUpperInvariant(t[0]);
        else if (t.Length is 2 or 3 && t[0] is 'F' or 'f' && t[1] is >= '1' and <= '9')
        {
            if (!t[1..].All(char.IsAsciiDigit) || !uint.TryParse(t[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var f) || f is < 1 or > 24) return null;
            vk = 0x70 + f - 1;
        }
        else if (t[0] is >= '0' and <= '9')  // "0x71" hex, "113" decimal
        {
            var hex = t.Length > 2 && t[0] == '0' && t[1] is 'x' or 'X';
            var digits = hex ? t[2..] : t;
            if (!digits.All(hex ? char.IsAsciiHexDigit : char.IsAsciiDigit)
                || !uint.TryParse(digits, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out vk) || !NumberOk(vk))
                return null;
        }
        else
        {
            var at = Array.FindIndex(Named, n => string.Equals(n.Name, t, StringComparison.OrdinalIgnoreCase));
            if (at < 0) return null;
            vk = Named[at].Vk;
        }
        return new KeyChord(vk, KeyMods.None);
    }

    /// <summary>The name to write for a keyboard key: a letter or digit, F1 to F24, a name of the table, else its number as
    /// "0x..". Null for a key a setting cannot hold (a mouse input, a modifier's left
    /// or right code, a controller button, a code past 0xFE).</summary>
    public static string? NameOf(uint vk)
    {
        if (vk is >= 'A' and <= 'Z' or >= '0' and <= '9') return ((char)vk).ToString();
        // kiln-game-value: not a game value: WinUser.h VK_F1 through VK_F24
        if (vk is >= 0x70 and <= 0x87) return "F" + (vk - 0x70 + 1).ToString(CultureInfo.InvariantCulture);
        foreach (var (name, code) in Named)
            if (code == vk) return name;
        return NumberOk(vk) ? "0x" + vk.ToString("x2", CultureInfo.InvariantCulture) : null;
    }

    /// <summary>The setting's text for a key pressed on the page: null when it has modifiers or cannot be held.</summary>
    public static string? NameOf(KeyChord k) => k.Mods == KeyMods.None && !k.IsPad ? NameOf(k.VirtualKey) : null;

    /// <summary>EMF always stores a virtual key. Look up punctuation directly in the player's layout, bypassing Kiln's
    /// conversion from a US key position. Keep the setting's own text for an unknown key.</summary>
    public static string Show(string text)
    {
        if (Parse(text) is not { } k) return text;
        var vk = k.VirtualKey;
        return KeyNames.Oem(vk) && KeyLayout.CharOfVk(vk) is { } label ? label : KeyNames.Name(vk);
    }

    /// <summary>mod.json's keybind settings with <c>"shared": true</c> (kiln-emf writes that into the schema since it learned the
    /// field; a schema from before has none, so the manifest is read where the mod's folder is known). Never throws; no folder,
    /// no file, a link, a large or odd file: none.</summary>
    internal static HashSet<string> SharedInManifest(string? folder)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (string.IsNullOrEmpty(folder)) return keys;
            var dir = new DirectoryInfo(folder);
            if (dir.LinkTarget is not null || (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)) return keys;
            var info = new FileInfo(Path.Combine(folder, "mod.json"));
            if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > EmfSchema.MaxBytes) return keys;
            byte[] bytes;
            using (var fs = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (fs.Length > EmfSchema.MaxBytes) return keys;
                bytes = new byte[fs.Length];
                fs.ReadExactly(bytes);
            }
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16, AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("settings", out var settings) || settings.ValueKind != JsonValueKind.Array)
                return keys;
            foreach (var s in settings.EnumerateArray())
            {
                if (s.ValueKind != JsonValueKind.Object) continue;
                var type = s.TryGetProperty("type", out var ty) && ty.ValueKind == JsonValueKind.String ? ty.GetString()?.ToLowerInvariant() : null;
                if (type is not ("keybind" or "key")) continue;
                if (s.TryGetProperty("shared", out var sh) && sh.ValueKind == JsonValueKind.True
                    && s.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String && k.GetString() is { } name)
                    keys.Add(name);
            }
        }
        catch (Exception) { }  // an odd manifest says nothing about sharing
        return keys;
    }
}

/// <summary>One `keybind` setting of a loaded EMF mod as a row of the Keys page.</summary>
/// <param name="ModId">The mod's id (the command's first word).</param>
/// <param name="ModName">The name the Settings page shows for it: the page's group.</param>
/// <param name="Key">The setting's key in the ini and in `set`.</param>
/// <param name="Label">What the setting is called.</param>
/// <param name="Value">What shows now: the ini's value, or the change just sent until the ini has it (stored text).</param>
/// <param name="Default">The default as the schema has it.</param>
/// <param name="Shared">The key acts on its own object (mod.json "shared"): it never clashes.</param>
/// <param name="Locked">Why it cannot be changed now (a Kiln text), or null.</param>
/// <param name="Error">Why the last change was refused (a Kiln text), or null.</param>
internal sealed record EmfKeyRow(string ModId, string ModName, string Key, string Label, string Value, string Default, bool Shared,
    string? Locked, string? Error)
{
    /// <summary>The row's preferred id. KeysModel disambiguates it when a binding already has this id.</summary>
    public string Id { get; } = IdOf(ModId, Key);

    // A value refresh reuses the cached definition. A schema reload replaces it, even if a new setting uses the same id.
    internal EmfSettingDef? Definition { get; init; }

    public static string IdOf(string modId, string key) => "emf/" + modId + "/" + key;

    /// <summary>The key in use; null when the text is no key kiln-emf reads.</summary>
    public KeyChord? Chord => EmfKeys.Parse(Value);

    public KeyChord? DefaultChord => EmfKeys.Parse(Default);

    /// <summary>Differs from the default: as keys when both are keys, else as text.</summary>
    public bool Changed => Chord is { } a && DefaultChord is { } b ? a != b : !string.Equals(Value, Default, StringComparison.Ordinal);

    /// <summary>The text of a key as the player reads it.</summary>
    public string Face => EmfKeys.Show(Value);
}

/// <summary>The Keys page's EMF rows, from the same store the Settings page uses (EmfSettingsStore), and the changes they make.</summary>
internal static class EmfKeyRows
{
    /// <summary>Every `keybind` setting of every EMF mod kiln-emf loaded in this session, in the catalog's order. Reads nothing on
    /// the calling thread (the store's worker does).</summary>
    public static IReadOnlyList<EmfKeyRow> Collect()
    {
        var rows = new List<EmfKeyRow>();
        try
        {
            foreach (var id in EmfSettingsStore.ModIds())
            {
                if (EmfSettingsStore.Get(id) is not { } m || !m.Defs.Any(d => d.EmfType == "keybind")) continue;
                var shown = EmfSettingsStore.Shown(m);
                var locked = EmfSettingsStore.LockedFor(m);
                foreach (var d in m.Defs)
                    if (d.EmfType == "keybind")
                        rows.Add(new EmfKeyRow(m.Id, m.Name, d.Key, d.Label, shown.TryGetValue(d.Key, out var v) ? v : d.Default, d.Default, d.Shared,
                            locked, EmfSettingsStore.ErrorOf(m.Id, d.Key)) { Definition = d });
            }
        }
        catch (Exception) { }  // the page never fails for a mod's files
        return rows;
    }

    /// <summary>Sets the row's key (the setting's text, e.g. "F3") through the same change as the Settings page's field. False
    /// when refused immediately. A queued change can still fail, in which case the row shows EmfSettingsStore.ErrorOf.</summary>
    public static bool Set(EmfKeyRow row, string text, out string why)
    {
        why = "";
        if (EmfSettingsStore.Get(row.ModId) is not { } m || row.Definition is not { } def || !m.Defs.Any(d => ReferenceEquals(d, def)))
        {
            why = KilnText.T("mods.menus.unavailable", ("entry", row.Label));
            return false;
        }
        if (EmfSettingsStore.Change(m, def, text)) return true;
        why = EmfSettingsStore.ErrorOf(m.Id, def.Key) ?? KilnText.T("emf.settings.locked");
        return false;
    }

    /// <summary>Puts the row's key back to the schema's default (a key written the way <see cref="EmfKeys.NameOf(uint)"/> writes
    /// it when the default is a key kiln-emf reads, else the default's own text).</summary>
    public static bool Reset(EmfKeyRow row, out string why) =>
        Set(row, row.DefaultChord is { } k && EmfKeys.NameOf(k) is { } name ? name : row.Default, out why);
}
