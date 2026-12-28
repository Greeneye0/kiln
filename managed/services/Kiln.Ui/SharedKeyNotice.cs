// SPDX-License-Identifier: MIT
// ShroudForge's key does something else too: one kiln.log line per shared key and start, and one toast the first time.
//
// Why: ShroudForge's key (F9 by default) and a mod's binding on the same key both act on one press, whoever opens
// ShroudForge. Its own window is another process that reads the keyboard by itself (raw input, also without the focus), so
// Kiln keeping the press from the game does not reach it; Kiln's ShroudForge page has the key as a binding, and Kiln.Ui
// runs every binding a press matches. A player who only wants to open ShroudForge switches the mod's action with every
// visit and may never notice: the note a mod shows comes up under the window that opens at that moment.
//
// Kiln says it and changes nothing: no key moves by itself and no press is kept back. The Keys page marks both rows
// (KeysModel.WithWindow) for as long as they share the key. The toast comes when the player stands in a world, not at the
// press, and once for each action and pair of keys (kiln/state/shared-keys.json), not at every start.
//
// Two bindings of Kiln mods on one key get no toast: the Keys page and its dot say that.
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>An action on the key that opens ShroudForge.</summary>
/// <param name="Key">ShroudForge's key.</param>
/// <param name="Other">The other action.</param>
/// <param name="OtherKey">Its key, which the same press fires.</param>
internal sealed record SharedKey(KeyChord Key, KeyAction Other, KeyChord OtherKey)
{
    /// <summary>What the seen file keeps: another key on either side is another clash.</summary>
    public string Id => $"{Key}|{Other.Id}|{OtherKey}";
}

internal static class SharedKeyNotice
{
    /// <summary>How long the toast stays.</summary>
    internal const double Seconds = 12;
    /// <summary>The most actions the toast names; the others are "and N more" (the Keys page lists them all).</summary>
    internal const int NamesShown = 3;

    private static readonly SharedKeyWatch Watch = new();

    /// <summary>One look (the thread that watches ShroudForge's menu, every few seconds until <see cref="Done"/>).</summary>
    internal static void Look() => Watch.Look();

    /// <summary>The start's toast was decided: nothing more to look for.</summary>
    internal static bool Done => Watch.Done;

    /// <summary>The Keys page's groups as they are now.</summary>
    internal static IReadOnlyList<KeyGroup> Groups() => KeysModel.WithWindow(
        KeysModel.Build(KeyBindings.All, KeyBindings.MenuKey, KilnText.T("keyspage.kiln"), KilnText.T("keyspage.menu"), EmfKeyRows.Collect()),
        ShroudForgeMenu.WindowKey);

    /// <summary>The actions that share a key with ShroudForge's, by the Keys page's rules; null while nothing of
    /// ShroudForge's has a key (pure: tests).</summary>
    internal static IReadOnlyList<SharedKey>? Find(IReadOnlyList<KeyGroup> groups)
    {
        var opens = groups.SelectMany(g => g.Actions).FirstOrDefault(a => a.External || a.Id == ShroudForgeMenu.BindingId);
        if (opens is null) return null;
        var clashes = KeysModel.Clashes(groups);
        var found = new List<SharedKey>();
        foreach (var device in (ReadOnlySpan<KeyDevice>)[KeyDevice.Keyboard, KeyDevice.Controller])
            for (var i = 0; i < opens.Count(device); i++)
                foreach (var other in KeysModel.SharedOn(opens, device, clashes, i))
                {
                    var key = opens.On(device, i);
                    found.Add(new SharedKey(key, other, KeysModel.KeyOf(other, KeysModel.ClashKey(opens, key), opens.AnyModifiers)));
                }
        return found;
    }

    private static string Show(KeyChord k) => k.IsPad ? KeysModel.PadWords(k) : KeyLayout.Show(k);

    /// <summary>The toast for actions on one key of ShroudForge's (pure: tests).</summary>
    internal static string Text(IReadOnlyList<SharedKey> shared)
    {
        var names = string.Join(", ", shared.Take(NamesShown).Select(s => KilnText.T("sharedkey.action", ("action", s.Other.Name), ("owner", s.Other.Group))));
        if (shared.Count > NamesShown) names = KilnText.Plural("modstart.names_more", shared.Count - NamesShown, ("names", names));
        return KilnText.T("sharedkey.notice", ("key", Show(shared[0].Key)), ("actions", names));
    }

    /// <summary>kiln.log's line (English, with the binding's id).</summary>
    internal static string LogLine(SharedKey s) =>
        $"key {s.Key} opens ShroudForge and also fires \"{s.Other.Name}\" ({s.Other.Group}, {s.Other.Id}, on {s.OtherKey}): one press does both; " +
        "the player can change it in the Kiln menu under Keys";
}

/// <summary>One start's looks. One thread at a time; the tests give it their own world.</summary>
internal sealed class SharedKeyWatch
{
    /// <summary>The page's groups now.</summary>
    internal Func<IReadOnlyList<KeyGroup>> Groups { get; init; } = SharedKeyNotice.Groups;
    /// <summary>The start's mods have loaded, so their bindings are there.</summary>
    internal Func<bool> ModsLoaded { get; init; } = static () => Lifecycle.ModsLoaded;
    /// <summary>The player stands in a world with no menu open (a build whose screens Kiln does not read: is in a world).</summary>
    internal Func<bool> Playing { get; init; } = static () => Client.InGame && (!Ui.Screens.Available || Ui.Screens.Current.Kind == ScreenKind.InGame);
    /// <summary>Kiln draws in this start: a toast can be seen.</summary>
    internal Func<bool> Draws { get; init; } = static () => UiNative.DrawingOffReason == null;
    internal Action<string> Toast { get; init; } = static text => UiEngine.AddToast(text, ToastKind.Warning, SharedKeyNotice.Seconds);
    internal Action<LogLevel, string> Log { get; init; } = UiEngine.Log;
    internal SharedKeySeen Seen { get; init; } = new(static () => Path.Combine(KilnPaths.State, SharedKeySeen.FileName));

    private readonly HashSet<string> _logged = new(StringComparer.Ordinal);
    private int _playing;

    internal bool Done { get; private set; }

    /// <summary>Logs what is new and, at the second look in a row that finds the player in a world, decides the start's one
    /// toast. Never throws: its caller holds ShroudForge's key.</summary>
    internal void Look()
    {
        if (Done) return;
        try
        {
            if (!ModsLoaded() || SharedKeyNotice.Find(Groups()) is not { } shared) return;
            foreach (var s in shared)
                if (_logged.Add(s.Id)) Log(LogLevel.Info, SharedKeyNotice.LogLine(s));
            _playing = Playing() ? _playing + 1 : 0;
            if (_playing < 2) return;
            Done = true;
            if (shared.Count == 0 || !Draws()) return;
            var seen = Seen.Read();
            var fresh = shared.Where(s => !seen.Contains(s.Id)).ToList();
            if (fresh.Count == 0) return;
            // a keyboard and a mouse key that both clash: the second one's turn is the next start
            fresh = fresh.Where(s => s.Key == fresh[0].Key).ToList();
            Toast(SharedKeyNotice.Text(fresh));
            Seen.Add(seen, fresh.Select(s => s.Id));
        }
        catch (Exception e)
        {
            Done = true;
            Log(LogLevel.Warn, "shared key notice: " + e.Message + " (the Keys page still shows it)");
        }
    }
}

/// <summary><c>kiln/state/shared-keys.json</c>, <c>{"format": 1, "seen": ["F9|my-mod.toggle|F9"]}</c>: the clashes the player has
/// had a toast for. A file that cannot be read counts as empty (the toast comes once more).</summary>
internal sealed class SharedKeySeen(Func<string> path)
{
    internal const string FileName = "shared-keys.json";
    internal const int Most = 256, MaxBytes = 1 << 18;

    internal List<string> Read()
    {
        var seen = new List<string>();
        try
        {
            var file = new FileInfo(path());
            if (!file.Exists || file.Length > MaxBytes) return seen;
            using var doc = JsonDocument.Parse(File.ReadAllText(file.FullName));
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("seen", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var s in list.EnumerateArray())
                    if (s.ValueKind == JsonValueKind.String && s.GetString() is { } id) seen.Add(id);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        return seen;
    }

    /// <summary>Writes <paramref name="seen"/> with <paramref name="more"/>, the newest <see cref="Most"/>.</summary>
    internal void Add(IReadOnlyList<string> seen, IEnumerable<string> more)
    {
        var all = seen.Concat(more).Distinct(StringComparer.Ordinal).TakeLast(Most).Select(s => (JsonNode?)s).ToArray();
        var file = path();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        KeyBindings.WriteAtomic(file, new JsonObject { ["format"] = 1, ["seen"] = new JsonArray(all) }
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }
}
