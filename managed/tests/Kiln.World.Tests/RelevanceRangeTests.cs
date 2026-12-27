// SPDX-License-Identifier: MIT
// kiln.world.relevance (since 0.2.0-dev.33.37) over a fake native table: ABI record layout parity with kiln_world_relevance.h,
// template & live entity readbacks across Normal/FarCulling/AlwaysRelevant/Custom sources, never-null DisplayName,
// status diagnostics, internal set/clear validation, and capability/thread enforcement.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.WorldTests;

[Collection("kiln.world backend")]
public sealed unsafe class RelevanceRangeTests
{
    private sealed class RelBackend(nint table, bool row, bool tick) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => tick;
        public bool HasFeature(string name) => row && name == RelevanceNative.Capability;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => name == RelevanceNative.Service && table != 0 ? table : 0;
    }

    private static uint _available = 1;
    private static int _setCalls, _clearCalls, _getEntityRc;
    private static ulong _lastOwner;
    private static Guid _lastGuid;
    private static float _lastRange, _templateRange;
    private static uint _entitySource, _entityHasTemplate, _entityHooked;
    private static float _entityEffective, _entityCustom;
    private static Guid _entityTemplate;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeAvailable() => _available;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetTemplate(ulong owner, byte* guid, float range)
    {
        _setCalls++;
        _lastOwner = owner;
        _lastGuid = new Guid(new ReadOnlySpan<byte>(guid, 16));
        _lastRange = range;
        _templateRange = range;
        return RelevanceNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeClearOwner(ulong owner)
    {
        _clearCalls++;
        _lastOwner = owner;
        _templateRange = 0f;
        return RelevanceNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetRegistry(byte* guid, float range, ulong owner) => RelevanceNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGetTemplate(byte* guid, RelevanceNative.TemplateInfo* o)
    {
        if (o == null || o->Size < (uint)sizeof(RelevanceNative.TemplateInfo)) return RelevanceNative.InvalidArgument;
        o->RangeMeters = _templateRange;
        o->OwnerLayers = _templateRange > 0f ? 1u : 0u;
        o->OwnerMeters = _templateRange;
        return RelevanceNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGetEntity(uint entity, RelevanceNative.EntityInfo* o)
    {
        if (_getEntityRc != RelevanceNative.Ok) return _getEntityRc;
        if (o == null || o->Size < (uint)sizeof(RelevanceNative.EntityInfo)) return RelevanceNative.InvalidArgument;
        o->Source = _entitySource;
        o->EffectiveMeters = _entityEffective;
        o->CustomMeters = _entityCustom;
        o->HasTemplate = _entityHasTemplate;
        o->Hooked = _entityHooked;
        _entityTemplate.TryWriteBytes(new Span<byte>(o->TemplateGuid, 16));
        return RelevanceNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(RelevanceNative.Status* o)
    {
        if (o == null || o->Size < (uint)sizeof(RelevanceNative.Status)) return RelevanceNative.InvalidArgument;
        o->Available = _available;
        o->Hooked = _entityHooked;
        o->Faulted = _available == 0 ? 1u : 0u;
        o->ActiveTemplates = _templateRange > 0f ? 1u : 0u;
        o->ActiveEntities = _templateRange > 0f ? 2u : 0u;
        o->ScalarHits = 11;
        o->Avx2Hits = 29;
        o->ObserverScans = 7;
        o->Faults = _available == 0 ? 1u : 0u;
        return RelevanceNative.Ok;
    }

    private static T With<T>(Func<T> body, bool table = true, bool row = true, bool tick = true)
    {
        var t = (RelevanceNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(RelevanceNative.Table));
        t->Header = new ServiceHeader { Size = (uint)sizeof(RelevanceNative.Table), Version = RelevanceNative.Version };
        t->Available = &FakeAvailable;
        t->SetTemplate = &FakeSetTemplate;
        t->ClearOwner = &FakeClearOwner;
        t->SetRegistry = &FakeSetRegistry;
        t->GetTemplate = &FakeGetTemplate;
        t->GetEntity = &FakeGetEntity;
        t->GetStatus = &FakeStatus;
        var old = Backend.Current;
        Backend.Current = new RelBackend(table ? (nint)t : 0, row, tick);
        RelevanceNative.Forget();
        _available = 1;
        _setCalls = _clearCalls = 0;
        _getEntityRc = RelevanceNative.Ok;
        _lastOwner = 0;
        _lastGuid = Guid.Empty;
        _lastRange = _templateRange = 0f;
        _entitySource = 0;
        _entityEffective = 100f;
        _entityCustom = 0f;
        _entityHasTemplate = 1;
        _entityHooked = 0;
        _entityTemplate = Guid.Empty;
        try
        {
            return body();
        }
        finally
        {
            Backend.Current = old;
            RelevanceNative.Forget();
            NativeMemory.Free(t);
        }
    }

    [Fact]
    public void The_managed_mirror_matches_kiln_world_relevance_h()
    {
        Assert.Equal(24, sizeof(RelevanceNative.TemplateInfo));
        Assert.Equal(48, sizeof(RelevanceNative.EntityInfo));
        Assert.Equal(72, sizeof(RelevanceNative.Status));
        Assert.Equal(64, sizeof(RelevanceNative.Table));
        Assert.Equal(20, (int)Marshal.OffsetOf<RelevanceNative.TemplateInfo>(nameof(RelevanceNative.TemplateInfo.OwnerMeters)));
        Assert.Equal(24, (int)Marshal.OffsetOf<RelevanceNative.EntityInfo>("TemplateGuid"));
        Assert.Equal(40, (int)Marshal.OffsetOf<RelevanceNative.EntityInfo>(nameof(RelevanceNative.EntityInfo.Reserved)));
        Assert.Equal(24, (int)Marshal.OffsetOf<RelevanceNative.Status>(nameof(RelevanceNative.Status.ScalarHits)));
        Assert.Equal(56, (int)Marshal.OffsetOf<RelevanceNative.Status>(nameof(RelevanceNative.Status.Detail)));
    }

    [Fact]
    public void Template_and_entity_readbacks_cover_all_four_sources_and_display_names()
    {
        var g = Guid.Parse("d5d05217-52dc-467a-9192-26b4f661d8d9");
        With(() =>
        {
            Assert.True(World.RelevanceRangeAvailable);
            Assert.Equal(0f, World.GetTemplateVisibilityRange(Guid.Empty));
            Assert.Equal(0f, World.GetTemplateVisibilityRange(g));

            World.SetTemplateVisibilityRange(42, g, 350f);
            Assert.Equal((1, 42ul, g, 350f), (_setCalls, _lastOwner, _lastGuid, _lastRange));
            Assert.Equal(350f, World.GetTemplateVisibilityRange(g));

            var st = World.RelevanceRangeStatus;
            Assert.Equal((true, 1, 2, 11ul, 29ul, 7ul, ""), (st.Available, st.ActiveTemplates, st.ActiveEntities, st.ScalarHits, st.Avx2Hits, st.ObserverScans, st.Detail));

            // Normal
            _entitySource = (uint)VisibilityRangeSource.Normal;
            _entityEffective = 100f;
            _entityCustom = 0f;
            _entityTemplate = g;
            var rNormal = World.GetEntityVisibilityRange(new EntityId(10));
            Assert.NotNull(rNormal);
            Assert.Equal((100f, 0f, VisibilityRangeSource.Normal, g, true, false),
                (rNormal.EffectiveMeters, rNormal.CustomMeters, rNormal.Source, rNormal.Template, rNormal.HasTemplate, rNormal.Hooked));
            Assert.Equal("100 m (normal)", rNormal.DisplayName);
            Assert.Equal(rNormal.DisplayName, rNormal.ToString());

            // FarCulling
            _entitySource = (uint)VisibilityRangeSource.FarCulling;
            _entityEffective = 200f;
            var rFar = World.GetEntityVisibilityRange(new EntityId(11))!;
            Assert.Equal("200 m (far culling)", rFar.DisplayName);

            // AlwaysRelevant
            _entitySource = (uint)VisibilityRangeSource.AlwaysRelevant;
            _entityEffective = float.PositiveInfinity;
            var rAlways = World.GetEntityVisibilityRange(new EntityId(12))!;
            Assert.True(float.IsPositiveInfinity(rAlways.EffectiveMeters));
            Assert.Equal("always relevant", rAlways.DisplayName);

            // Custom
            _entitySource = (uint)VisibilityRangeSource.Custom;
            _entityEffective = 350f;
            _entityCustom = 350f;
            _entityHooked = 1;
            var rCustom = World.GetEntityVisibilityRange(new EntityId(13))!;
            Assert.Equal("350 m (custom)", rCustom.DisplayName);
            Assert.True(rCustom.Hooked);

            // Missing entity / EntityId.None -> null
            Assert.Null(World.GetEntityVisibilityRange(EntityId.None));
            _getEntityRc = RelevanceNative.NotFound;
            Assert.Null(World.GetEntityVisibilityRange(new EntityId(999)));

            // Clear owner drops layers
            World.ClearOwnerVisibilityRanges(42);
            Assert.Equal((1, 42ul, 0f), (_clearCalls, _lastOwner, World.GetTemplateVisibilityRange(g)));
            return 0;
        });
    }

    [Fact]
    public void Invalid_arguments_wrong_thread_and_unavailable_row_are_refused()
    {
        var g = Guid.NewGuid();
        With(() =>
        {
            Assert.Throws<ArgumentException>(() => World.SetTemplateVisibilityRange(1, Guid.Empty, 300f));
            Assert.Throws<ArgumentOutOfRangeException>(() => World.SetTemplateVisibilityRange(1, g, -5f));
            Assert.Throws<ArgumentOutOfRangeException>(() => World.SetTemplateVisibilityRange(1, g, float.NaN));
            Assert.Throws<ArgumentOutOfRangeException>(() => World.SetTemplateVisibilityRange(1, g, float.PositiveInfinity));
            Assert.Equal(0, _setCalls);
            return 0;
        });

        With(() => Assert.Throws<InvalidOperationException>(() => World.GetEntityVisibilityRange(new EntityId(5))), tick: false);
        With(() => Assert.Throws<InvalidOperationException>(() => World.SetTemplateVisibilityRange(1, g, 300f)), tick: false);

        var ex1 = With(() => Assert.Throws<KilnUnavailableException>(() => World.GetEntityVisibilityRange(new EntityId(5))), table: false);
        Assert.Equal(World.RelevanceRangeCapability, ex1.Capability);
        var ex2 = With(() => Assert.Throws<KilnUnavailableException>(() => World.SetTemplateVisibilityRange(1, g, 300f)), row: false);
        Assert.Equal(World.RelevanceRangeCapability, ex2.Capability);
        Assert.Equal(0f, With(() => World.GetTemplateVisibilityRange(g), table: false));
        Assert.Equal(default(RelevanceRangeStatus) with { Detail = "" }, With(() => World.RelevanceRangeStatus, table: false));
    }
}
