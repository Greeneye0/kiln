// SPDX-License-Identifier: MIT
// UiWheel: the radial wheel for client mods (EMF's wheel_open as a C# API). Native side: kiln.ui v2's wheel
// (native/services/ui/wheel.cpp; its rules are wheel_math.h). Usage: docs/kiln/ui.md (Radial wheel).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Options of a <see cref="UiWheel"/>.</summary>
public sealed record UiWheelOptions
{
    /// <summary>Shown in the middle of the wheel (cut at 64 bytes); null = none.</summary>
    public string? Title { get; init; }

    /// <summary>0, or a keyboard key's generic virtual-key code that the player holds while the wheel is open (<see
    /// cref="UiWheel.HoldShift"/>, <see cref="UiWheel.HoldCtrl"/>, <see cref="UiWheel.HoldAlt"/>, a letter such as
    /// <c>'Q'</c>...): releasing it picks the highlighted entry, or cancels in the middle. A tap (released within 300 ms
    /// with nothing highlighted) leaves the wheel open for a click. A key that is not held as the wheel opens counts as
    /// no key: a left click picks (a press of it that reaches the wheel just after the opening still counts as held). No mouse buttons and no left/right-specific codes (VK_LSHIFT...).</summary>
    public uint HoldKey { get; init; }
}

/// <summary>An entry of a <see cref="UiWheel"/> that can have entries of its own (since 1.0). Pointing at an entry with
/// <see cref="Children"/> opens them as a ring outside its own; only an entry without children can be picked.</summary>
public sealed record UiWheelEntry
{
    /// <summary>What the wheel shows (cut at 256 bytes). "Name (details)" shows the details on a second line.</summary>
    public required string Label { get; init; }

    /// <summary>The entries this one opens, in order; empty for an entry the player can pick. A wheel has at most
    /// <see cref="UiWheel.MaxRings"/> rings: an entry, its children and their children.</summary>
    public IReadOnlyList<UiWheelEntry> Children { get; init; } = [];

    /// <summary>The label, or "Wheel entry" for an empty one; never null or empty.</summary>
    public string DisplayName => string.IsNullOrEmpty(Label) ? "Wheel entry" : Label;
}

/// <summary>How a <see cref="UiWheel"/> ended (<see cref="UiWheel.Picked"/>, <see cref="Ui.OpenWheelTree"/>; since 1.0).</summary>
public sealed record UiWheelPick
{
    private readonly string? _displayName;

    /// <summary>The cancelled result: no entry, an empty path.</summary>
    public static UiWheelPick None { get; } = new();

    /// <summary>The entry the player chose (the object the wheel was opened with), or null when the wheel was cancelled
    /// or closed.</summary>
    public UiWheelEntry? Entry { get; init; }

    /// <summary>Where <see cref="Entry"/> is: its index in the first ring, then in that entry's children, and so on
    /// (<c>[0, 2, 1]</c>). Empty when the wheel was cancelled.</summary>
    public IReadOnlyList<int> Path { get; init; } = [];

    /// <summary>The wheel was cancelled or closed: there is no <see cref="Entry"/>.</summary>
    public bool IsCancelled => Entry is null;

    /// <summary>The names along <see cref="Path"/> ("Pets / Wolf / Call"), or "Cancelled"; never null or empty.</summary>
    public string DisplayName
    {
        get => string.IsNullOrEmpty(_displayName) ? Entry?.DisplayName ?? "Cancelled" : _displayName;
        init => _displayName = value;
    }
}

/// <summary>
/// A radial wheel in the middle of the screen: one or more entries, 8 per page (the mouse wheel turns the page). While it is
/// open Kiln has the mouse and keyboard: the pointer picks the highlighted entry, a left click on it chooses it, Esc or a
/// right click cancels (so does letting go of the hold key in the middle). "Name (details)" shows the details on a second
/// line. One wheel at a time. This is what EMF's <c>wheel_open</c> gives its mods.
/// <para>Since 1.0 an entry can have entries of its own (<see cref="UiWheelEntry"/>, <see cref="Ui.OpenWheelTree"/>):
/// pointing at it opens them as a ring outside its own, which stays open while the pointer is outside the parent's ring.
/// Esc or a right click then steps back one ring before it cancels, the mouse wheel turns the page of the ring the pointer
/// is in, and letting go of the hold key on an entry with children leaves the wheel open for a click.</para>
/// </summary>
/// <remarks>Open it from any thread; the result callback runs on the game's render thread (as your mod), so hop to the
/// game's threads to act (<c>Client.Post</c> for the client world, <c>Context.Scheduler.Post</c> for the server world), or
/// <c>await</c> <see cref="Result"/>: the continuation resumes on the context that awaited. Not available on a dedicated
/// server (<see cref="Ui.OpenWheel"/> and <see cref="Ui.OpenWheelTree"/> return null).</remarks>
public sealed unsafe class UiWheel : IDisposable
{
    /// <summary>The result of a wheel that was cancelled or closed.</summary>
    public const int Cancelled = -1;

    /// <summary>The former entry-count limit, no longer enforced.</summary>
    public const int MaxEntries = 64;
    /// <summary>How many entries a page of the wheel shows.</summary>
    public const int PageEntries = 8;
    /// <summary>How many rings a wheel has at most: an entry, its children and their children (since 1.0).</summary>
    public const int MaxRings = 3;

    /// <summary>Generic virtual-key codes for <see cref="UiWheelOptions.HoldKey"/>.</summary>
    public const uint HoldShift = 0x10, HoldCtrl = 0x11, HoldAlt = 0x12;

    private static readonly object Lock = new();
    private static UiWheel? _current;
    private static ulong _serial;

    private readonly TaskCompletionSource<int> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<UiWheelPick> _picked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action<int>? _onResult;
    private readonly Action<UiWheelPick>? _onPick;
    private readonly Node[] _nodes;  // every entry, a parent before its children: the index kiln.ui answers with
    private ulong _id, _handle;
    private volatile bool _open;

    /// <summary>One entry as it was when the wheel opened: later changes to a mod's lists do not reach the wheel.</summary>
    private readonly record struct Node(UiWheelEntry Entry, string Label, int Parent, int Index)
    {
        /// <summary>It had children as the wheel opened, so it opens them and cannot be picked.</summary>
        public bool HasChildren { get; init; }
    }

    private UiWheel(Node[] nodes, UiWheelEntry[] items, string? title, uint holdKey, Action<int>? onResult,
        Action<UiWheelPick>? onPick, ModContext? owner)
    {
        _nodes = nodes;
        Items = items;
        Entries = Array.ConvertAll(items, e => e.Label);
        Title = title;
        HoldKey = holdKey;
        _onResult = onResult;
        _onPick = onPick;
        Owner = owner;
    }

    /// <summary>The labels of the first ring, as given.</summary>
    public IReadOnlyList<string> Entries { get; }

    /// <summary>The first ring's entries: the objects the wheel was opened with (since 1.0). A list of children the mod
    /// changes afterwards shows its new content here, but the wheel on the screen stays as it opened. A wheel opened with
    /// labels has one entry per label.</summary>
    public IReadOnlyList<UiWheelEntry> Items { get; }

    /// <summary>The title shown in the middle of the wheel; null for none (<see cref="UiWheelOptions.Title"/>).</summary>
    public string? Title { get; }
    /// <summary>The key held while the wheel is open; 0 for none (<see cref="UiWheelOptions.HoldKey"/>).</summary>
    public uint HoldKey { get; }
    internal ModContext? Owner { get; }

    /// <summary>The wheel is still showing.</summary>
    public bool IsOpen => _open;

    /// <summary>Completes with the index of the chosen entry, or <see cref="Cancelled"/> when the player cancelled or the
    /// wheel was closed (<see cref="Close"/>, the owning mod unloading). On a wheel with children it is the index in the
    /// first ring of the entry the pick is under; <see cref="Picked"/> has the entry itself.</summary>
    public Task<int> Result => _result.Task;

    /// <summary>Completes with the chosen entry and its path, or <see cref="UiWheelPick.None"/> when the player cancelled
    /// or the wheel was closed (since 1.0). Every wheel has it, also one opened with labels.</summary>
    public Task<UiWheelPick> Picked => _picked.Task;

    /// <summary>Some wheel (any mod's) is open now.</summary>
    public static bool IsAnyOpen
    {
        get
        {
            var t = UiNative.T2;
            return t != null && t->WheelActive() != 0;
        }
    }

    /// <summary>The wheel exists in this process (a game client whose kiln.ui has it).</summary>
    public static bool Available => UiNative.T2 != null;

    /// <summary>How many pages <paramref name="entries"/> entries make (8 per page).</summary>
    public static int PageCount(int entries) => entries <= 0 ? 0 : 1 + (entries - 1) / PageEntries;

    /// <summary>A hold key is 0 or a keyboard key's generic virtual-key code (no mouse buttons, no VK_LSHIFT-style codes).</summary>
    public static bool IsValidHoldKey(uint vk) => vk <= 0xFF && !(vk >= 0x01 && vk <= 0x06) && !(vk >= 0xA0 && vk <= 0xA5);

    /// <summary>Why a definition is refused, or null when it is fine.</summary>
    internal static string? Check(IReadOnlyList<string>? entries, UiWheelOptions? options)
    {
        if (entries is null || entries.Count < 1) return "a wheel needs at least one entry";
        for (var i = 0; i < entries.Count; i++)
            if (entries[i] is null) return $"entry {i} is null";
        return CheckOptions(options);
    }

    private static string? CheckOptions(UiWheelOptions? options) => options is { } o && !IsValidHoldKey(o.HoldKey)
        ? "HoldKey must be 0 or a keyboard key's generic virtual-key code (0x10 Shift, 0x11 Ctrl, 0x12 Alt, a letter; no mouse buttons, no left/right-specific keys)"
        : null;

    /// <summary>Opens the wheel. <paramref name="onResult"/> runs once when it ends (render thread, as the calling mod):
    /// the index of the chosen entry, or <see cref="Cancelled"/>. Returns null when no wheel can open: another wheel is
    /// open, the Kiln menu is open, there is no overlay (a dedicated server, no game window yet).</summary>
    /// <exception cref="ArgumentException">No entries, a null entry, or a bad hold key.</exception>
    internal static UiWheel? OpenCore(IReadOnlyList<string> entries, Action<int>? onResult, UiWheelOptions? options)
    {
        if (Check(entries, options) is { } bad) throw new ArgumentException(bad, nameof(entries));
        var items = new UiWheelEntry[entries.Count];
        var nodes = new Node[entries.Count];
        for (var i = 0; i < items.Length; i++)
        {
            items[i] = new UiWheelEntry { Label = entries[i] };
            nodes[i] = new Node(items[i], entries[i], -1, i);
        }
        return OpenNodes("Ui.OpenWheel", nodes, items, onResult, null, options);
    }

    /// <summary>Opens a wheel whose entries can have children. <paramref name="onResult"/> runs once when it ends (render
    /// thread, as the calling mod). Null as for <see cref="OpenCore"/>, and on a kiln.ui without wheel_open_tree when an
    /// entry has children.</summary>
    /// <exception cref="ArgumentException">No entries, a null entry, label or list (the message names its path), an entry
    /// in a fourth ring (so also a list that contains itself), or a bad hold key.</exception>
    internal static UiWheel? OpenTreeCore(IReadOnlyList<UiWheelEntry> entries, Action<UiWheelPick>? onResult, UiWheelOptions? options)
    {
        if (entries is null || entries.Count < 1) throw new ArgumentException("a wheel needs at least one entry", nameof(entries));
        if (CheckOptions(options) is { } bad) throw new ArgumentException(bad, nameof(options));
        var nodes = new List<Node>();
        var path = new List<int>();
        // true: the list had entries
        bool Add(IReadOnlyList<UiWheelEntry> list, int parent)
        {
            var first = nodes.Count;
            for (var i = 0; i < list.Count; i++)
            {
                path.Add(i);
                var e = list[i] ?? throw new ArgumentException($"entry [{string.Join(", ", path)}] is null", nameof(entries));
                if (e.Label is null) throw new ArgumentException($"entry [{string.Join(", ", path)}] has no label", nameof(entries));
                if (e.Children is null) throw new ArgumentException($"entry [{string.Join(", ", path)}] has a null Children list", nameof(entries));
                if (path.Count > MaxRings)
                    throw new ArgumentException($"entry [{string.Join(", ", path)}] would be in ring {path.Count}: a wheel has at most {MaxRings} (does a list contain itself?)", nameof(entries));
                var at = nodes.Count;
                nodes.Add(new Node(e, e.Label, parent, i));
                if (Add(e.Children, at)) nodes[at] = nodes[at] with { HasChildren = true };
                path.RemoveAt(path.Count - 1);
            }
            return nodes.Count > first;
        }
        Add(entries, -1);
        return OpenNodes("Ui.OpenWheelTree", nodes.ToArray(), [.. nodes.Where(n => n.Parent < 0).Select(n => n.Entry)], null, onResult, options);
    }

    private static UiWheel? OpenNodes(string api, Node[] nodes, UiWheelEntry[] items, Action<int>? onResult, Action<UiWheelPick>? onPick, UiWheelOptions? options)
    {
        var t = UiNative.T2;
        if (t == null) return null;
        var tree = nodes.Length != items.Length;  // some entry has children
        var openTree = tree ? UiNative.WheelOpenTreeSlot : null;
        if (tree && openTree == null) return null;  // a kiln-ui.dll older than the rings of sub-entries
        // a late call opens nothing, not even as Kiln's own; a retired mod's own call still gets "the mod is unloading" below
        if (!UiModCalls.TryCaller(api, out var owner)) return null;
        UiModCalls.Watch(owner);
        var w = new UiWheel(nodes, items, options?.Title, options?.HoldKey ?? 0, onResult, onPick, owner);

        // kiln.ui copies at most 256 UTF-8 bytes per label and 64 for the title. Keep only complete code points,
        // in pinned slabs: the combined size of the labels need not fit an Int32 or one managed byte array.
        var slabs = new List<byte[]>();
        byte[] slab = [];
        int at = 0;
        NativeStr Copy(string text, int maxBytes)
        {
            if (slab.Length - at < maxBytes)
            {
                slab = GC.AllocateArray<byte>(Math.Min(nodes.Length, 256) * 256, pinned: true);
                slabs.Add(slab);
                at = 0;
            }
            System.Text.Unicode.Utf8.FromUtf16(text, slab.AsSpan(at, maxBytes), out _, out var n);
            var result = new NativeStr { Ptr = (byte*)Unsafe.AsPointer(ref slab[at]), Len = (nuint)n };
            at += n;
            return result;
        }
        var titleStr = Copy(w.Title ?? "", 64);
        NativeStr[] strs = [];
        UiNative.WheelItem[] treeItems = [];
        if (tree)
        {
            treeItems = GC.AllocateArray<UiNative.WheelItem>(nodes.Length, pinned: true);
            for (var i = 0; i < treeItems.Length; i++)
                treeItems[i] = new UiNative.WheelItem { Label = Copy(nodes[i].Label, 256), Parent = nodes[i].Parent };
        }
        else
        {
            strs = GC.AllocateArray<NativeStr>(nodes.Length, pinned: true);
            for (var i = 0; i < strs.Length; i++) strs[i] = Copy(nodes[i].Label, 256);
        }
        lock (Lock)
        {
            UiModCalls.RequireAlive(owner);
            if (_current != null) return null;
            w._id = ++_serial;
            ulong h = 0;
            // kiln.ui may call back at once from its render thread, which waits for this lock: _current is set before it can end
            _current = w;
            w._open = true;
            int result;
            if (tree)
            {
                var def = new UiNative.WheelTreeDef
                {
                    Size = (uint)sizeof(UiNative.WheelTreeDef),
                    Flags = 0,
                    Title = titleStr,
                    Items = (UiNative.WheelItem*)Unsafe.AsPointer(ref treeItems[0]),
                    Count = (uint)treeItems.Length,
                    ItemSize = (uint)sizeof(UiNative.WheelItem),
                    HoldKey = w.HoldKey,
                };
                result = openTree(UiModCalls.OwnerId(owner), &def, &OnNative, (void*)w._id, &h);
            }
            else
            {
                var def = new UiNative.WheelDef
                {
                    Size = (uint)sizeof(UiNative.WheelDef),
                    Flags = 0,
                    Title = titleStr,
                    Items = (NativeStr*)Unsafe.AsPointer(ref strs[0]),
                    Count = (uint)strs.Length,
                    HoldKey = w.HoldKey,
                };
                result = t->WheelOpen(UiModCalls.OwnerId(owner), &def, &OnNative, (void*)w._id, &h);
            }
            if (result != UiNative.Ok)
            {
                _current = null;
                w._open = false;
                return null;
            }
            w._handle = h;
        }
        GC.KeepAlive(slabs);
        GC.KeepAlive(strs);
        GC.KeepAlive(treeItems);
        return w;
    }

    /// <summary>The pick of entry <paramref name="index"/> of <see cref="_nodes"/>: the entry, its path and the names
    /// along it. <see cref="UiWheelPick.None"/> for an index that is not an entry, or one that has children (kiln.ui
    /// never answers with one).</summary>
    private UiWheelPick PickOf(int index)
    {
        if (index < 0 || index >= _nodes.Length || _nodes[index].HasChildren) return UiWheelPick.None;
        var path = new List<int>();
        var names = new List<string>();
        for (var i = index; i >= 0; i = _nodes[i].Parent)
        {
            path.Add(_nodes[i].Index);
            names.Add(_nodes[i].Entry.DisplayName);
        }
        path.Reverse();
        names.Reverse();
        return new UiWheelPick { Entry = _nodes[index].Entry, Path = path.ToArray(), DisplayName = string.Join(" / ", names) };
    }

    /// <summary>Ends the wheel without a pick: <see cref="Result"/> completes with <see cref="Cancelled"/> and the result
    /// callback does not run. Does nothing when it already ended.</summary>
    public void Close()
    {
        ulong handle;
        lock (Lock)
        {
            if (_current != this) return;
            _current = null;
            _open = false;
            handle = _handle;
        }
        var t = UiNative.T2;
        if (t != null) t->WheelClose(handle);  // waits for a callback that is running; it finds nothing and does nothing
        _result.TrySetResult(Cancelled);
        _picked.TrySetResult(UiWheelPick.None);
    }

    /// <summary>Closes the wheel (the same as <see cref="Close"/>).</summary>
    public void Dispose() => Close();

    /// <summary>Forgets the wheel that is open (tests swap the native table under it).</summary>
    internal static void ResetForTests()
    {
        lock (Lock) _current = null;
    }

    /// <summary>Closes the wheel a mod left open when it unloads.</summary>
    internal static void RemoveOwnedBy(ModContext mod)
    {
        UiWheel? w;
        lock (Lock) w = _current is { } c && ReferenceEquals(c.Owner, mod) ? c : null;
        w?.Close();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNative(int choice, void* user)
    {
        try
        {
            Finish((ulong)user, choice);
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Error, $"wheel: {e}");
        }
    }

    /// <summary>The native wheel ended (render thread): the pick or -1.</summary>
    internal static void Finish(ulong id, int choice)
    {
        UiWheel? w;
        lock (Lock)
        {
            if (_current is not { } c || c._id != id) return;
            w = c;
            _current = null;
            w._open = false;
        }
        var pick = w.PickOf(choice);
        choice = pick.IsCancelled ? Cancelled : pick.Path[0];
        if (w._onResult is { } cb) UiModCalls.Invoke(w.Owner, cb, choice, "a wheel callback");
        if (w._onPick is { } cp) UiModCalls.Invoke(w.Owner, cp, pick, "a wheel callback");
        w._result.TrySetResult(choice);
        w._picked.TrySetResult(pick);
    }
}

public static partial class Ui
{
    /// <summary>Opens a radial wheel (<see cref="UiWheel"/>) with <paramref name="entries"/>; <paramref name="onResult"/> gets
    /// the chosen index or -1 (render thread). Null when none can open (another wheel or the Kiln menu is open, no overlay), and
    /// for a late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) (since 1.0).</summary>
    /// <example><code>
    /// var wheel = Ui.OpenWheel(["Wolf", "Bear (level 3)", "Fox"], pick => Log.Info($"picked {pick}"),
    ///     new UiWheelOptions { Title = "Pets", HoldKey = UiWheel.HoldShift });
    /// </code></example>
    /// <exception cref="ArgumentException">No entries, a null entry, or a bad hold key.</exception>
    public static UiWheel? OpenWheel(IReadOnlyList<string> entries, Action<int>? onResult = null, UiWheelOptions? options = null) =>
        UiWheel.OpenCore(entries, onResult, options);

    /// <summary>Opens a radial wheel whose entries can have entries of their own (since 1.0): pointing at an entry with
    /// <see cref="UiWheelEntry.Children"/> opens them as a ring outside its own, up to <see cref="UiWheel.MaxRings"/> rings.
    /// <paramref name="onResult"/> gets the chosen entry and its path, or <see cref="UiWheelPick.None"/> (render thread).
    /// The entries are read once, as the wheel opens. Null when none can open (another wheel or the Kiln menu is open, no
    /// overlay, or an entry has children and the loaded kiln-ui.dll is older than 1.0), and for a late call (your mod has
    /// unloaded: its own thread, a timer or an await that resumes after the unload).</summary>
    /// <example><code>
    /// UiWheelEntry[] entries =
    /// [
    ///     new() { Label = "Pets", Children = [new() { Label = "Wolf" }, new() { Label = "Bear (level 3)" }] },
    ///     new() { Label = "Orders", Children = [new() { Label = "Attack" }, new() { Label = "Come back" }] },
    ///     new() { Label = "Dismiss all" },
    /// ];
    /// Ui.OpenWheelTree(entries, pick => Log.Info(pick.DisplayName), new UiWheelOptions { Title = "Summons", HoldKey = 'G' });
    /// </code></example>
    /// <exception cref="ArgumentException">No entries, a null entry, label or list, an entry in a fourth ring (the message
    /// names the entry's path), or a bad hold key.</exception>
    public static UiWheel? OpenWheelTree(IReadOnlyList<UiWheelEntry> entries, Action<UiWheelPick>? onResult = null, UiWheelOptions? options = null) =>
        UiWheel.OpenTreeCore(entries, onResult, options);

    /// <summary>Whether a wheel shows its entries' sub-entries as outer rings: the player's switch (the launcher's
    /// Settings; kiln.json <c>"ui": {"wheelRings": true}</c>, on by default). It works without a
    /// restart, and reading it every frame is fine. Off: a wheel with sub-entries shows the same entries to pick as one
    /// ring, each after the label of the entry it is under ("Wolf: Dismiss", and "Pets: Wolf: Dismiss" under the
    /// wheel), and <see cref="UiWheelPick"/> is the same. A mod needs this only to build a shorter wheel or other
    /// labels for the one ring. False too where the wheel has no rings at all (a kiln-ui.dll older than 1.0, or no kiln.ui: a
    /// server).</summary>
    public static bool WheelRingsEnabled => UiNative.WheelRingsShown;
}

/// <summary>A mouse button for <see cref="UiDraw.ItemClicked"/>.</summary>
public enum UiMouseButton
{
    /// <summary>The left button.</summary>
    Left = 0,
    /// <summary>The right button.</summary>
    Right = 1,
    /// <summary>The middle button (the wheel pressed).</summary>
    Middle = 2,
}
