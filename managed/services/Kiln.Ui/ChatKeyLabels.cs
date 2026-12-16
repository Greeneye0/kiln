// SPDX-License-Identifier: MIT
// Reader-local chat key labels. The same chord text as the Keys page, refreshed on service ticks (never in a rich-line
// render hook). A rebind, profile/layout/language change, controller chord, registration or unload changes the next map.
namespace Kiln;

internal static class ChatKeyLabels
{
    internal const ulong LayoutPollSteps = 60;

    private static int _generation = -1;
    private static byte[]? _last;
    private static string? _profile;
    private static bool _hasCache;
    private static long _cachedLayout;
    private static ulong _lastLayoutStep;
    private static Func<uint, uint, uint>? _cachedMap;
    private static KeyChord _cachedMenuKey;
    private static string? _cachedLanguage;
    private static readonly List<(string Id, KeyChord Key)> CachedBindings = [];
    private static readonly List<(string Id, string Label)> Rows = [];
    private static readonly HashSet<string> Seen = new(StringComparer.Ordinal);

    internal static void Start()
    {
        if (_generation == ServiceTick.Generation) return;
        _generation = ServiceTick.Generation;
        _last = null;
        _hasCache = false;
        CachedBindings.Clear();
        ServiceTick.Add("kiln rich chat key labels", static (in TickInfo t) => Tick(t.Step));
    }

    internal static void Tick() => TickCore(step: 0, pollLayoutNow: true);

    internal static void Tick(ulong step) => TickCore(step, pollLayoutNow: false);

    private static void TickCore(ulong step, bool pollLayoutNow)
    {
        KeyBindings.Load();
        var profile = KeyBindings.FilePath;
        if (!string.Equals(profile, _profile, StringComparison.Ordinal))
        {
            UiEngine.ApplyMenuKey(KeyBindings.MenuKey);
            _profile = profile;
            _hasCache = false;
        }
        if (!UiNativeChatLines.HasSlot) return;
        var pollLayout = pollLayoutNow || !_hasCache || step < _lastLayoutStep || step - _lastLayoutStep >= LayoutPollSteps;
        var layout = pollLayout ? KeyLayout.Stamp() : _cachedLayout;
        if (pollLayout) _lastLayoutStep = step;
        var menuKey = KeyBindings.MenuKey;
        var all = KeyBindings.All;
        var language = KilnText.Language;
        var map = KeyLayout.Map;
        if (_hasCache && _last is not null && layout == _cachedLayout && ReferenceEquals(map, _cachedMap) &&
            menuKey == _cachedMenuKey && string.Equals(language, _cachedLanguage, StringComparison.Ordinal) &&
            BindingsMatch(all))
            return;
        byte[]? body;
        Rows.Clear();
        Seen.Clear();
        try
        {
            AddRow(KeyBindings.MenuId, menuKey);
            for (var i = 0; i < all.Count; i++)
            {
                var b = all[i];
                AddRow(b.Id, b.Key);
            }
            body = UiNativeChatLines.KeyLabelsBody(Rows);
        }
        finally
        {
            Rows.Clear();
            Seen.Clear();
        }
        if (body is null) return;
        if (_last is not null && body.AsSpan().SequenceEqual(_last))
        {
            Remember(layout, map, menuKey, language, all);
            return;
        }
        if (UiNativeChatLines.PutKeyLabels(body) == UiNative.Ok)
        {
            _last = body;
            Remember(layout, map, menuKey, language, all);
        }
        else
        {
            _hasCache = false;
        }
    }

    private static void AddRow(string id, KeyChord chord)
    {
        if (Rows.Count >= UiNativeChatLines.MaxKeyLabels || !Seen.Add(id)) return;
        var label = chord.IsNone ? KilnText.T("keyspage.unbound") : chord.IsPad ? KeysModel.PadWords(chord) : KeyLayout.Show(chord);
        // Unsupported/oversized bindings use the readable fallback, never a stale label from an earlier map.
        if (UiNativeChatLines.ValidKeyText(id, UiNativeChatLines.MaxKeyIdBytes) &&
            UiNativeChatLines.ValidKeyText(label, UiNativeChatLines.MaxKeyLabelBytes)) Rows.Add((id, label));
    }

    private static bool BindingsMatch(IReadOnlyList<KeyBinding> all)
    {
        if (all.Count != CachedBindings.Count) return false;
        for (var i = 0; i < all.Count; i++)
        {
            var b = all[i];
            var c = CachedBindings[i];
            if (!ReferenceEquals(b.Id, c.Id) && !string.Equals(b.Id, c.Id, StringComparison.Ordinal)) return false;
            if (b.Key != c.Key) return false;
        }
        return true;
    }

    private static void Remember(long layout, Func<uint, uint, uint>? map, KeyChord menuKey, string language, IReadOnlyList<KeyBinding> all)
    {
        _cachedLayout = layout;
        _cachedMap = map;
        _cachedMenuKey = menuKey;
        _cachedLanguage = language;
        CachedBindings.Clear();
        for (var i = 0; i < all.Count; i++) CachedBindings.Add((all[i].Id, all[i].Key));
        _hasCache = true;
    }

    internal static void ResetForTests()
    {
        _last = null;
        _profile = null;
        _hasCache = false;
        _cachedLayout = 0;
        _lastLayoutStep = 0;
        _cachedMap = null;
        _cachedMenuKey = default;
        _cachedLanguage = null;
        CachedBindings.Clear();
        Rows.Clear();
        Seen.Clear();
    }
}
