// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>A row says "available" exactly when the call it stands for works: checked on fake native tables whose
/// hooks are on or off, against the call itself.</summary>
public sealed unsafe class GameplayRowTruthTests : FakeTableTest
{
    private static byte _spawnHook, _entityHooks;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(GameplayNative.Status* s)
    {
        s->SpawnHook = _spawnHook;
        s->EntityHooks = _entityHooks;
        return 0;
    }

    // native hooks_spawn_replace: refused while the random spawners' hook is off
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSpawnReplace(ulong owner, byte* from, byte* to, float chance) => _spawnHook != 0 ? 0 : 3;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeEntityFilter(uint categories) => 0;

    private void UseTable(bool spawnHook, bool entityHooks)
    {
        _spawnHook = spawnHook ? (byte)1 : (byte)0;
        _entityHooks = entityHooks ? (byte)1 : (byte)0;
        // the table, then entity_filter, spawn_replace, spawn_replace_clear, component_change appended after it
        var size = sizeof(GameplayNative.Table) + 4 * sizeof(nint);
        var t = (GameplayNative.Table*)NativeMemory.AllocZeroed((nuint)size);
        t->Header = new ServiceHeader { Size = (uint)size, Version = 1 };
        t->Status = &FakeStatus;
        var tail = (nint*)((byte*)t + sizeof(GameplayNative.Table));
        tail[0] = (nint)(delegate* unmanaged[Cdecl]<uint, int>)&FakeEntityFilter;
        tail[1] = (nint)(delegate* unmanaged[Cdecl]<ulong, byte*, byte*, float, int>)&FakeSpawnReplace;
        Swap(typeof(Gameplay), "_listening", 1);  // no native subscription on a fake table
        Serve("kiln.gameplay", t, typeof(GameplayNative), "_table");
        StartRows(typeof(Gameplay).Assembly);
    }

    [Fact]
    public void Spawn_replacement_is_unavailable_while_the_spawn_hook_is_off_and_the_call_says_the_same()
    {
        UseTable(spawnHook: false, entityHooks: true);
        var row = Capabilities.Get("gameplay.spawn_replace");
        Assert.Equal(CapabilityState.Unavailable, row.State);
        Assert.Equal(CapabilityReason.Faulted, row.Reason);
        Assert.Contains("spawners' hook is off", row.ReasonText);
        AssertUnavailable("gameplay.spawn_replace", () => Gameplay.ReplaceNaturalSpawns(Guid.NewGuid(), Guid.NewGuid()));
    }

    [Fact]
    public void Spawn_replacement_is_available_with_the_hook_and_then_the_call_works()
    {
        UseTable(spawnHook: true, entityHooks: true);
        Assert.True(Capabilities.Is("gameplay.spawn_replace"));
        Assert.True(Capabilities.Is("gameplay.entity_events"));
        using var replacement = Gameplay.ReplaceNaturalSpawns(Guid.NewGuid(), Guid.NewGuid(), 0.5);
    }

    [Fact]
    public void Entity_events_follow_the_entity_hooks()
    {
        UseTable(spawnHook: true, entityHooks: false);
        Assert.False(Gameplay.EntityEventsAvailable);
        Assert.Equal(CapabilityReason.Faulted, Capabilities.Get("gameplay.entity_events").Reason);
    }
}

/// <summary>assets.textures and the parts of kiln.assets whose hooks can be off.</summary>
public sealed unsafe class AssetsRowTruthTests : ManagedReflectionTest
{
    private sealed class OnSide(ModSide side) : IModsBackend
    {
        public IReadOnlyList<ModEntry> All => [];
        public ModSide Side => side;
        public ModEntry? Get(string id) => null;
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }

    private static bool _resources, _content, _client;
    private static byte[] _status = [];

    // what native/services/assets prints: the store's counters, then "hooks" (the reasons unescaped)
    private static void Status(bool resources, bool content, bool icons, string why) =>
        _status = Encoding.UTF8.GetBytes(
            "{\"resources\":3,\"blobs\":0,\"hooks\":{\"resources\":" + (resources ? "true" : "false") + ",\"resourcesWhy\":\"" +
            (resources ? "" : why) + "\",\"content\":" + (content ? "true" : "false") + ",\"contentWhy\":\"" + (content ? "" : why) +
            "\",\"container\":-1,\"containerOpen\":false,\"port\":false,\"reads\":0,\"readBytes\":0,\"readMisses\":0,\"uiIcons\":" +
            (icons ? "true" : "false") + ",\"uiWhy\":\"\",\"uiCache\":false,\"populates\":0,\"service\":\"0x0\"}}");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(byte* json, nuint cap, nuint* len)
    {
        *len = (nuint)_status.Length;
        if (json == null || cap <= (nuint)_status.Length) return 5;
        for (var i = 0; i < _status.Length; i++) json[i] = _status[i];
        json[_status.Length] = 0;
        return 0;
    }

    private static AssetKey _textureKey;
    private static byte[] _textureBytes = [];
    private static int _textureCalls;
    private static ulong _textureOwner, _revertedOwner;
    private static int _textureResult, _listResult, _listCalls;
    private static Guid _waterOwner;
    private static int _waterCount;
    private static uint _waterPart;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ResourceList(uint type, AssetsNative.Key* keys, nuint cap, nuint* count)
    {
        ++_listCalls;
        *count = type == 0x3d429775u ? (nuint)_waterCount : 0;
        if (_listResult == AssetsNative.Unavailable)
        {
            *count = 0;
            return _listResult;
        }
        // A second mod adds a resource between a size probe and a fill.
        if (_listResult == AssetsNative.BufferTooSmall && cap > 0) *count += 1;
        if (cap < *count) return AssetsNative.BufferTooSmall;
        for (nuint i = 0; i < *count; i++)
        {
            keys[i].Type = type;
            keys[i].Part = _waterPart;
            _waterOwner.TryWriteBytes(new Span<byte>(keys[i].Guid, 16));
        }
        return AssetsNative.Ok;
    }

    // native texture_override_img: client only, and both the resource and the content hooks
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeTexture(ulong owner, AssetsNative.Key* key, void* png, nuint len)
    {
        ++_textureCalls;
        if (!_client || !_resources || !_content) return AssetsNative.Unavailable;
        if (_textureResult != AssetsNative.Ok) return _textureResult;
        _textureOwner = owner;
        _textureKey = new AssetKey(new Guid(new ReadOnlySpan<byte>(key->Guid, 16)), key->Type, key->Part);
        _textureBytes = new ReadOnlySpan<byte>(png, (int)len).ToArray();
        return AssetsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Revert(ulong owner) => _revertedOwner = owner;

    public override void Dispose()
    {
        Mod.Retire();
        base.Dispose();
    }

    private AssetsNative.Table* UseTable(ModSide side, bool resources, bool content, string why = "")
    {
        _client = side == ModSide.Client;
        _resources = resources;
        _content = content;
        Status(resources, content, icons: _client, why);
        var t = Alloc<AssetsNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(AssetsNative.Table), Version = 1 };
        t->Status = &FakeStatus;
        t->TextureOverridePng = &FakeTexture;
        t->ResourceList = &ResourceList;
        t->RevertOwner = &Revert;
        _revertedOwner = 0;
        _waterOwner = Guid.Parse("4ae2414d-c834-49b5-9321-0d45ae5a9b83");
        _waterCount = 1;
        _waterPart = 0;
        _listResult = _textureResult = AssetsNative.Ok;
        _listCalls = 0;
        Serve("kiln.assets", t, typeof(Assets), "_table");
        Swap(typeof(ModsBackend), "<Current>k__BackingField", new OnSide(side));
        // Refresh, not Ensure: the first read of Assets' table field above may have run its static constructor, which
        // reports the rows before the table was served (when no earlier test in this process touched Assets)
        Assets.Rows.Refresh();
        return t;
    }

    private static void OverrideTexture() => Assets.OverrideTexture(new AssetKey(Guid.NewGuid(), AssetKey.UiTextureType), [1, 2, 3]);

    [Fact]
    public void Water_textures_use_the_renderer_owner_and_cooked_parts_in_the_existing_texture_call()
    {
        UseTable(ModSide.Client, resources: true, content: true);
        EnumType("keen::RenderWaterTexture", 1, ("Caustics", 1), ("WaterwaveNormal", 2), ("WaterflowNormal", 3),
            ("WaterflowMask", 4), ("WaterfallNormal", 5), ("WaterfallMask", 6), ("ShorelineNormal", 7),
            ("ShorelineMask", 8), ("ShorelineWave", 9));
        WaterTextureSlot[] slots =
        [
            WaterTextureSlot.Caustics, WaterTextureSlot.WaveNormal, WaterTextureSlot.FlowNormal,
            WaterTextureSlot.FlowMask, WaterTextureSlot.WaterfallNormal, WaterTextureSlot.WaterfallMask,
            WaterTextureSlot.ShorelineNormal, WaterTextureSlot.ShorelineMask, WaterTextureSlot.ShorelineWave,
        ];
        var before = _textureCalls;
        for (int i = 0; i < slots.Length; ++i)
        {
            byte[] bytes = [137, 80, 78, 71, (byte)i];
            Assets.OverrideWaterTexture(slots[i], bytes);
            Assert.Equal(before + i + 1, _textureCalls);
            Assert.Equal(Mod.Owner, _textureOwner);
            Assert.Equal(Guid.Parse("4ae2414d-c834-49b5-9321-0d45ae5a9b83"), _textureKey.Guid);
            Assert.Equal(0x3002d39du, _textureKey.Type);
            Assert.Equal((uint)i + 1, _textureKey.Part);
            Assert.Equal(bytes, _textureBytes);
        }
        Mod.Retire();
        Assert.Equal(Mod.Owner, _revertedOwner);
    }

    [Theory]
    [InlineData(nameof(AssetsNative.Table.ResourceList))]
    [InlineData(nameof(AssetsNative.Table.TextureOverridePng))]
    [InlineData(nameof(AssetsNative.Table.RevertOwner))]
    public void Water_requires_lookup_registration_and_cleanup_even_with_hooks_on(string missing)
    {
        var table = UseTable(ModSide.Client, resources: true, content: true);
        if (missing == nameof(AssetsNative.Table.ResourceList)) table->ResourceList = null;
        else if (missing == nameof(AssetsNative.Table.TextureOverridePng)) table->TextureOverridePng = null;
        else table->RevertOwner = null;
        EnumType("keen::RenderWaterTexture", 1, ("Caustics", 1));
        AssertUnavailable("assets.textures", () => Assets.OverrideWaterTexture(WaterTextureSlot.Caustics, [1]));
        Assert.Equal(0, _listCalls);
    }

    [Fact]
    public void Water_does_not_register_without_a_calling_mod()
    {
        UseTable(ModSide.Client, resources: true, content: true);
        EnumType("keen::RenderWaterTexture", 1, ("Caustics", 1));
        HostAccess.Current = null;
        var before = _textureCalls;
        Assert.Throws<InvalidOperationException>(() => Assets.OverrideWaterTexture(WaterTextureSlot.Caustics, [1]));
        Assert.Equal(before, _textureCalls);
    }

    [Theory]
    [InlineData(AssetsNative.Unavailable)]
    [InlineData(AssetsNative.BufferTooSmall)]
    public void Water_refuses_unreadable_or_growing_renderer_lists_without_registering(int result)
    {
        UseTable(ModSide.Client, resources: true, content: true);
        EnumType("keen::RenderWaterTexture", 1, ("Caustics", 1));
        _listResult = result;
        var before = _textureCalls;
        AssertUnavailable("assets.textures", () => Assets.OverrideWaterTexture(WaterTextureSlot.Caustics, [1]));
        Assert.Equal(1, _listCalls);
        Assert.Equal(before, _textureCalls);
    }

    [Fact]
    public void Water_reports_a_missing_cooked_texture_as_unavailable_and_preserves_other_encoder_errors()
    {
        UseTable(ModSide.Client, resources: true, content: true);
        EnumType("keen::RenderWaterTexture", 1, ("WaterflowMask", 4));
        void Override() => Assets.OverrideWaterTexture(WaterTextureSlot.FlowMask, [1]);
        _textureResult = AssetsNative.NotFound;
        var missing = AssertUnavailable("assets.textures", Override);
        Assert.Contains("FlowMask", missing.Reason);
        _textureResult = AssetsNative.InvalidArgument;
        Assert.Throws<ArgumentException>(Override);
        _textureResult = AssetsNative.Unavailable;
        AssertUnavailable("assets.textures", Override);
        _textureResult = 6; // KILN_ERR_REVOKED
        Assert.Throws<InvalidOperationException>(Override);
    }

    [Theory]
    [InlineData(ModSide.Server, true, true)]
    [InlineData(ModSide.Client, true, false)]
    [InlineData(ModSide.Client, false, true)]
    public void Water_checks_side_and_both_hooks_before_resolving_the_renderer(ModSide side, bool resources, bool content)
    {
        UseTable(side, resources, content);
        EnumType("keen::RenderWaterTexture", 1, ("Caustics", 1));
        var before = _textureCalls;
        AssertUnavailable("assets.textures", () => Assets.OverrideWaterTexture(WaterTextureSlot.Caustics, [1]));
        Assert.Equal(0, Lookups);
        Assert.Equal(0, _listCalls);
        Assert.Equal(before, _textureCalls);
    }

    [Fact]
    public void Water_uses_the_current_enum_and_owner_and_refuses_ambiguous_archives()
    {
        UseTable(ModSide.Client, resources: true, content: true);
        EnumType("keen::RenderWaterTexture", 1, ("WaterflowMask", 57));
        _waterOwner = Guid.NewGuid();
        Assets.OverrideWaterTexture(WaterTextureSlot.FlowMask, [1]);
        Assert.Equal(_waterOwner, _textureKey.Guid);
        Assert.Equal(57u, _textureKey.Part);
        var before = _textureCalls;
        foreach (int count in new[] { 0, 2 })
        {
            _waterCount = count;
            AssertUnavailable("assets.textures", () => Assets.OverrideWaterTexture(WaterTextureSlot.FlowMask, [1]));
        }
        _waterCount = 1;
        _waterPart = 4;
        AssertUnavailable("assets.textures", () => Assets.OverrideWaterTexture(WaterTextureSlot.FlowMask, [1]));
        _waterPart = 0;
        _waterOwner = Guid.Empty;
        AssertUnavailable("assets.textures", () => Assets.OverrideWaterTexture(WaterTextureSlot.FlowMask, [1]));
        Assert.Equal(before, _textureCalls);
    }

    [Theory]
    [InlineData("Unknown", 2, "Other", 1)]
    [InlineData("Caustics", 2, "Caustics", 3)]
    [InlineData("Caustics", 1, "Alias", 1)]
    [InlineData("Caustics", 0, "Other", 1)]
    [InlineData("Caustics", -1, "Other", 1)]
    [InlineData("Caustics", 256, "Other", 1)]
    public void Water_refuses_missing_duplicate_aliased_or_invalid_parts(string first, long value, string other, long second)
    {
        UseTable(ModSide.Client, resources: true, content: true);
        EnumType("keen::RenderWaterTexture", 1, (first, value), (other, second));
        var before = _textureCalls;
        AssertUnavailable("assets.textures", () => Assets.OverrideWaterTexture(WaterTextureSlot.Caustics, [1]));
        Assert.Equal(before, _textureCalls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void Water_requires_a_reflected_byte_enum(int width)
    {
        UseTable(ModSide.Client, resources: true, content: true);
        if (width != 0) EnumType("keen::RenderWaterTexture", width, ("Caustics", 1));
        var before = _textureCalls;
        AssertUnavailable("assets.textures", () => Assets.OverrideWaterTexture(WaterTextureSlot.Caustics, [1]));
        Assert.Equal(before, _textureCalls);
    }

    [Fact]
    public void Water_rejects_missing_or_unknown_parts_before_registration()
    {
        UseTable(ModSide.Client, resources: true, content: true);
        var before = _textureCalls;
        foreach (int i in new[] { -1, 0, 10, 257 })
            Assert.Throws<ArgumentOutOfRangeException>(() => Assets.OverrideWaterTexture((WaterTextureSlot)i, [1]));
        Assert.Throws<ArgumentNullException>(() => Assets.OverrideWaterTexture(WaterTextureSlot.Caustics, null!));
        Assert.Equal(before, _textureCalls);
    }

    [Fact]
    public void Textures_are_unavailable_on_a_client_whose_content_hooks_are_off_and_the_call_says_the_same()
    {
        UseTable(ModSide.Client, resources: true, content: false, why: "symbol assets/ReadContent: 0 matches");
        var row = Capabilities.Get("assets.textures");
        Assert.Equal(CapabilityState.Unavailable, row.State);
        Assert.Equal(CapabilityReason.Faulted, row.Reason);
        Assert.Contains("content hooks", row.ReasonText);
        Assert.Contains("ReadContent", row.ReasonText);  // kiln.assets' own reason
        Assert.False(Capabilities.Is("assets.content"));
        AssertUnavailable("assets.textures", OverrideTexture);
        AssertUnavailable("assets.textures", () => Assets.OverrideWaterTexture(WaterTextureSlot.FlowMask, [1]));
    }

    [Fact]
    public void Textures_are_unavailable_when_the_resource_hooks_are_off()
    {
        UseTable(ModSide.Client, resources: false, content: false, why: "the \"resource\" service was not found");  // a reason that breaks the JSON
        Assert.False(Capabilities.Is("assets.textures"));
        Assert.False(Capabilities.Is("assets.resources"));
        AssertUnavailable("assets.textures", OverrideTexture);
    }

    [Fact]
    public void Textures_are_available_on_a_client_with_both_hooks_and_then_the_call_works()
    {
        UseTable(ModSide.Client, resources: true, content: true);
        Assert.True(Capabilities.Is("assets.textures"), Capabilities.Why("assets.textures"));
        OverrideTexture();
    }

    [Fact]
    public void Textures_are_the_client_s_on_a_server_whatever_the_hooks()
    {
        UseTable(ModSide.Server, resources: true, content: true);
        Assert.Equal(CapabilityReason.WrongSide, Capabilities.Get("assets.textures").Reason);
        AssertUnavailable("assets.textures", OverrideTexture);
        AssertUnavailable("assets.textures", () => Assets.OverrideWaterTexture(WaterTextureSlot.WaveNormal, [1]));
    }
}

/// <summary>Which rows a service's start lowers (ServiceCaps.Lower): only the core's own claim, a feature sigdb resolved.</summary>
public sealed class FeatureLoweringTests
{
    private static Capability Row(CapabilityState state, string source, CapabilityReason reason = CapabilityReason.None) =>
        new("gameplay.craft", state, reason, "", source);

    [Fact]
    public void A_feature_sigdb_resolved_is_lowered_while_its_service_is_missing()
    {
        Assert.True(ServiceCaps.LowersRow(Row(CapabilityState.Available, "sigdb")));
    }

    [Fact]
    public void A_row_someone_else_claims_or_no_row_is_left_alone()
    {
        // a test kit's backend switching the feature on for a test, a feature with no row (no Kiln core), and a feature
        // that is already off with its own reason
        Assert.False(ServiceCaps.LowersRow(Row(CapabilityState.Available, "backend")));
        Assert.False(ServiceCaps.LowersRow(Row(CapabilityState.Available, "testkit")));
        Assert.False(ServiceCaps.LowersRow(Row(CapabilityState.Unavailable, "", CapabilityReason.Unknown)));
        Assert.False(ServiceCaps.LowersRow(Row(CapabilityState.Unavailable, "sigdb", CapabilityReason.SymbolMissing)));
    }
}
