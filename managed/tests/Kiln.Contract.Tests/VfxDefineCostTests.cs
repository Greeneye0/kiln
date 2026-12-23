// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>What a VFX or material block from code asks kiln.vfx for besides its own definition: a client can load 2,485 of them, and
/// the start's build report names every one, so a load reads that report once and not for each block.</summary>
public sealed unsafe class VfxDefineCostTests : FakeTableTest
{
    private static int _statusCalls, _defined;
    private static byte[] _status = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(byte* buffer, nuint cap, nuint* len)
    {
        _statusCalls++;
        *len = (nuint)_status.Length;
        if (cap <= (nuint)_status.Length) return VfxNative.BufferTooSmall;
        _status.CopyTo(new Span<byte>(buffer, (int)cap));
        buffer[_status.Length] = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDefineJson(ulong owner, GameDataMirror.Str json, byte* report, nuint cap, nuint* len)
    {
        var doc = JsonNode.Parse(Encoding.UTF8.GetString(json.Ptr, (int)json.Len))!;
        var o = new JsonObject { ["ok"] = true };
        foreach (var (section, key) in (ReadOnlySpan<(string, string)>)[("vfx", "blocks"), ("materials", "materials")])
            if (doc[section] is JsonObject blocks)
            {
                _defined += blocks.Count;
                o[key] = new JsonArray([.. blocks.Select(b => (JsonNode)new JsonObject { ["name"] = b.Key, ["status"] = "registered" })]);
            }
        var bytes = Encoding.UTF8.GetBytes(o.ToJsonString());
        bytes.CopyTo(new Span<byte>(report, (int)cap));
        *len = (nuint)bytes.Length;
        return 0;
    }

    private static readonly VfxBlock Spark = new() { Particles = [new ParticleBlock { Burst = 8, Lifetime = 0.5f }] };

    private void ServeTable(string status)
    {
        (_statusCalls, _defined, _status) = (0, 0, Encoding.UTF8.GetBytes(status));
        var t = Alloc<VfxNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(VfxNative.Table), Version = VfxNative.Version };
        t->DefineJson = &FakeDefineJson;
        t->BuildStatus = &FakeStatus;
        Serve(VfxNative.Name, t, typeof(VfxNative), "_table");
        Swap(typeof(VfxNative), "_looked", 0);
    }

    // a start's report as kiln.vfx writes it (set_status in native/services/vfx/boot.cpp), long enough that one read takes two calls
    private static string Report(params string[] refused) => new JsonObject
    {
        ["ok"] = refused.Length == 0,
        ["refusedMods"] = new JsonArray([.. refused.Select(r => (JsonNode)r)]),
        ["blocks"] = new JsonArray([.. Enumerable.Range(0, 600).Select(i => (JsonNode)new JsonObject { ["name"] = $"b{i}", ["guid"] = Guid.NewGuid().ToString(), ["detail"] = new string('x', 100) })]),
        ["fingerprint"] = "ok",
    }.ToJsonString();

    [Fact]
    public void A_load_reads_the_starts_report_once_however_many_effects_it_defines()
    {
        ServeTable(Report("other: over the game's VFX limit"));
        Assert.True(_status.Length > 64 * 1024);
        for (var i = 0; i < 60; i++) Blocks.Define($"cost-{i}", Spark);
        for (var i = 0; i < 20; i++) Blocks.Define($"cost-m{i}", new MaterialBlock { Roughness = 0.5f });
        Assert.Equal(80, _defined);
        Assert.Equal(2, _statusCalls);  // the length, then the text
    }

    [Fact]
    public void A_mod_the_start_refused_hears_why_at_every_block()
    {
        ServeTable(Report("other: over the game's VFX limit", "writer: its VFX do not fit", "writer: a second reason"));
        foreach (var name in (string[])["refused-a", "refused-b"])
        {
            var e = Assert.ThrowsAny<Exception>(() => Blocks.Define(name, Spark));
            Assert.Contains("writer: its VFX do not fit", e.Message);
        }
        Assert.Contains("writer: its VFX do not fit", Assert.ThrowsAny<Exception>(() => Blocks.Define("refused-m", new MaterialBlock { Roughness = 0.5f })).Message);
        Assert.Equal((0, 2), (_defined, _statusCalls));
    }

    [Fact]
    public void An_empty_report_is_not_taken_for_the_starts()
    {
        ServeTable("{}");
        Blocks.Define("early", Spark);
        _status = Encoding.UTF8.GetBytes(Report("writer: its VFX do not fit"));
        Assert.Contains("writer: its VFX do not fit", Assert.ThrowsAny<Exception>(() => Blocks.Define("late", Spark)).Message);
    }
}
