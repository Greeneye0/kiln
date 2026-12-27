// SPDX-License-Identifier: MIT
// CreatureRef.VisibilityRange and CreatureRef.VisibilityRangeInfo (since 0.2.0-dev.33.37) over a fake kiln.world.relevance table:
// live effective metres across Normal/FarCulling/AlwaysRelevant/Custom, KeyNotFoundException on missing entity for
// VisibilityRange, null for VisibilityRangeInfo (including late calls of an unloaded mod), and thread/capability checks.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.CreaturesTests;

[Collection("UnreadableValue")]
public sealed unsafe class CreatureVisibilityRangeTests
{
    private sealed class RelBackend(nint table, bool tick) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => tick;
        public bool HasFeature(string name) => table != 0 && name == RelevanceNative.Capability;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => name == RelevanceNative.Service && table != 0 ? table : 0;
    }

    private static int _reads, _rc;
    private static uint _source, _hasTemplate, _hooked;
    private static float _effective, _custom;
    private static Guid _template;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeAvailable() => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGetEntity(uint entity, RelevanceNative.EntityInfo* o)
    {
        _reads++;
        if (_rc != RelevanceNative.Ok) return _rc;
        o->Source = _source;
        o->EffectiveMeters = _effective;
        o->CustomMeters = _custom;
        o->HasTemplate = _hasTemplate;
        o->Hooked = _hooked;
        _template.TryWriteBytes(new Span<byte>(o->TemplateGuid, 16));
        return RelevanceNative.Ok;
    }

    private static void WithTable(Action run, bool table = true, bool tick = true)
    {
        var t = (RelevanceNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(RelevanceNative.Table));
        t->Header = new ServiceHeader { Size = (uint)sizeof(RelevanceNative.Table), Version = RelevanceNative.Version };
        t->Available = &FakeAvailable;
        t->GetEntity = &FakeGetEntity;
        var old = Backend.Current;
        Backend.Current = new RelBackend(table ? (nint)t : 0, tick);
        RelevanceNative.Forget();
        _reads = 0;
        _rc = RelevanceNative.Ok;
        _source = (uint)VisibilityRangeSource.Custom;
        _effective = 350f;
        _custom = 350f;
        _hasTemplate = 1;
        _hooked = 1;
        _template = Guid.Parse("53bf33ac-f81a-4874-9f0c-7c23daf4e24e");
        try
        {
            run();
        }
        finally
        {
            Backend.Current = old;
            RelevanceNative.Forget();
            NativeMemory.Free(t);
        }
    }

    [Fact]
    public void Reads_live_visibility_range_and_info_for_all_sources()
    {
        WithTable(() =>
        {
            var e = new EntityId(401);
            Assert.Equal(350f, Creatures.Of(e).VisibilityRange);
            var info = Creatures.Of(e).VisibilityRangeInfo;
            Assert.NotNull(info);
            Assert.Equal((350f, 350f, VisibilityRangeSource.Custom, _template, true, true),
                (info.EffectiveMeters, info.CustomMeters, info.Source, info.Template, info.HasTemplate, info.Hooked));
            Assert.Equal("350 m (custom)", info.DisplayName);

            _source = (uint)VisibilityRangeSource.FarCulling;
            _effective = 200f;
            _custom = 0f;
            Assert.Equal(200f, Creatures.Of(e).VisibilityRange);
            Assert.Equal(VisibilityRangeSource.FarCulling, Creatures.Of(e).VisibilityRangeInfo!.Source);

            _source = (uint)VisibilityRangeSource.AlwaysRelevant;
            _effective = float.PositiveInfinity;
            Assert.True(float.IsPositiveInfinity(Creatures.Of(e).VisibilityRange));
            Assert.Equal("always relevant", Creatures.Of(e).VisibilityRangeInfo!.DisplayName);
        });
    }

    [Fact]
    public void Missing_entity_throws_on_VisibilityRange_and_returns_null_on_VisibilityRangeInfo()
    {
        WithTable(() =>
        {
            _rc = RelevanceNative.NotFound;
            var e = new EntityId(9999);
            Assert.Throws<KeyNotFoundException>(() => _ = Creatures.Of(e).VisibilityRange);
            Assert.Null(Creatures.Of(e).VisibilityRangeInfo);
        });
    }

    [Fact]
    public void Late_call_of_an_unloaded_mod_returns_null_on_VisibilityRangeInfo_without_reading()
    {
        WithTable(() =>
        {
            var gone = new ModContext(new ModInfo("vis-late", "vis-late", "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath());
            gone.Retire();
            var saved = ModContext.CurrentMod;
            ModContext.CurrentMod = gone;
            try
            {
                Assert.Null(Creatures.Of(new EntityId(401)).VisibilityRangeInfo);
            }
            finally { ModContext.CurrentMod = saved; }
            Assert.Equal(0, _reads);
        }, tick: false);
    }

    [Fact]
    public void Off_tick_and_unavailable_surface_throw_expected_exceptions()
    {
        WithTable(() => Assert.Throws<InvalidOperationException>(() => _ = Creatures.Of(new EntityId(1)).VisibilityRange), tick: false);
        WithTable(() => Assert.Throws<InvalidOperationException>(() => _ = Creatures.Of(new EntityId(1)).VisibilityRangeInfo), tick: false);
        WithTable(() =>
        {
            var ex = Assert.Throws<KilnUnavailableException>(() => _ = Creatures.Of(new EntityId(1)).VisibilityRange);
            Assert.Equal(World.RelevanceRangeCapability, ex.Capability);
        }, table: false);
    }
}
