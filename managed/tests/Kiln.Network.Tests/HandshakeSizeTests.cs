// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.Network.Tests;

/// <summary>A handshake with long lists: War Horse's 145 player states made a value of 4,450 bytes, the decoder dropped the whole
/// HELLO and the client took the server for a vanilla one. The player-graph gate runs on a fake kiln.playeranim table.</summary>
[Collection(nameof(SteamGuardRelayTests))]  // Backend.Current: never at once with the engine tests
public sealed class HandshakeSizeTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly FakePlayerAnim _anim = new();

    public HandshakeSizeTests() => Backend.Current = _anim;

    public void Dispose()
    {
        Backend.Current = _previous;
        _anim.Dispose();
    }

    private static Wire.Hello HelloWith(IReadOnlyDictionary<string, string> properties) =>
        new(Wire.Protocol, "test", 7, [], [], properties);

    [Theory]
    [InlineData("mounted-rider-swing-to-the-left-heavy")]
    [InlineData("reiter-schlägt-weit-über-den-Kopf-🐎")]
    public void Two_hundred_long_state_names_go_out_in_a_hello_that_reads(string word)
    {
        var names = FakePlayerAnim.Names(200, word);
        _anim.Serve(names);
        var props = PlayerGraphGate.Properties();
        var frame = Wire.EncodeHello(HelloWith(props));
        var back = Wire.DecodeHello(frame);
        Assert.Equal("200", back.Properties[PlayerGraphGate.KeyCount]);
        Assert.Equal(_anim.Hash, back.Properties[PlayerGraphGate.KeyHash]);
        var states = back.Properties[PlayerGraphGate.KeyStates];
        Assert.InRange(Encoding.UTF8.GetByteCount(states), 1, 2048);
        var listed = PlayerGraphGate.Split(states);
        Assert.Equal(names.Take(listed.Count), listed);  // whole names, in order
        Assert.Equal(props, Dev28Wire.DecodeHello(frame).Properties);  // an older Kiln reads all of it

        // a server with one state more: the words still name some, and nothing is "missing" just because the list was cut
        _anim.Serve([.. names, "zz-mod/one-more"]);
        var text = PlayerGraphGate.Difference(back.Properties);
        Assert.NotNull(text);
        Assert.Contains($"the server has 201 states from mods (kiln-warhorse/{word}-000", text);
        Assert.Contains($"your game has 200 states (kiln-warhorse/{word}-000", text);
        Assert.DoesNotContain("you don't have", text);
        Assert.DoesNotContain("this server doesn't have", text);
    }

    [Fact]
    public void A_hello_built_the_old_way_with_a_4450_byte_list_is_read_without_it()
    {
        var frame = Wire.EncodeHello(HelloWith(new Dictionary<string, string>
        {
            [PlayerGraphGate.KeyHash] = "1111111111111111",
            [PlayerGraphGate.KeyStates] = new string('s', 4450),
            [PlayerGraphGate.KeyCount] = "145",
            ["mymod.hash"] = "abc",
        }));
        Assert.Throws<NetFormatException>(() => Dev28Wire.DecodeHello(frame));  // what an older server does with it
        var back = Wire.DecodeHello(frame);
        Assert.False(back.Properties.ContainsKey(PlayerGraphGate.KeyStates));
        Assert.Equal("1111111111111111", back.Properties[PlayerGraphGate.KeyHash]);
        Assert.Equal("145", back.Properties[PlayerGraphGate.KeyCount]);
        Assert.Equal("abc", back.Properties["mymod.hash"]);
    }
}

/// <summary>A kiln.playeranim v1 table up to state_at (kiln_playeranim.h), serving the states a test gives it, and a backend that
/// keeps the log. Its hash is one over the names, so other states are another graph.</summary>
internal sealed unsafe class FakePlayerAnim : IKilnBackend, IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Str
    {
        public byte* Ptr;
        public nuint Len;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct State
    {
        public uint Size, Status, Kind, Id;
        public fixed byte Guid[16];
        public Str Mod, Name, Like, Machine, Reason;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public uint Size, Version;
        public void* StateFn;
        public delegate* unmanaged[Cdecl]<Str> GraphHash;
        public void* GameState, GameStateIds, ModState;
        public delegate* unmanaged[Cdecl]<uint> StateCount;
        public delegate* unmanaged[Cdecl]<uint, State*, int> StateAt;
    }

    private static (Str Mod, Str Name)[] s_states = [];
    private static Str s_hash;
    private readonly Table* _table = (Table*)NativeMemory.AllocZeroed((nuint)sizeof(Table));
    public readonly List<string> Lines = [];
    public string Hash { get; private set; } = PlayerGraphGate.GameHash;

    public FakePlayerAnim()
    {
        _table->Size = (uint)sizeof(Table);
        _table->Version = 1;
        _table->GraphHash = &ServeHash;
        _table->StateCount = &ServeCount;
        _table->StateAt = &ServeAt;
        Serve([]);
    }

    /// <summary>n names of one mod, "kiln-warhorse/word-000" on.</summary>
    public static List<string> Names(int n, string word) => Enumerable.Range(0, n).Select(i => $"kiln-warhorse/{word}-{i:D3}").ToList();

    private static Str Alloc(string text) => new()
    {
        Ptr = (byte*)Marshal.StringToCoTaskMemUTF8(text),
        Len = (nuint)Encoding.UTF8.GetByteCount(text),
    };

    public void Serve(IReadOnlyList<string> states)
    {
        Free();
        s_states = states.Select(s => (Alloc(s[..s.IndexOf('/')]), Alloc(s[(s.IndexOf('/') + 1)..]))).ToArray();
        var h = 0xcbf29ce484222325ul;
        foreach (var b in Encoding.UTF8.GetBytes(string.Join('\n', states))) h = (h ^ b) * 0x100000001b3ul;
        Hash = states.Count == 0 ? PlayerGraphGate.GameHash : h.ToString("x16");
        s_hash = Alloc(Hash);
    }

    private static void Free()
    {
        foreach (var (mod, name) in s_states)
        {
            Marshal.FreeCoTaskMem((nint)mod.Ptr);
            Marshal.FreeCoTaskMem((nint)name.Ptr);
        }
        s_states = [];
        Marshal.FreeCoTaskMem((nint)s_hash.Ptr);
        s_hash = default;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static Str ServeHash() => s_hash;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ServeCount() => (uint)s_states.Length;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ServeAt(uint i, State* s)
    {
        s->Status = 0;  // live
        (s->Mod, s->Name) = s_states[i];
        return 0;
    }

    public string Version => "test";
    /// <summary>Which thread counts as the tick's (null: every one).</summary>
    public Thread? Tick;
    public bool IsTickThread => Tick is null || Thread.CurrentThread == Tick;
    public bool HasFeature(string name) => false;
    public void Log(ulong owner, LogLevel level, string text) { lock (Lines) Lines.Add($"[{level}] {text}"); }
    public nint Service(string name, uint minVersion) => name == "kiln.playeranim" ? (nint)_table : 0;
    public ulong OwnerCreate(string id) => 1;

    public void Dispose()
    {
        Free();
        NativeMemory.Free(_table);
    }
}
