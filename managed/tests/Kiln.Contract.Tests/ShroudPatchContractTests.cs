// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

// The real managed ownership, restore and sidecar path over the two native table prefixes.
public sealed unsafe class ShroudPatchContractTests : FakeTableTest
{
    private sealed class Live(params ModContext[] mods) : IModsBackend
    {
        public IReadOnlyList<ModEntry> All { get; } = mods.Select((m, i) => new ModEntry(m.Info.Id, m.Info.Id,
            m.Info.Version, m.Info.Directory, ModSide.Server, ModState.Loaded, null, [], i, m.Info)).ToArray();
        public ModSide Side => ModSide.Server;
        public ModEntry? Get(string id) => All.FirstOrDefault(e => e.Id == id);
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }

    private static bool? _held;
    private static bool _game;
    private static int _writes;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int State(uint* s)
    {
        s[7] = 11;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Patches(uint kind, uint session, uint* ids, byte* choices, uint count, byte* game)
    {
        if (kind != 0 || session != 11 || count > 1 || count > 0 && ids[0] != 0xBD41BFF8u) return 1;
        if (game != null) game[0] = _game ? (byte)1 : (byte)0;
        else
        {
            ++_writes;
            _held = count == 0 ? null : choices[0] == 1;
        }
        return 0;
    }

    [Fact]
    public void HoldsFollowTheWorldAndTheLiveModEvenWhenTheGameChangesUnderThem()
    {
        var old = ModsBackend.Current;
        var second = HostAccess.CreateContext(new ModInfo("z", "Z", "1.0.0", "."), 79, ".");
        var late = HostAccess.CreateContext(new ModInfo("late", "Late", "1.0.0", "."), 80, ".");
        var again = HostAccess.CreateContext(new ModInfo("late", "Late", "1.0.1", "."), 81, ".");
        try
        {
            _game = false;
            _held = null;
            _writes = 0;
            Swap(typeof(Lifecycle), "_phase", (int)ServerPhase.Running);
            Swap(typeof(WorldIndex), "_roots", new ShroudRoot[] { new("root", "", false, 1, null,
                new(KnowledgeQuery.IsSet(0x7740B10C), ProgressScope.Character)) });
            Swap(typeof(WorldIndex), "_thread", Thread.CurrentThread);
            Swap(typeof(WorldIndex), "_places", new WorldCatalog());
            var saves = Alloc<SavesNative.Table>();
            saves->Header = new ServiceHeader { Size = (uint)sizeof(SavesNative.Table), Version = 1 };
            Swap(typeof(SavesNative), "_table", Box(saves));
            Swap(typeof(SavesNative), "_looked", true);
            Swap(typeof(SavesRuntime), "_state", 1);
            Swap(typeof(SavesRuntime), "_loadedEventSeen", true);
            SavesRuntime.Store.CloseWorld();
            var c = stackalloc byte[64];
            *(ServiceHeader*)c = new ServiceHeader { Size = 64, Version = 1 };
            *(delegate* unmanaged[Cdecl]<uint*, int>*)(c + 8) = &State;
            var t = stackalloc byte[248];
            *(ServiceHeader*)t = new ServiceHeader { Size = 240, Version = 1 };
            *(delegate* unmanaged[Cdecl]<uint, uint, uint*, byte*, uint, byte*, int>*)(t + 240) = &Patches;
            var field = typeof(Client).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
            Swap(typeof(Client), "_table", Pointer.Box(null, field.FieldType));
            Backend.Tables["kiln.client"] = (nint)c;
            Backend.Tables["kiln.queries"] = (nint)t;
            ModsBackend.Current = new Live(Mod, second);
            Assert.Null(ShroudPatches.Read("root"));  // 240-byte prefix
            ((ServiceHeader*)t)->Size = 248;
            Assert.Null(ShroudPatches.Read("unknown"));
            Assert.False(ShroudPatches.Read("root")!.Cleared);
            Assert.Equal(0, _writes);
            Assert.True(ShroudPatches.Set("root", false));
            HostAccess.Current = second;
            Assert.True(ShroudPatches.Set("root", true));
            Assert.False(_held);
            _game = true;
            var patch = ShroudPatches.Read("root")!;
            Assert.True(patch.GameCleared);
            Assert.True(patch.MyChoice);
            Assert.False(patch.Cleared);
            Assert.Equal(Mod.Info.Id, patch.ModId);

            ShroudPatches.Stop();
            Assert.Null(_held);
            Assert.False(ShroudPatches.Read("root")!.Cleared);  // both choices restored from WorldData
            Mod.Retire();
            Assert.True(_held);
            Assert.Equal("z", ShroudPatches.Read("root")!.ModId);
            Assert.True(ShroudPatches.Set("root", null));
            Assert.Null(_held);
            Assert.True(ShroudPatches.Read("root")!.Cleared);
            Assert.False(WorldData.Contains("kiln.shroud.patches"));

            // A mod loaded while the world runs: its first call adds to what it saved before.
            HostAccess.Current = late;
            WorldData.Set("kiln.shroud.patches", new Dictionary<string, bool> { ["elsewhere"] = true });
            Assert.True(ShroudPatches.Set("root", false));
            Assert.False(_held);
            Assert.True(WorldData.TryGet<Dictionary<string, bool>>("kiln.shroud.patches", out var book));
            Assert.Equal(2, book.Count);

            // It is unloaded and comes back without a call: the saved choice holds from the next step on.
            late.Retire();
            Assert.Null(_held);
            HostAccess.Current = null;
            Step();
            Assert.Null(_held);
            ModsBackend.Current = new Live(second, again);
            Step();
            Assert.False(_held);
        }
        finally
        {
            ShroudPatches.Stop();
            second.Retire();
            late.Retire();
            again.Retire();
            Mod.Retire();
            ModsBackend.Current = old;
            SavesRuntime.Store.CloseWorld();
        }
    }
}
