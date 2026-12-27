// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>
/// The names of kiln.content's new items for <see cref="Items.DisplayName"/>: Kiln.Content's <c>ContentNames.NameOf(uint id,
/// string language)</c>, found by reflection (Kiln.Content compiles against Kiln.Items, not the other way round), as
/// Kiln.Api finds Kiln.Ui's <c>GameLanguage</c>. Absent (no Kiln.Content beside this assembly): no new items' names.
/// </summary>
internal static class DefinedNames
{
    /// <summary>Tests: what Kiln.Content would answer.</summary>
    internal static Func<uint, string, string?>? Override;

    private static Func<uint, string, string?>? _content;
    private static int _tried;

    public static string? Of(uint id, string language)
    {
        if (Override is { } o) return o(id, language);
        return Found(ref _content, ref _tried, "NameOf", [typeof(uint), typeof(string)], "new items' names") is { } f ? f(id, language) : null;
    }

    /// <summary>Tests: what Kiln.Content would answer for a description.</summary>
    internal static Func<uint, string, string?>? DescriptionOverride;

    private static Func<uint, string, string?>? _descriptions;
    private static int _descriptionsTried;

    /// <summary>A new item's description in a language (Kiln.Content's <c>ContentNames.DescriptionOf</c>, since
    /// 0.2.0-dev.31.13), or null.</summary>
    public static string? DescriptionOf(uint id, string language)
    {
        if (DescriptionOverride is { } o) return o(id, language);
        return Found(ref _descriptions, ref _descriptionsTried, "DescriptionOf", [typeof(uint), typeof(string)], "new items' descriptions") is { } f
            ? f(id, language)
            : null;
    }

    /// <summary>Tests: what Kiln.Content would answer for a new item's GUID.</summary>
    internal static Func<uint, Guid?>? GuidOverride;

    private static Func<uint, Guid?>? _guids;
    private static int _guidsTried;

    /// <summary>A new item's GUID, the GUID of its ItemInfo resource (Kiln.Content's <c>ContentNames.GuidOf</c>, since
    /// 0.2.0-dev.32.1: ShownItems reads its flags on a client), or null. Never waits for the listing; the first ask can wait a moment for the look-up.</summary>
    public static Guid? GuidOf(uint id)
    {
        if (GuidOverride is { } o) return o(id);
        return Found(ref _guids, ref _guidsTried, "GuidOf", [typeof(uint)], "new items' GUIDs") is { } f ? f(id) : null;
    }

    /// <summary>Tests: what Kiln.Content would answer for a new item's root base.</summary>
    internal static Func<uint, uint?>? RootBaseOverride;

    private static Func<uint, uint?>? _roots;
    private static int _rootsTried;

    /// <summary>A new item's root base, the game item at the end of its BaseOn chain (Kiln.Content's
    /// <c>ContentNames.RootBaseOf</c>, since 0.2.0-dev.32.9: ShownItems shows a copy of a building tool as itself), or null.
    /// Never waits for the listing; the first ask can wait a moment for the look-up.</summary>
    public static uint? RootBaseOf(uint id)
    {
        if (RootBaseOverride is { } o) return o(id);
        return Found(ref _roots, ref _rootsTried, "RootBaseOf", [typeof(uint)], "new items' root bases") is { } f ? f(id) : null;
    }

    /// <summary>Tests: what Kiln.Content would answer for a registry add's Kiln id.</summary>
    internal static Func<string, uint?>? RegistryItemOverride;

    private static Func<string, uint?>? _registryItems;
    private static int _registryItemsTried;

    /// <summary>The item a registry add made under a mod's Kiln id (Kiln.Content's <c>ContentNames.ItemOfRegistryId</c>, since
    /// 0.2.0-dev.32.37: the items registry's names), or null. Never waits for the listing; the first ask can wait a moment for the look-up.</summary>
    public static uint? ItemOfRegistryId(string kilnId)
    {
        if (RegistryItemOverride is { } o) return o(kilnId);
        return Found(ref _registryItems, ref _registryItemsTried, "ItemOfRegistryId", [typeof(string)], "registry-added items' ids") is { } f ? f(kilnId) : null;
    }

    /// <summary>Tests: what Kiln.Content would answer for the items called so (<see cref="ItemsCalled"/>).</summary>
    internal static Func<string, bool, uint[]>? CalledOverride;

    /// <summary>Tests: what Kiln.Content would answer for <see cref="Changes"/>.</summary>
    internal static Func<ulong>? ChangesOverride;

    private static Func<string, bool, uint[]>? _called;
    private static int _calledTried;
    private static Func<ulong>? _changes;
    private static int _changesTried;
    private static Func<uint, string?>? _internalNames;
    private static int _internalNamesTried;

    /// <summary>The new items called <paramref name="text"/>: by their mods' names for them, or (<paramref name="shown"/>) by the names
    /// players see (Kiln.Content's <c>ContentNames.ItemsCalled</c>, since 1.0). Never waits for the listing.</summary>
    public static uint[] ItemsCalled(string text, bool shown)
    {
        if (CalledOverride is { } o) return o(text, shown);
        return Found(ref _called, ref _calledTried, "ItemsCalled", [typeof(string), typeof(bool)], "new items by name") is { } f ? f(text, shown) : [];
    }

    /// <summary>Moves when <see cref="ItemsCalled"/> may answer differently (<c>ContentNames.Changes</c>, since 1.0).</summary>
    public static ulong Changes()
    {
        if (ChangesOverride is { } o) return o();
        return Found(ref _changes, ref _changesTried, "Changes", [], "new items' changes") is { } f ? f() : 0;
    }

    /// <summary>A new item's internal name (<c>ContentNames.InternalNameOf</c>, since 1.0), or null.</summary>
    public static string? InternalNameOf(uint id) =>
        Found(ref _internalNames, ref _internalNamesTried, "InternalNameOf", [typeof(uint)], "new items' internal names") is { } f ? f(id) : null;

    private static Func<uint, string?>? _registryIds;
    private static int _registryIdsTried;

    /// <summary>A new item's id in the items registry (<c>ContentNames.RegistryIdOf</c>, since 1.0), or null.</summary>
    public static string? RegistryIdOf(uint id) =>
        Found(ref _registryIds, ref _registryIdsTried, "RegistryIdOf", [typeof(uint)], "new items' registry ids") is { } f ? f(id) : null;

    private static readonly object Gate = new();  // the look-ups below, one at a time

    // Kiln.Content's ContentNames.<member> as a T, looked up at the first ask. The look-up counts as made only once its member is
    // stored: a thread asking while another looks it up waits for that look-up (once, at the first use) instead of reading no
    // member yet and answering null (a mod's item named null for the first threads asking at once, kiln#387).
    private static T? Found<T>(ref T? found, ref int made, string member, Type[] args, string what) where T : Delegate
    {
        if (Volatile.Read(ref made) != 0) return Volatile.Read(ref found);
        lock (Gate)
        {
            if (made != 0) return found;
            try
            {
                var m = Type.GetType("Kiln.ContentNames, Kiln.Content")?.GetMethod(member,
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic, args);
                if (m != null) Volatile.Write(ref found, m.CreateDelegate<T>());
            }
            catch (Exception e) when (e is TypeLoadException or System.IO.FileNotFoundException or System.IO.FileLoadException or ArgumentException
                                           or MemberAccessException)
            {
                Backend.Current.Log(0, LogLevel.Debug, $"Kiln.Items: {what} are not available: {e.Message}");
            }
            Volatile.Write(ref made, 1);
            return found;
        }
    }

    internal static void ResetForTests()
    {
        CalledOverride = null;
        _called = null;
        _calledTried = 0;
        ChangesOverride = null;
        _changes = null;
        _changesTried = 0;
        _internalNames = null;
        _internalNamesTried = 0;
        _registryIds = null;
        _registryIdsTried = 0;
        RegistryItemOverride = null;
        _registryItems = null;
        _registryItemsTried = 0;
        RootBaseOverride = null;
        _roots = null;
        _rootsTried = 0;
        GuidOverride = null;
        _guids = null;
        _guidsTried = 0;
        Override = null;
        _content = null;
        _tried = 0;
        DescriptionOverride = null;
        _descriptions = null;
        _descriptionsTried = 0;
    }
}
