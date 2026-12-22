// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Kiln;

/// <summary>One explicitly published, versioned notification for the bundled EMF Lua host.</summary>
public sealed class EmfLuaHook
{
    private readonly WeakReference<EmfLua.Endpoint> _endpoint;
    internal EmfLuaHook(EmfLua.Endpoint endpoint) => _endpoint = new(endpoint);

    /// <summary>Queues a copy for local Lua listeners on the same world. Returns false when the provider
    /// is unavailable, the world changed, the value is too large or the queue is full.</summary>
    public bool Publish(JsonElement value) => _endpoint.TryGetTarget(out var target) && target.Publish(value);
}

/// <summary>One export a mod shares with EMF Lua scripts (<see cref="EmfLua.Provide"/> or <see cref="EmfLua.Hook"/>) as
/// Kiln keeps it now: its name, version, role and whose it is, never the handler (another mod's code is never handed out).
/// Read with <see cref="EmfLua.Exports"/>, <see cref="EmfLua.AllExports"/> and <see cref="EmfLua.FindExport"/>. A
/// snapshot: read again for a newer one. Since 1.0.</summary>
public sealed record EmfLuaExportInfo
{
    /// <summary>The full name Lua scripts call it by: the mod's id, a colon and <see cref="Member"/>
    /// (<c>example:api.quote</c>).</summary>
    public required string Name { get; init; }

    /// <summary>The member as given to <see cref="EmfLua.Provide"/> or <see cref="EmfLua.Hook"/> (<c>api.quote</c>).</summary>
    public required string Member { get; init; }

    /// <summary>The major version it was declared with.</summary>
    public int Major { get; init; }

    /// <summary>The role it was declared for: <see cref="LibraryRole.Authority"/> (the server world's side) or
    /// <see cref="LibraryRole.Client"/>.</summary>
    public LibraryRole Role { get; init; }

    /// <summary>A notification channel (<see cref="EmfLua.Hook"/>) rather than a function (<see cref="EmfLua.Provide"/>).</summary>
    public bool Hook { get; init; }

    /// <summary>The id of the mod that declared it (an export is always a mod's).</summary>
    public required string Mod { get; init; }

    /// <summary>The mod whose code reads declared it (the same mod load). False for another mod's and outside mod
    /// code.</summary>
    public bool Mine { get; init; }

    private readonly string _displayName = "EMF Lua export";

    /// <summary>Whose and which, for a player or an admin: "&lt;holder&gt;: &lt;member&gt; v&lt;major&gt;", the holder
    /// being the mod's name (its id when the name is empty) ("Quotes: api.quote v1"). Never null or empty: an empty value
    /// reads "EMF Lua export".</summary>
    public string DisplayName
    {
        get => _displayName;
        init => _displayName = string.IsNullOrEmpty(value) ? "EMF Lua export" : value;
    }
}

/// <summary>Versioned functions and notifications this mod shares with installed EMF Lua scripts.
/// Register in OnLoad. Only explicitly declared members are visible, under this mod's own ID.</summary>
/// <remarks>Replies and hook notifications are delivered later in the same process and world.
/// A hook here is a notification the C# provider publishes. It gives the script no control over game execution.
/// See the <see href="https://frostdev.io/kiln/api/modding/community-libraries.html#publish-an-api-for-emf-lua">Lua example</see>.</remarks>
public sealed unsafe class EmfLua
{
    private const int MaxBytes = 16384, CallerBytes = 128;
    private readonly ModContext _owner;
    private readonly List<Endpoint> _entries = [];
    private byte[]? _buffer;
    private bool _closed;
    private bool _started;
    private int _next;
    private Table* _api;

    internal EmfLua(ModContext owner) => _owner = owner;

    /// <summary>Exposes a function to local Lua mods. The handler receives the script's manifest ID and a
    /// copied JSON request on the provider's normal Pre tick. Validate arguments before changing anything.
    /// The returned JSON value goes to the requesting script only.</summary>
    public void Provide(string member, int major, Func<string, JsonElement, JsonElement> handler,
        LibraryRole role = LibraryRole.Authority) =>
        Register(member, major, role, handler ?? throw new ArgumentNullException(nameof(handler)));

    /// <summary>Declares a notification channel. Publish selected facts from a C# event or game hook.
    /// Listeners cannot change the original event.</summary>
    public EmfLuaHook Hook(string member, int major, LibraryRole role = LibraryRole.Authority) =>
        new(Register(member, major, role, null));

    /// <summary>This mod's exports as they are now (<see cref="Provide"/> and <see cref="Hook"/>), in the order they were
    /// declared: name, major, role and kind, never the handler. Empty when it declared none, once its unload began (its
    /// exports go then), and for a late call (code of a mod that already unloaded). <see cref="EmfLuaExportInfo.Mine"/>
    /// is true when this mod's own code reads. Whether a Lua script can reach an export now (the bundled host is there, the
    /// world's role matches) is not part of it. Any thread. Since 1.0.</summary>
    /// <seealso cref="Provide"/>
    /// <seealso cref="Hook"/>
    /// <seealso cref="AllExports"/>
    /// <seealso cref="FindExport"/>
    [AnyThread]
    public IReadOnlyList<EmfLuaExportInfo> Exports
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: Mine
        get => ModContext.TryReader("EmfLua.Exports", System.Reflection.Assembly.GetCallingAssembly(), out var reader)
            ? Snapshot(reader)
            : [];
    }

    /// <summary>Every loaded mod's EMF Lua exports (<see cref="Provide"/>, <see cref="Hook"/>), by mod id, then in each
    /// mod's declaration order: whose each is, never its handler. <see cref="EmfLuaExportInfo.Mine"/> marks the calling
    /// mod's own. An unloaded mod's exports are gone (they go when its unload begins); a late call reads empty. Any
    /// thread. Since 1.0.</summary>
    /// <seealso cref="FindExport"/>
    /// <seealso cref="Exports"/>
    [AnyThread]
    public static IReadOnlyList<EmfLuaExportInfo> AllExports
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: Mine
        get
        {
            if (!ModContext.TryReader("EmfLua.AllExports", System.Reflection.Assembly.GetCallingAssembly(), out var reader)) return [];
            var seen = new HashSet<ModContext>(ReferenceEqualityComparer.Instance);
            var all = new List<EmfLuaExportInfo>();
            foreach (var m in Mods.All.OrderBy(m => m.Id, StringComparer.Ordinal))
                if (m.Info is { } info && ModContext.FindLive(info) is { } mod && seen.Add(mod) && mod.EmfLuaIfMade is { } lua)
                    all.AddRange(lua.Snapshot(reader));
            return all;
        }
    }

    /// <summary>The export <paramref name="name"/> (the full name, <c>mod:member</c>, as Lua scripts name it) of major
    /// <paramref name="major"/> and <paramref name="role"/>, as its mod declared it with <see cref="Provide"/> or
    /// <see cref="Hook"/>: whose it is, never its handler. Null when no loaded mod declared it (also once that mod's
    /// unload began), and for a late call. Any thread. Since 1.0.</summary>
    /// <param name="name">The full name: the declaring mod's id, a colon and the member (<c>example:api.quote</c>).</param>
    /// <param name="major">The major version it was declared with.</param>
    /// <param name="role">The role it was declared for.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <seealso cref="AllExports"/>
    /// <seealso cref="Provide"/>
    [AnyThread]
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: Mine
    public static EmfLuaExportInfo? FindExport(string name, int major, LibraryRole role = LibraryRole.Authority)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!ModContext.TryReader("EmfLua.FindExport", System.Reflection.Assembly.GetCallingAssembly(), out var reader)) return null;
        var colon = name.IndexOf(':');
        if (colon <= 0 || Mods.Get(name[..colon])?.Info is not { } info || ModContext.FindLive(info)?.EmfLuaIfMade is not { } lua) return null;
        return lua.Snapshot(reader).FirstOrDefault(e => e.Name == name && e.Major == major && e.Role == role);
    }

    // This provider's exports as the reader sees them (a copy under the list's lock). None once the mod is gone or closed.
    private List<EmfLuaExportInfo> Snapshot(ModContext? reader)
    {
        if (_owner.Gone) return [];
        var mine = reader is not null && ReferenceEquals(reader, _owner);
        var holder = NamedCodeInfo.Holder(_owner);
        var prefix = _owner.Info.Id.Length + 1;
        lock (_entries)
            return _entries.Select(e => new EmfLuaExportInfo
            {
                Name = e.Name,
                Member = e.Name[prefix..],
                Major = e.Major,
                Role = e.Role,
                Hook = e.Handler is null,
                Mod = _owner.Info.Id,
                Mine = mine,
                DisplayName = $"{holder}: {e.Name[prefix..]} v{e.Major}",
            }).ToList();
    }

    private Endpoint Register(string member, int major, LibraryRole role, Func<string, JsonElement, JsonElement>? handler)
    {
        if (!ReferenceEquals(ModContext.CurrentMod, _owner) || !_owner.Alive || _owner.Unloading || _closed ||
            _started || LibraryExecution.InObservation || LibraryExecution.ReadOnly ||
            TaskExecutionScope.Current is not null || (_owner.Libraries != ModLibraries.None && _owner.Libraries.MayReceiveEvent))
            throw new InvalidOperationException("Register EMF Lua exports in the owning mod's OnLoad.");
        if (role is not (LibraryRole.Authority or LibraryRole.Client)) throw new ArgumentOutOfRangeException(nameof(role));
        if (_owner.Info.Side == ModSide.Client && role == LibraryRole.Authority)
            throw new InvalidOperationException("Client-only mods can only export LibraryRole.Client to EMF Lua.");
        if (_owner.Libraries == ModLibraries.None && _owner.Info.Side == ModSide.Server && role == LibraryRole.Client)
            throw new InvalidOperationException("Server-only mods can only export LibraryRole.Authority to EMF Lua.");
        if (major <= 0) throw new ArgumentOutOfRangeException(nameof(major));
        if (string.IsNullOrEmpty(member) || member.Length > 128 ||
            member.Split('.').Any(part => part.Length == 0 || !char.IsAsciiLetter(part[0]) ||
                part.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')))
            throw new ArgumentException("Use a local dotted member name such as api.quote.", nameof(member));
        var full = $"{_owner.Info.Id}:{member}";
        if (Encoding.UTF8.GetByteCount(full) > 192) throw new ArgumentException("The full name exceeds 192 bytes.", nameof(member));
        var entry = new Endpoint(this, full, major, role, handler);
        lock (_entries)  // the reads (Exports, AllExports, FindExport) copy the list from any thread
        {
            if (_entries.Any(e => e.Name == full && e.Major == major && e.Role == role))
                throw new InvalidOperationException($"Duplicate EMF Lua export {full} v{major}.");
            if (_entries.Count == 0)
            {
                _owner.UnloadStarting += Close;
                _owner.Tick.Pre += Pump;
            }
            _entries.Add(entry);
        }
        return entry;
    }

    private bool Live => !_closed && _owner.Alive && !_owner.Unloading &&
        ReferenceEquals(ModContext.CurrentMod, _owner) && _owner.Libraries.MayReceiveEvent;

    private static LibraryRole CurrentRole => Backend.Current.OnServerWorldThread ? LibraryRole.Authority : LibraryRole.Client;

    private void RetireAll(Table* api)
    {
        foreach (var item in _entries)
        {
            if (item.Id != 0) api->Retire(api->Self, item.Id);
            item.Id = 0;
        }
    }

    private void Pump(in TickInfo tick)
    {
        if (!Live || !Game.IsTickThread) return;
        _started = true;
        var api = (Table*)Backend.Current.Service("kiln.emf.libraries", 1);
        if (api == null || api->Size < sizeof(Table) || api->Version != 1 || api->Self == null ||
            api->Epoch == null || api->Offer == null || api->Retire == null || api->Take == null ||
            api->Reply == null || api->Publish == null)
        {
            foreach (var item in _entries) item.Id = 0;
            _api = null;
            return;
        }
        if (_api != api)
        {
            foreach (var item in _entries) item.Id = 0;
            _api = api;
        }
        var role = CurrentRole;
        if (_owner.Libraries != ModLibraries.None)
        {
            var world = _owner.Libraries.World;
            if (world.Status != LibraryStatus.Success || world.Role != role)
            {
                RetireAll(api);
                return;
            }
        }
        var kind = role == LibraryRole.Authority ? 0u : 2u;
        var epoch = api->Epoch(api->Self, kind);
        if (epoch == 0)
        {
            RetireAll(api);
            return;
        }
        foreach (var item in _entries)
        {
            if (item.Role != role)
            {
                if (item.Id != 0) api->Retire(api->Self, item.Id);
                item.Id = 0;
                continue;
            }
            if (item.Id != 0 && item.Epoch == epoch) continue;
            fixed (byte* name = item.Bytes)
            {
                item.Epoch = epoch;
                item.Id = api->Offer(api->Self, kind, epoch, new NativeStr { Ptr = name, Len = (nuint)item.Bytes.Length },
                    (uint)item.Major, item.Handler == null ? 1u : 0u);
            }
        }

        // One pass per endpoint, round-robin when the total budget is exhausted.
        int remaining = 32, count = _entries.Count;
        for (var i = 0; i < count && remaining > 0 && Live; i++)
        {
            var item = _entries[_next];
            _next = (_next + 1) % count;
            if (item.Id == 0 || item.Handler == null) continue;
            _buffer ??= new byte[MaxBytes + CallerBytes];
            while (remaining > 0 && Live)
            {
                Request request = default;
                fixed (byte* buffer = _buffer)
                    if (api->Take(api->Self, item.Id, &request, buffer, (uint)_buffer.Length) != 1) break;
                remaining--;
                if (!Live || api->Epoch(api->Self, kind) != epoch) return;
                byte[]? reply = null;
                try
                {
                    if (request.CallerSize is 0 or > CallerBytes || request.PayloadSize is 0 or > MaxBytes)
                        throw new InvalidDataException("Invalid EMF request size.");
                    var caller = Encoding.UTF8.GetString(_buffer, 0, (int)request.CallerSize);
                    using var document = JsonDocument.Parse(_buffer.AsMemory((int)request.CallerSize, (int)request.PayloadSize));
                    // An exported handler may bind C# library calls. Keep the tick's normal admissions and
                    // authority, and isolate any ExecutionContext or SynchronizationContext changes made by the handler.
                    var input = document.RootElement.Clone();
                    using var context = ExecutionContext.Capture();
                    if (context == null) throw new InvalidOperationException("EMF Lua callback has no execution context.");
                    var sync = SynchronizationContext.Current;
                    try { ExecutionContext.Run(context, _ => reply = Encode(item.Handler(caller, input)), null); }
                    finally { SynchronizationContext.SetSynchronizationContext(sync); }
                    if (reply == null)
                        _owner.Log.Warn($"EMF Lua {item.Name} v{item.Major} returned an empty or oversized reply (limit {MaxBytes} bytes).");
                }
                catch (Exception error)
                {
                    _owner.Log.Warn($"EMF Lua {item.Name} v{item.Major} failed ({error.GetType().Name}).");
                }
                if (!Live || (nint)api != Backend.Current.Service("kiln.emf.libraries", 1)) return;
                fixed (byte* bytes = reply)
                    api->Reply(api->Self, item.Id, request.Ticket,
                        new NativeStr { Ptr = bytes, Len = (nuint)(reply?.Length ?? 0) }, reply == null ? 1 : 0);
            }
        }
    }

    private static byte[]? Encode(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Undefined) return null;
        var text = value.GetRawText();
        return text.Length <= MaxBytes && Encoding.UTF8.GetByteCount(text) <= MaxBytes ? Encoding.UTF8.GetBytes(text) : null;
    }

    private string? Close()
    {
        if (_closed) return null;
        _closed = true;
        _owner.Tick.Pre -= Pump;
        var api = _api;
        _api = null;
        var available = api != null && (nint)api == Backend.Current.Service("kiln.emf.libraries", 1);
        lock (_entries)
        {
            foreach (var endpoint in _entries)
            {
                if (available && endpoint.Id != 0) api->Retire(api->Self, endpoint.Id);
                endpoint.Id = 0;
            }
            _entries.Clear();
        }
        _buffer = null;
        return null;
    }

    internal sealed class Endpoint(EmfLua provider, string name, int major, LibraryRole role,
        Func<string, JsonElement, JsonElement>? handler)
    {
        internal readonly string Name = name;
        internal readonly byte[] Bytes = Encoding.UTF8.GetBytes(name);
        internal readonly int Major = major;
        internal readonly LibraryRole Role = role;
        internal readonly Func<string, JsonElement, JsonElement>? Handler = handler;
        internal ulong Id, Epoch;

        internal bool Publish(JsonElement value)
        {
            // A checked observation cannot invoke game APIs. It can copy a fact into the
            // local queue on its original authority tick without calling a Lua listener.
            bool observation = LibraryExecution.InObservation && Role == LibraryRole.Authority &&
                Backend.Current.IsTickThread && Backend.Current.OnServerWorldThread && !TaskExecutionScope.InMenuHop;
            if ((!observation && !Game.IsTickThread) || !provider.Live || Role != CurrentRole || Id == 0) return false;
            if (provider._owner.Libraries != ModLibraries.None)
            {
                var world = provider._owner.Libraries.World;
                if (world.Status != LibraryStatus.Success || world.Role != Role) return false;
            }
            var api = provider._api;
            if (api == null || (nint)api != Backend.Current.Service("kiln.emf.libraries", 1) ||
                api->Epoch(api->Self, Role == LibraryRole.Authority ? 0u : 2u) != Epoch) return false;
            var payload = Encode(value);
            if (payload == null) return false;
            fixed (byte* bytes = payload)
                return api->Publish(api->Self, Id, new NativeStr { Ptr = bytes, Len = (nuint)payload.Length }) == 1;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Request
    {
        public ulong Ticket;
        public uint CallerSize, PayloadSize;
    }

    // Private peer of lua_host/library_api.h. No managed callback survives a native call.
    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public uint Size, Version;
        public void* Self;
        public nint Reset;
        public delegate* unmanaged[Cdecl]<void*, uint, ulong> Epoch;
        public delegate* unmanaged[Cdecl]<void*, uint, ulong, NativeStr, uint, uint, ulong> Offer;
        public delegate* unmanaged[Cdecl]<void*, ulong, void> Retire;
        public delegate* unmanaged[Cdecl]<void*, ulong, Request*, byte*, uint, int> Take;
        public delegate* unmanaged[Cdecl]<void*, ulong, ulong, NativeStr, int, int> Reply;
        public delegate* unmanaged[Cdecl]<void*, ulong, NativeStr, int> Publish;
    }
}
