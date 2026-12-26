// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>An entry above Play or a tile on Play Selection. Dispose to remove it. Since 1.0.</summary>
[ClientOnly]
public sealed unsafe class PlayMenuEntry : IDisposable
{
    private static readonly ConcurrentDictionary<ulong, PlayMenuEntry> Live = new();
    private readonly ModContext _owner;
    private readonly Action _run;
    private ulong _handle;

    private PlayMenuEntry(ModContext owner, Action run, string title, string description, int order, uint slide, NativeUiPicture? picture)
    {
        _owner = owner;
        _run = run;
        DisplayName = title;
        Description = description;
        Order = order;
        Slide = slide;
        Picture = picture;
    }

    /// <summary>Text on the button or tile.</summary>
    public string DisplayName { get; }
    /// <summary>Second line of a tile.</summary>
    public string Description { get; }
    /// <summary>Lower numbers appear first.</summary>
    public int Order { get; }
    /// <summary>Zero-based intro slide for a tile.</summary>
    public uint Slide { get; }
    /// <summary>Optional picture supplied by the mod.</summary>
    public NativeUiPicture? Picture { get; }
    /// <summary>Whether the entry remains registered.</summary>
    public bool Active => Volatile.Read(ref _handle) != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct Item
    {
        internal uint Size, Location;
        internal int Order;
        internal uint Slide;
        internal ulong Picture;
        internal Client.Sessions.Text Title, Description;
        internal delegate* unmanaged[Cdecl]<ulong, void> Run;
    }

    internal static PlayMenuEntry? Add(uint location, string title, string description, Action run, int order,
        uint slide = 0, NativeUiPicture? picture = null)
    {
        if (!ModContext.TryCaller("Ui.Menus.Play", null, out var owner, run) || owner == null) return null;
        ArgumentNullException.ThrowIfNull(run);
        var api = Client.Sessions.Api;
        if (api == null || api->Add == null || api->Remove == null) return null;
        if (string.IsNullOrWhiteSpace(title) || title.Contains('\0') || description == null || description.Contains('\0')) return null;
        UiModCalls.Watch(owner);
        var entry = new PlayMenuEntry(owner, run, title, description, order, slide, picture);
        var t = Encoding.UTF8.GetBytes(title);
        var d = Encoding.UTF8.GetBytes(description);
        ulong handle = 0;
        fixed (byte* a = t, b = d)
        {
            var item = new Item
            {
                Size = (uint)sizeof(Item), Location = location, Order = order, Slide = slide, Picture = picture?.Handle ?? 0,
                Title = new(a, (nuint)t.Length), Description = new(b, (nuint)d.Length), Run = &Run,
            };
            if (api->Add(owner.Owner, &item, &handle) != 0 || handle == 0) return null;
        }
        entry._handle = handle;
        Live[handle] = entry;
        if (owner.Alive && !owner.Unloading) return entry;
        entry.Dispose();
        return null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Run(ulong handle)
    {
        try
        {
            if (Live.TryGetValue(handle, out var entry) && entry.Active)
                UiModCalls.Invoke(entry._owner, static a => a(), entry._run, "Play menu");
        }
        catch { UiEngine.Log(LogLevel.Error, "Play menu callback failed."); }
    }

    /// <summary>Remove the entry and stop the callback.</summary>
    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, 0);
        if (handle == 0) return;
        Live.TryRemove(handle, out _);
        var api = Client.Sessions.Api;
        if (api != null && api->Remove != null) api->Remove(_owner.Owner, handle);
    }

    internal static void Retire(ModContext mod)
    {
        foreach (var pair in Live)
            if (ReferenceEquals(pair.Value._owner, mod)) pair.Value.Dispose();
    }
}

public static partial class Ui
{
    public static partial class Menus
    {
        /// <summary>Add a row immediately above Play. Lower order comes first. The callback runs in the live menu
        /// and can call Client.Sessions.Join. Null on an unsupported client or after unload. Since 1.0.</summary>
        public static PlayMenuEntry? AddBeforePlay(string title, Action onClick, int order = 0) =>
            PlayMenuEntry.Add(1, title, "", onClick, order);

        /// <summary>Put a tile before the game's Start and Join tiles. Lower order comes first. Supply an owned
        /// picture or a zero-based intro slide. While the picture loads the slide is shown. Since 1.0.</summary>
        public static PlayMenuEntry? AddPlayTile(string title, string description, Action onClick, int order = 0,
            uint slide = 0, NativeUiPicture? picture = null) =>
            PlayMenuEntry.Add(2, title, description, onClick, order, slide, picture);

        /// <summary>Run during each main menu or Play Selection frame. Use this to submit Join from other UI.
        /// Dispose to stop. Null when unavailable. Since 1.0.</summary>
        public static IDisposable? OnPlayMenu(Action run) => PlayMenuEntry.Add(3, "Play", "", run, 0);
    }
}
