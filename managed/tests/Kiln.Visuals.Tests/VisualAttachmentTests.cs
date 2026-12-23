// SPDX-License-Identifier: MIT
// Exercise the public read API against a native table with a controllable tail.
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Kiln;
using Xunit;

namespace VisualsTests;

[CollectionDefinition(nameof(VisualAttachmentCollection), DisableParallelization = true)]
public sealed class VisualAttachmentCollection;

[Collection(nameof(VisualAttachmentCollection))]
public sealed unsafe class VisualAttachmentTests : IDisposable
{
    // ---- the fake kiln.visuals table ----

    private sealed class VisualsBackend(IKilnBackend inner, nint table) : IKilnBackend
    {
        public string Version => inner.Version;
        public bool IsTickThread { get; set; } = true;
        public bool OnServerWorldThread { get; set; } = true;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => inner.Log(owner, level, text);
        public nint Service(string name, uint minVersion) => name == VisualsNative.Service ? table : inner.Service(name, minVersion);
    }

    private static VisualsNative.AttachmentData[] _rows = [];
    private static uint _ok = 1, _reason, _calls;
    private static bool _shortReply;
    private static bool _current;
    private static int _currentResult = VisualsNative.Ok;
    private static uint _displayClient;
    private static VisualsNative.AttachmentHide[] _display = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Current(VisualsNative.AttachmentData* row)
    {
        if (_currentResult != VisualsNative.Ok) return _currentResult;
        return _current && row->Child == 6001 && row->Parent == 5000 && row->Incarnation == 1
            ? VisualsNative.Ok : VisualsNative.ErrNotFound;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Hide(ulong owner, uint client, VisualsNative.AttachmentHide* rows, uint count)
    {
        if (owner == 0) return VisualsNative.ErrInvalidArgument;
        _displayClient = client;
        _display = new ReadOnlySpan<VisualsNative.AttachmentHide>(rows, (int)count).ToArray();
        return VisualsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeList(uint creature, VisualsNative.AttachmentData* rows, uint capacity, VisualsNative.AttachmentList* list)
    {
        _calls++;
        if (list == null || list->Size < sizeof(VisualsNative.AttachmentList)) return VisualsNative.ErrInvalidArgument;
        if (_shortReply) list->Size--;
        list->Ok = _ok;
        list->Reason = _reason;
        list->Total = _ok == 1 ? (uint)_rows.Length : 0;
        for (var i = 0; _ok == 1 && i < _rows.Length && i < capacity; i++)
        {
            if (rows[i].Size < sizeof(VisualsNative.AttachmentData)) return VisualsNative.ErrInvalidArgument;
            rows[i] = _rows[i];
            rows[i].Parent = creature;
        }
        return VisualsNative.Ok;
    }

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly VisualsNative.TableAttach* _table;

    public VisualAttachmentTests()
    {
        _table = (VisualsNative.TableAttach*)NativeMemory.AllocZeroed((nuint)sizeof(VisualsNative.TableModels));
        _table->V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(VisualsNative.TableAttach), Version = 2 };
        _table->CreatureAttachments = &FakeList;
        Backend.Current = new VisualsBackend(_previous, (nint)_table);
        VisualsNative.Reset();
        _shortReply = false;
        _currentResult = VisualsNative.Ok;
        (_rows, _ok, _reason, _calls) = ([], 1, 0, 0);
    }

    public void Dispose()
    {
        VisualsRuntime.Reset();
        Backend.Current = _previous;
        VisualsNative.Reset();
        NativeMemory.Free(_table);
    }

    private static VisualsNative.AttachmentData Row(uint child, uint inc, string point, string template, uint flags = VisualsNative.AttachRigid)
    {
        var r = new VisualsNative.AttachmentData
        {
            Size = (uint)sizeof(VisualsNative.AttachmentData), Child = child, Incarnation = inc, ParentIncarnation = 7,
            Slot = 8, Flags = flags, Session = 42,
        };
        var p = Encoding.UTF8.GetBytes(point);
        for (var i = 0; i < p.Length; i++) r.Point[i] = p[i];
        var t = Encoding.UTF8.GetBytes(template);
        for (var i = 0; i < t.Length; i++) r.TemplateName[i] = t[i];
        return r;
    }

    private static readonly EntityRef Wolf = new(new EntityId(5000), 0);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadBox(uint itemId, NativeStr key, VisualsNative.ModelBox* box)
    {
        _calls++;
        if (itemId == 0 && key.ToString() == "Lanterne_été")
        {
            box->Min = new(-4, 2, -1);
            box->Max = new(5, 12, 4);
            return VisualsNative.Ok;
        }
        if (itemId == 0 && key.ToString() == "Props_DesertTemple_Doorframe_02a")
        {
            box->Min = new(-0.25f, 6f, 0.121f);
            box->Max = new(0.25f, 6f, 0.36f);
            return VisualsNative.Ok;
        }
        if (itemId == 8 && key.Len == 0)
        {
            box->Max = Vector3.One;
            return VisualsNative.Ok;
        }
        // Even a table that returns success may supply a malformed box.
        box->Min = new(0, itemId == 1 ? float.NaN : 2, 0);
        box->Max = Vector3.One;
        return itemId != 0 ? VisualsNative.Ok : VisualsNative.ErrNotFound;
    }

    [Fact]
    public void ModelBounds_use_portable_keys_and_reject_stale_or_missing_data()
    {
        var t = (VisualsNative.TableModels*)_table;
        t->ModelBounds = &ReadBox;
        var prop = GameModelRef.Prop("Lanterne_été");
        _table->V2.V1.Header.Size = (uint)sizeof(VisualsNative.TableModels) - 1;
        Assert.False(Visuals.TryGetModelBounds(prop, out _, out _));
        Assert.Equal(0u, _calls);
        _table->V2.V1.Header.Size++;
        Assert.False(Visuals.TryGetModelBounds(default, out _, out _));
        Assert.Equal(0u, _calls);
        Assert.True(Visuals.TryGetModelBounds(prop, out var lo, out var hi));
        Assert.Equal(new Vector3(-4, 2, -1), lo);
        Assert.Equal(new Vector3(5, 12, 4), hi);
        Assert.True(Visuals.TryGetModelBounds(GameModelRef.Item(new ItemId(8)), out lo, out hi));
        Assert.Equal(Vector3.Zero, lo);
        Assert.Equal(Vector3.One, hi);
        foreach (var unavailable in new[] { GameModelRef.Prop("missing"), GameModelRef.Item(new ItemId(1)),
                                            GameModelRef.Item(new ItemId(2)) })
        {
            Assert.False(Visuals.TryGetModelBounds(unavailable, out lo, out hi));
            Assert.Equal(Vector3.Zero, lo);
            Assert.Equal(Vector3.Zero, hi);
        }
        t->ModelBounds = null;
        Assert.False(Visuals.TryGetModelBounds(prop, out _, out _));
        Assert.Equal(5u, _calls);

        // Flat (zero-thickness) authored boxes are valid, while LiveVisual, v1 tables (even padded >= 128),
        // and off-tick calls must fail/throw without invoking native ModelBounds.
        t->ModelBounds = &ReadBox;
        var flat = GameModelRef.Prop("Props_DesertTemple_Doorframe_02a");
        Assert.True(Visuals.TryGetModelBounds(flat, out lo, out hi));
        Assert.Equal(new Vector3(-0.25f, 6f, 0.121f), lo);
        Assert.Equal(new Vector3(0.25f, 6f, 0.36f), hi);
        Assert.Equal(6u, _calls);

        _rows = [Row(6001, 3, "HandR", "Visuals_Sword_01_Grassland01")];
        var live = CreatureAttachments.List(Wolf)[0].Model;
        Assert.Equal(GameModelRefKind.LiveVisual, live.Kind);
        _calls = 0;
        lo = Vector3.One;
        hi = Vector3.One;
        Assert.False(Visuals.TryGetModelBounds(live, out lo, out hi));
        Assert.Equal(Vector3.Zero, lo);
        Assert.Equal(Vector3.Zero, hi);
        Assert.Equal(0u, _calls);

        _table->V2.V1.Header.Version = 1;
        Assert.False(Visuals.TryGetModelBounds(prop, out lo, out hi));
        Assert.Equal(Vector3.Zero, lo);
        Assert.Equal(Vector3.Zero, hi);
        Assert.Equal(0u, _calls);
        _table->V2.V1.Header.Version = 2;

        var backend = (VisualsBackend)Backend.Current;
        backend.IsTickThread = false;
        try
        {
            Assert.Throws<InvalidOperationException>(() => Visuals.TryGetModelBounds(prop, out _, out _));
            Assert.Equal(0u, _calls);
        }
        finally { backend.IsTickThread = true; }
    }

    [Fact]
    public void ModelRef_capability_is_declared_when_visuals_service_is_absent()
    {
        var original = Backend.Current;
        Backend.Current = new VisualsBackend(_previous, 0);
        VisualsNative.Reset();
        try
        {
            VisualsCaps.Off("visuals.model_ref", "absent");
            Assert.True(ServiceCaps.IsServedFeature("visuals.model_ref"));
            Assert.False(Capabilities.Is("visuals.model_ref"));
        }
        finally
        {
            Backend.Current = original;
            VisualsNative.Reset();
        }
    }

    // ---- ABI ----

    [Fact]
    public void VisualAttachment_mirrors_match_the_header()
    {
        var repo = typeof(VisualAttachmentTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "KilnRepository").Value!;
        var header = File.ReadAllText(Path.Combine(repo, "native", "core", "abi", "services", "kiln_visuals.h"));
        Assert.Contains("offsetof(KilnVisualsApi, creature_attachments) == 88", header);
        Assert.Contains("sizeof(KilnVisualsApi) == 160", header);  // body shapes and creature models follow model_bounds
        Assert.Equal(128, sizeof(VisualsNative.TableModels));
        Assert.Equal(120, (int)Marshal.OffsetOf<VisualsNative.TableModels>(nameof(VisualsNative.TableModels.ModelBounds)));
        Assert.Equal(24, sizeof(VisualsNative.ModelBox));
        Assert.Equal(12, (int)Marshal.OffsetOf<VisualsNative.ModelBox>(nameof(VisualsNative.ModelBox.Max)));
        Assert.Equal(120, sizeof(VisualsNative.TableVisibility));
        Assert.Equal(240, sizeof(VisualsNative.AttachmentHide));
        Assert.Equal(112, (int)Marshal.OffsetOf<VisualsNative.TableVisibility>(nameof(VisualsNative.TableVisibility.HideAttachments)));
        Assert.Contains("sizeof(KilnVisualsAttachment) == 232", header);
        Assert.Contains("sizeof(KilnVisualsAttachmentList) == 24", header);
        Assert.Equal(232, sizeof(VisualsNative.AttachmentData));
        Assert.Equal(24, sizeof(VisualsNative.AttachmentList));
        Assert.Equal(96, sizeof(VisualsNative.TableAttach));
        Assert.Equal(88, (int)Marshal.OffsetOf<VisualsNative.TableAttach>(nameof(VisualsNative.TableAttach.CreatureAttachments)));
        Assert.Equal(32, (int)Marshal.OffsetOf<VisualsNative.AttachmentData>(nameof(VisualsNative.AttachmentData.Session)));

        static uint Value(string text, string name)
        {
            var m = Regex.Match(text, $@"\b{Regex.Escape(name)}\s*=\s*(?:1u\s*<<\s*(\d+)|(\d+))");
            Assert.True(m.Success, $"missing {name}");
            return m.Groups[1].Success ? 1u << int.Parse(m.Groups[1].Value) : uint.Parse(m.Groups[2].Value);
        }
        Assert.Equal(VisualsNative.AttachRigid, Value(header, "KILN_VISUALS_ATTACH_RIGID"));
        Assert.Equal(VisualsNative.AttachDynamic, Value(header, "KILN_VISUALS_ATTACH_DYNAMIC"));
        Assert.Equal(VisualsNative.AttachServerSlot, Value(header, "KILN_VISUALS_ATTACH_SERVER_SLOT"));
        Assert.Equal(VisualsNative.AttachNoWorld, Value(header, "KILN_VISUALS_ATTACH_NO_WORLD"));
        Assert.Equal(VisualsNative.AttachIncarnation, Value(header, "KILN_VISUALS_ATTACH_INCARNATION"));
        Assert.Equal(VisualsNative.AttachLayout, Value(header, "KILN_VISUALS_ATTACH_LAYOUT"));
        Assert.Equal(VisualsNative.AttachServices, Value(header, "KILN_VISUALS_ATTACH_SERVICES"));
        Assert.Equal(VisualsNative.AttachNotFound, Value(header, "KILN_VISUALS_ATTACH_NOT_FOUND"));
        Assert.Equal(VisualsNative.AttachNotACreature, Value(header, "KILN_VISUALS_ATTACH_NOT_A_CREATURE"));
        Assert.Equal(VisualsNative.AttachModel, Value(header, "KILN_VISUALS_ATTACH_MODEL"));
    }

    // ---- List ----

    [Fact]
    public void VisualAttachment_list_names_each_child_incarnation_slot_and_model()
    {
        _rows = [Row(6001, 3, "HandR", "Visuals_Sword_01_Grassland01"), Row(6002, 9, "Generic03", "")];
        var list = CreatureAttachments.List(Wolf);
        Assert.Equal(2, list.Count);
        var sword = list[0];
        Assert.Equal(Wolf, sword.Parent);
        Assert.Equal("HandR", sword.Point);
        Assert.Equal("Visuals_Sword_01_Grassland01 on HandR", sword.DisplayName);
        Assert.Equal(sword.DisplayName, sword.ToString());
        Assert.Equal(GameModelRefKind.LiveVisual, sword.Model.Kind);
        Assert.False(sword.Model.IsPortable);
        Assert.Equal(new EntityRef(new EntityId(6001), 3), sword.Model.Instance);
        Assert.Equal(42ul, sword.Model.Session);
        Assert.False(sword.Model.ClientWorld);
        Assert.Equal("attachment 6002 on Generic03", list[1].DisplayName);
        Assert.Equal("Creature attachments", CreatureAttachments.DisplayName);
    }

    [Fact]
    public void VisualAttachment_empty_list_is_valid_and_distinct_from_unsupported()
    {
        Assert.Empty(CreatureAttachments.List(Wolf));
        Assert.True(CreatureAttachments.TryList(Wolf, out var none, out var why));
        Assert.Empty(none);
        Assert.Equal("", why);

        (_ok, _reason) = (0, VisualsNative.AttachNoWorld);
        var off = Assert.Throws<KilnUnavailableException>(() => CreatureAttachments.List(Wolf));
        Assert.Equal(CreatureAttachments.ListCapability, off.Capability);
        Assert.Contains("server world", off.Message);
        Assert.False(CreatureAttachments.TryList(Wolf, out var list, out why));
        Assert.Empty(list);
        Assert.Contains("server world", why);

        foreach (var reason in new[] { VisualsNative.AttachIncarnation, VisualsNative.AttachLayout, VisualsNative.AttachServices, VisualsNative.AttachModel })
        {
            _reason = reason;
            Assert.Equal(CreatureAttachments.ListCapability, Assert.Throws<KilnUnavailableException>(() => CreatureAttachments.List(Wolf)).Capability);
        }
    }

    [Fact]
    public void VisualAttachment_rejects_player_parents_before_dispatch()
    {
        Assert.Throws<ArgumentException>(() => CreatureAttachments.List(new(new(1023), 0)));
        Assert.Equal(0u, _calls);
    }

    [Fact]
    public void VisualAttachment_rejects_a_reserved_child_even_in_a_success_reply()
    {
        _rows = [Row(1023, 1, "HandR", ""), Row(6001, 1, "HandR", "")];
        Assert.False(CreatureAttachments.TryList(Wolf, out var rows, out _));
        Assert.Empty(rows);
    }

    [Fact]
    public void VisualAttachment_refuses_truncated_empty_lists()
    {
        _shortReply = true;
        Assert.False(CreatureAttachments.TryList(Wolf, out _, out _));
    }

    [Fact]
    public void VisualAttachment_refuses_no_creature_a_player_or_a_gone_creature()
    {
        Assert.Throws<ArgumentException>(() => CreatureAttachments.List(EntityRef.None));
        (_ok, _reason) = (0, VisualsNative.AttachNotACreature);
        Assert.Contains("not a creature", Assert.Throws<ArgumentException>(() => CreatureAttachments.List(Wolf)).Message);
        _reason = VisualsNative.AttachNotFound;
        Assert.Throws<ArgumentException>(() => CreatureAttachments.List(Wolf));
        Assert.False(CreatureAttachments.TryList(Wolf, out _, out var why));
        Assert.Contains("not loaded", why);
    }

    [Fact]
    public void VisualAttachment_more_children_than_room_are_all_listed()
    {
        _rows = Enumerable.Range(0, 20).Select(i => Row(7000 + (uint)i, 1, "Generic00", $"Part{i}")).ToArray();
        var list = CreatureAttachments.List(Wolf);
        Assert.Equal(20, list.Count);
        Assert.Equal(2u, _calls);  // 16 rows of room first, then all of them
        Assert.Equal("Part19 on Generic00", list[19].DisplayName);
    }

    [Fact]
    public void VisualAttachment_older_kiln_visuals_is_unavailable_naming_the_row()
    {
        _table->V2.V1.Header.Size = 95;
        Assert.True(VisualsNative.TAttach == null);
        Assert.True(VisualsNative.T2 != null);
        _table->V2.V1.Header.Size = 88;  // a 32.x core: no attachment member
        VisualsNative.Reset();
        var off = Assert.Throws<KilnUnavailableException>(() => CreatureAttachments.List(Wolf));
        Assert.Equal(CreatureAttachments.ListCapability, off.Capability);
        Assert.Contains("older", off.Message);
        Assert.Contains("0.2.0-dev.33.3", off.Message);  // the patch that adds the member, not the dev.33 release a player may run
        Assert.DoesNotMatch(@"dev\.33(?!\.3)", off.Message);
        Assert.Equal(0u, _calls);
    }

    [Fact]
    public void VisualAttachment_rejects_invalid_rows_and_an_old_version_with_padding()
    {
        _table->CreatureAttachments = null;
        Assert.True(VisualsNative.TAttach == null);
        _table->CreatureAttachments = &FakeList;
        _table->V2.V1.Header.Version = 1;
        Assert.False(CreatureAttachments.TryList(Wolf, out _, out _));
        Assert.Equal(0u, _calls);
        _table->V2.V1.Header.Version = 2;
        foreach (var row in new[] { Row(6001, 1, "HandR", "", 0), Row(6001, 0, "HandR", ""), Row(6001, 1, "", "") })
        {
            _rows = [row];
            Assert.False(CreatureAttachments.TryList(Wolf, out _, out _));
        }
        _rows = [Row(6001, 1, "HandR", "")];
        _rows[0].Session = 0;
        Assert.False(CreatureAttachments.TryList(Wolf, out _, out _));
        _reason = VisualsNative.AttachModel;
        _rows = [];
        Assert.False(CreatureAttachments.TryList(Wolf, out _, out _));
    }

    [Fact]
    public void VisualAttachment_menu_host_menu_join_and_other_hosts_do_not_reuse_rows()
    {
        var backend = (VisualsBackend)Backend.Current;
        foreach (var session in new ulong[] { 0, 10, 0, 0, 11, 12 })
        {
            backend.OnServerWorldThread = session != 0;
            _rows = [Row(6001, 1, "HandR", "")];
            _rows[0].Session = session;
            Assert.Equal(session != 0, CreatureAttachments.TryList(Wolf, out var rows, out _));
            if (session != 0) Assert.Equal(session, Assert.Single(rows).Model.Session);
            else Assert.Empty(rows);
        }
        Assert.Equal(3u, _calls);
    }

    [Fact]
    public void VisualAttachment_dynamic_host_composes_snapshots_and_retires_stale_owners()
    {
        var t = (VisualsNative.TableVisibility*)_table;
        t->Attach.V2.V1.Header.Size = (uint)sizeof(VisualsNative.TableVisibility);
        t->CreatureDrawables = &FakeList;
        t->AttachmentCurrent = &Current;
        Assert.True(VisualsNative.TVisibility == null);
        t->HideAttachments = &Hide;
        Assert.True(VisualsNative.TVisibility != null);
        var host = new VisualsRuntimeTests.MockVisualsHost { IsHosting = true, IsClient = true, ClientWorldSession = 7 };
        VisualsRuntime.Reset(host);
        long now = 1;
        ulong owner = 12;
        VisualsRuntime.AttachmentClock = () => now;
        VisualsRuntime.CallerOwnerOverride = () => owner;
        _current = true;
        var row = Row(6001, 1, "HandR", "Animated", VisualsNative.AttachDynamic);
        _rows = [row];
        Assert.Throws<KilnUnavailableException>(() => CreatureAttachments.ListForHiding(Wolf)); // no GUIDs
        row.TemplateGuid[0] = 4;
        row.ModelGuid[0] = 9;
        _rows = [row];
        var hand = Assert.Single(CreatureAttachments.ListForHiding(Wolf));
        Assert.Equal("Animated", hand.TemplateName);
        Assert.False(CreatureAttachments.TryList(Wolf, out _, out _));
        using var first = hand.Hide(TimeSpan.FromSeconds(6));
        owner = 13;
        using var second = hand.Hide(TimeSpan.FromMilliseconds(850));
        VisualsRuntime.ServerPump();
        Assert.Equal(7u, _displayClient);
        Assert.Equal(AttachmentWire.LifetimeMs, Assert.Single(_display).RemainingMs);
        now += 500;
        VisualsRuntime.OnOwnerUnloaded(12);
        VisualsRuntime.ServerPump();
        Assert.Equal(350u, Assert.Single(_display).RemainingMs);
        now += 350;
        VisualsRuntime.ServerPump();
        Assert.Empty(_display);
        using var last = hand.Hide(TimeSpan.FromSeconds(2));
        VisualsRuntime.ServerPump();
        Assert.Single(_display);
        _current = false;
        VisualsRuntime.ServerPump();
        Assert.Empty(_display);
        Assert.Throws<InvalidOperationException>(() => hand.Hide(TimeSpan.FromSeconds(2)));
        _current = true;
        VisualsRuntime.ServerPump();
        Assert.Empty(_display);
        using var another = hand.Hide(TimeSpan.FromSeconds(1));
        VisualsRuntime.ServerPump();
        Assert.Single(_display);
        VisualsRuntime.OnServerStopping();
        Assert.Empty(_display);
    }

    [Fact]
    public void VisualAttachment_only_the_current_ready_server_can_publish_and_disconnect_clears()
    {
        static NetPeer Ready(uint id)
        {
            var peer = (NetPeer)Activator.CreateInstance(typeof(NetPeer), BindingFlags.NonPublic | BindingFlags.Instance,
                null, [id], null)!;
            typeof(NetPeer).GetProperty(nameof(NetPeer.State))!.SetValue(peer, NetPeerState.Ready);
            return peer;
        }
        var t = (VisualsNative.TableVisibility*)_table;
        t->Attach.V2.V1.Header.Size = (uint)sizeof(VisualsNative.TableVisibility);
        t->CreatureDrawables = &FakeList;
        t->AttachmentCurrent = &Current;
        t->HideAttachments = &Hide;
        var host = new VisualsRuntimeTests.MockVisualsHost { IsClient = true, ClientWorldSession = 12 };
        VisualsRuntime.Reset(host);
        _display = [];
        var row = Row(6001, 1, "HandR", "Lantern", VisualsNative.AttachDynamic);
        row.Parent = 5000;
        row.TemplateGuid[0] = 1;
        row.ModelGuid[0] = 2;
        var packet = Assert.Single(AttachmentWire.Encode(1, [new() { Attachment = row, RemainingMs = 125 }], 500));
        var server = Ready(uint.MaxValue);
        var player = Ready(12);
        void Receive(NetPeer sender, NetPeer link, NetDirection direction = NetDirection.ToClient) =>
            VisualsRuntime.ReceiveAttachments(sender, link, direction, AttachmentWire.Snapshot, packet);
        Receive(server, server, NetDirection.ToServer);
        Receive(player, player);
        Receive(Ready(uint.MaxValue), server);
        host.IsHosting = true;
        Receive(server, server);
        Assert.Empty(_display);
        host.IsHosting = false;
        Receive(server, server);
        Assert.Equal(12u, _displayClient);
        Assert.Equal(6001u, Assert.Single(_display).Attachment.Child);
        VisualsRuntime.OnClientDisconnected();
        Assert.Empty(_display);
        host.ClientWorldSession = 13;
        var rejoined = Ready(uint.MaxValue);
        Receive(rejoined, rejoined);
        Assert.Equal(13u, _displayClient);
        Assert.Single(_display);
        host.ClientWorldSession = 14;
        VisualsRuntime.ClientPump();
        Assert.Empty(_display);
    }

    [Fact]
    public void VisualAttachment_older_tables_keep_their_rigid_list_without_exposing_visibility()
    {
        _rows = [Row(6001, 1, "HandR", "Lantern")];
        Assert.Single(CreatureAttachments.List(Wolf));
        var off = Assert.Throws<KilnUnavailableException>(() => CreatureAttachments.ListForHiding(Wolf));
        Assert.Equal(CreatureAttachments.VisibilityCapability, off.Capability);
        Assert.Equal(1u, _calls);
    }

    [Fact]
    public void VisualAttachment_owner_retirement_immediate_clear_world_change_and_unavailability()
    {
        var t = (VisualsNative.TableVisibility*)_table;
        t->Attach.V2.V1.Header.Size = (uint)sizeof(VisualsNative.TableVisibility);
        t->CreatureDrawables = &FakeList;
        t->AttachmentCurrent = &Current;
        t->HideAttachments = &Hide;
        var host = new VisualsRuntimeTests.MockVisualsHost { IsHosting = true, IsClient = true, ClientWorldSession = 7, ServerWorldSession = 1 };
        VisualsRuntime.Reset(host);
        long now = -2000; // negative clock: now + 2000 == 0 must not defeat clearing
        ulong owner = 21;
        VisualsRuntime.AttachmentClock = () => now;
        VisualsRuntime.CallerOwnerOverride = () => owner;
        _current = true;
        var row = Row(6001, 1, "HandR", "Sword", VisualsNative.AttachDynamic);
        row.TemplateGuid[0] = 4;
        row.ModelGuid[0] = 9;
        _rows = [row];
        var hand = Assert.Single(CreatureAttachments.ListForHiding(Wolf));

        // Zero-deadline sentinel regression: now (-2000) + LifetimeMs (2000) == 0 still clears on unload/dispose.
        using (var zeroDeadline = hand.Hide(TimeSpan.FromSeconds(5)))
        {
            VisualsRuntime.ServerPump();
            Assert.Single(_display);
            zeroDeadline.Dispose();
            Assert.Empty(_display); // single active request clears host display immediately
        }

        // Retired owner cannot re-hide, and unloading the last owner clears host display immediately.
        using var owned = hand.Hide(TimeSpan.FromSeconds(5));
        VisualsRuntime.ServerPump();
        Assert.Single(_display);
        VisualsRuntime.OnOwnerUnloaded(21);
        Assert.Empty(_display);
        Assert.Throws<InvalidOperationException>(() => hand.Hide(TimeSpan.FromSeconds(2)));

        // Unavailability vs wrong-thread classification from native AttachmentCurrent.
        owner = 22;
        _currentResult = VisualsNative.ErrUnavailable;
        var unavail = Assert.Throws<KilnUnavailableException>(() => hand.Hide(TimeSpan.FromSeconds(2)));
        Assert.Equal(CreatureAttachments.VisibilityCapability, unavail.Capability);
        _currentResult = VisualsNative.ErrWrongThread;
        Assert.Contains("tick thread", Assert.Throws<InvalidOperationException>(() => hand.Hide(TimeSpan.FromSeconds(2))).Message);
        _currentResult = VisualsNative.Ok;

        // Large clock + TimeSpan.MaxValue must saturate instead of wrapping negative and expiring immediately.
        now = long.MaxValue - 10;
        using (var saturated = hand.Hide(TimeSpan.MaxValue))
        {
            VisualsRuntime.ServerPump();
            Assert.Single(_display);
        }
        Assert.Empty(_display);

        // ClientWorldSession dropping to 0 clears existing host display instead of leaving it armed.
        now = 1000;
        using var active = hand.Hide(TimeSpan.FromSeconds(5));
        VisualsRuntime.ServerPump();
        Assert.Single(_display);
        host.ClientWorldSession = 0;
        VisualsRuntime.ServerPump();
        Assert.Empty(_display);

        // Server world session change purges prior world requests even if Current stays stubbed true.
        host.ClientWorldSession = 8;
        now += AttachmentWire.LifetimeMs;
        VisualsRuntime.ServerPump();
        Assert.Single(_display);
        host.ServerWorldSession = 2;
        VisualsRuntime.ServerPump();
        Assert.Empty(_display);

        // Host stopping hosting while ClientWorldSession has not yet moved clears host display on ClientPump.
        using var hostingEnd = hand.Hide(TimeSpan.FromSeconds(5));
        VisualsRuntime.ServerPump();
        Assert.Single(_display);
        host.IsHosting = false;
        VisualsRuntime.ClientPump();
        Assert.Empty(_display);
    }

    [Fact]
    public void VisualAttachment_sigdb_qualifies_hotfix9_client_build()
    {
        var repo = typeof(VisualAttachmentTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "KilnRepository").Value!;
        var json = File.ReadAllText(Path.Combine(repo, "sigdb", "symbols", "client.d", "visual-attachments.json"));
        Assert.Contains("189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478", json);
        Assert.Contains("27410447", json);
    }
}
