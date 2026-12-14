// SPDX-License-Identifier: MIT
// Exercise the public read API against a native table with a controllable tail.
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
        public bool IsTickThread => true;
        public bool OnServerWorldThread { get; set; } = true;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => inner.Log(owner, level, text);
        public nint Service(string name, uint minVersion) => name == VisualsNative.Service ? table : inner.Service(name, minVersion);
    }

    private static VisualsNative.AttachmentData[] _rows = [];
    private static uint _ok = 1, _reason, _calls;
    private static bool _shortReply;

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
        _table = (VisualsNative.TableAttach*)NativeMemory.AllocZeroed((nuint)sizeof(VisualsNative.TableAttach));
        _table->V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(VisualsNative.TableAttach), Version = 2 };
        _table->CreatureAttachments = &FakeList;
        Backend.Current = new VisualsBackend(_previous, (nint)_table);
        VisualsNative.Reset();
        _shortReply = false;
        (_rows, _ok, _reason, _calls) = ([], 1, 0, 0);
    }

    public void Dispose()
    {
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

    // ---- ABI ----

    [Fact]
    public void VisualAttachment_mirrors_match_the_header()
    {
        var repo = typeof(VisualAttachmentTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "KilnRepository").Value!;
        var header = File.ReadAllText(Path.Combine(repo, "native", "core", "abi", "services", "kiln_visuals.h"));
        Assert.Contains("offsetof(KilnVisualsApi, creature_attachments) == 88", header);
        Assert.Contains("sizeof(KilnVisualsApi) == 96", header);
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
    public void VisualAttachment_read_only_until_visibility_is_qualified()
    {
        Assert.Null(typeof(CreatureAttachment).GetMethod("Hide"));
        Assert.Null(typeof(CreatureAttachments).GetField("VisibilityCapability"));
    }
}
