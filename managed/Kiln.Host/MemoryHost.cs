// SPDX-License-Identifier: MIT
// The host's side of the memory line (MemoryLine.cs): when it is written, and what each part of Kiln holds. All of it runs on
// a pool thread (OffTickPoller), never on a game thread: it goes on in the menu and while a world loads, and no frame or
// step waits for the graphics driver or for the asset store.
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Kiln.Host;

internal sealed unsafe partial class HostRuntime
{
    /// <summary>kiln.internal.assets' table (native/services/assets/kiln_assets_internal.h), to the members asked here.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct AssetsMemoryApi
    {
        public uint Size, Version;
        public nint RegistryGeneration, CarryNow, CarryScalars, SoundTake, ComposedBy, Serves, RegistryEntry;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> Memory;
        public delegate* unmanaged[Cdecl]<KilnStr, byte*, nuint, nuint*, int> ModelMods;
    }

    /// <summary>kiln.internal.ui.memory's table (native/services/ui/ui_memory_internal.h): a client with kiln.ui.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct UiMemoryApi
    {
        public uint Size, Version;
        public delegate* unmanaged[Cdecl]<ulong*, ulong*, uint> Video;
    }

    private const int MemoryEveryMs = 60_000;
    private long _memoryAtWorldStart = long.MinValue / 2;
    private volatile List<(string Id, long Bytes)>? _packageBytes;  // by mod, as the first mod load left them; null before it
    private int _memoryCheckSaid;

    private void StartMemoryLook()
    {
        _memoryLook = new OffTickPoller("kiln memory line", MemoryEveryMs, LookAtMemory);
        _memoryLook.Soon(0);
    }

    /// <summary>The mods are loaded (the thread that loaded them): a line now, with the one by mod. Only a client hears of
    /// world starts (it alone subscribes to world events); a dedicated server loads its mods from its world's first step, so
    /// its world started here.</summary>
    private void MemoryWithMods()
    {
        _packageBytes = _mods.HeldPackages();
        if (!_client) _memory.WorldStarted();
        _memoryLook?.Soon(0);
    }

    /// <summary>A world starts, any of a game's worlds, which start within a moment: one line before it fills.</summary>
    private void MemoryAtWorldStart()
    {
        _memory.WorldStarted();
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _memoryAtWorldStart) < 5000) return;
        Interlocked.Exchange(ref _memoryAtWorldStart, now);
        _memoryLook?.Soon(0);
    }

    private void LookAtMemory()
    {
        try { _gameMemory.Drain(); }
        finally
        {
            _memory.Minute();
            LogStartupMemoryCheck();
        }
    }

    private void LogStartupMemoryCheck()
    {
        if (_packageBytes is null || Interlocked.CompareExchange(ref _memoryCheckSaid, 1, 0) != 0) return;
        try
        {
            var now = ReadMemory();
            var start = _memory.StartReading ?? now;
            var wine = _wine.Length > 0;
            var deck = wine && string.Equals(Environment.GetEnvironmentVariable("SteamDeck"), "1", StringComparison.Ordinal);
            var verdict = MemoryNotice.Evaluate(CurrentSide().ToString().ToLowerInvariant(), wine, deck, _memory.Previous, start, now);
            if (verdict is { } v) Log(v.Warn ? LogLevel.Warn : LogLevel.Info, v.Line);
        }
        catch { /* startup memory check never blocks or fails a start */ }
    }

    private AssetsMemoryApi* AssetsMemory()
    {
        var t = (AssetsMemoryApi*)Service("kiln.internal.assets", 1);
        return t != null && t->Version == 1 && t->Size >= (uint)sizeof(AssetsMemoryApi) ? t : null;
    }

    /// <summary>The cooked and effect files kiln.assets holds, in all and by mod id; null without the table.</summary>
    private (long Cooked, long Effects, List<(string Id, long Cooked, long Effects)> Mods)? HeldFiles()
    {
        var api = AssetsMemory();
        if (api == null) return null;
        var buffer = new byte[16384];
        for (var attempt = 0; attempt < 4; attempt++)  // it can grow between two calls
        {
            nuint length = 0;
            int rc;
            fixed (byte* p = buffer) rc = api->Memory(p, (nuint)buffer.Length, &length);
            if (rc == KilnAbi.ErrBufferTooSmall)
            {
                buffer = new byte[checked((int)length * 2 + 1)];
                continue;
            }
            if (rc != KilnAbi.Ok) return null;
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, checked((int)length)));
            var root = doc.RootElement;
            var mods = root.GetProperty("mods").EnumerateArray()
                .Select(m => (m[0].GetString()!, m[1].GetInt64(), m[2].GetInt64())).ToList();
            return (root.GetProperty("cooked").GetInt64(), root.GetProperty("effects").GetInt64(), mods);
        }
        return null;
    }

    /// <summary>The names of the mods whose model the game calls <paramref name="debugName"/>; null: none of theirs.</summary>
    private string? ModsOfModel(string debugName)
    {
        var api = AssetsMemory();
        if (api == null) return null;
        var name = Encoding.UTF8.GetBytes(debugName);
        var buffer = new byte[2048];
        nuint length = 0;
        int rc;
        fixed (byte* n = name)
        fixed (byte* p = buffer)
            rc = api->ModelMods(new KilnStr { Ptr = n, Len = (nuint)name.Length }, p, (nuint)buffer.Length, &length);
        if (rc != KilnAbi.Ok || length == 0) return null;
        var mods = (IModsBackend)_mods;
        return string.Join(", ", Encoding.UTF8.GetString(buffer, 0, (int)length).Split(", ").Select(id => mods.Get(id)?.Name ?? id));
    }

    private MemoryReading ReadMemory()
    {
        var r = MemoryReaders.Read(_wine.Length > 0);
        var files = HeldFiles();
        r = r with
        {
            Packages = PackageMemory.Held, Cooked = files?.Cooked, Effects = files?.Effects, GameVideo = _gameMemory.GameVideo,
            ModelsMissed = _gameMemory.ModelsMissed, TexturesMissed = _gameMemory.TexturesMissed,
        };
        var ui = (UiMemoryApi*)Service("kiln.internal.ui.memory", 1);
        ulong used = 0, budget = 0;
        if (ui != null && ui->Version == 1 && ui->Size >= (uint)sizeof(UiMemoryApi) && ui->Video(&used, &budget) != 0)
            r = r with { VideoUsed = (long)used, VideoBudget = (long)budget };
        return r;
    }

    private IReadOnlyList<ModMemory> MemoryByMod()
    {
        if (_packageBytes is not { } packages) return [];  // said once a start: not before the mods are loaded
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var mod in ((IModsBackend)_mods).All) names[mod.Id] = mod.Name;
        var held = new Dictionary<string, ModMemory>(StringComparer.Ordinal);
        ModMemory Of(string id) => held.TryGetValue(id, out var m) ? m : new(id, names.GetValueOrDefault(id, id), 0, 0, 0);
        foreach (var (id, bytes) in packages)
        {
            var mod = Of(id);
            held[id] = mod with { Package = mod.Package + bytes };
        }
        if (HeldFiles() is { } files)
            foreach (var (id, cooked, effects) in files.Mods)
                held[id] = Of(id) with { Cooked = cooked, Effects = effects };
        return [.. held.Values];
    }
}
