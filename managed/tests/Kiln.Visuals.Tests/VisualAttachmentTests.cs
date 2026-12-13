// SPDX-License-Identifier: MIT
// Creature attachments (since 0.2.0-dev.33, api-geometry): the ABI mirror against kiln_visuals.h; CreatureAttachments.List
// over a fake kiln.visuals table (a valid list, a valid empty list, unsupported answers, not a creature, more rows than
// room, an older table); and the hide leases with a scripted check and write: two owners, a conflicting baseline, the game
// showing a hidden attachment, replacement during a hide, a mod's unload, a stale attachment, failed writes.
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
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => inner.Log(owner, level, text);
        public nint Service(string name, uint minVersion) => name == VisualsNative.Service ? table : inner.Service(name, minVersion);
    }

    private static VisualsNative.AttachmentData[] _rows = [];
    private static uint _ok = 1, _reason, _calls;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeList(uint creature, VisualsNative.AttachmentData* rows, uint capacity, VisualsNative.AttachmentList* list)
    {
        _calls++;
        if (list == null || list->Size < sizeof(VisualsNative.AttachmentList)) return VisualsNative.ErrInvalidArgument;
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
        (_rows, _ok, _reason, _calls) = ([], 1, 0, 0);
        AttachmentLeases.ResetForTests();
    }

    public void Dispose()
    {
        AttachmentLeases.ResetForTests();
        Backend.Current = _previous;
        VisualsNative.Reset();
        NativeMemory.Free(_table);
    }

    private static VisualsNative.AttachmentData Row(uint child, uint inc, string point, string template, uint flags = VisualsNative.AttachHasHide | VisualsNative.AttachRigid)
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
        Assert.Contains("sizeof(KilnVisualsApi) == 104", header);
        Assert.Contains("sizeof(KilnVisualsAttachment) == 232", header);
        Assert.Contains("sizeof(KilnVisualsAttachmentList) == 24", header);
        Assert.Contains("sizeof(KilnVisualsAttachmentState) == 16", header);
        Assert.Equal(232, sizeof(VisualsNative.AttachmentData));
        Assert.Equal(24, sizeof(VisualsNative.AttachmentList));
        Assert.Equal(16, sizeof(VisualsNative.AttachmentState));
        Assert.Equal(104, sizeof(VisualsNative.TableAttach));
        Assert.Equal(88, (int)Marshal.OffsetOf<VisualsNative.TableAttach>(nameof(VisualsNative.TableAttach.CreatureAttachments)));
        Assert.Equal(96, (int)Marshal.OffsetOf<VisualsNative.TableAttach>(nameof(VisualsNative.TableAttach.AttachmentCheck)));
        Assert.Equal(32, (int)Marshal.OffsetOf<VisualsNative.AttachmentData>(nameof(VisualsNative.AttachmentData.Session)));

        static uint Value(string text, string name)
        {
            var m = Regex.Match(text, $@"\b{Regex.Escape(name)}\s*=\s*(?:1u\s*<<\s*(\d+)|(\d+))");
            Assert.True(m.Success, $"missing {name}");
            return m.Groups[1].Success ? 1u << int.Parse(m.Groups[1].Value) : uint.Parse(m.Groups[2].Value);
        }
        Assert.Equal(VisualsNative.AttachHasHide, Value(header, "KILN_VISUALS_ATTACH_HAS_HIDE"));
        Assert.Equal(VisualsNative.AttachHidden, Value(header, "KILN_VISUALS_ATTACH_HIDDEN"));
        Assert.Equal(VisualsNative.AttachRigid, Value(header, "KILN_VISUALS_ATTACH_RIGID"));
        Assert.Equal(VisualsNative.AttachRigidUnknown, Value(header, "KILN_VISUALS_ATTACH_RIGID_UNKNOWN"));
        Assert.Equal(VisualsNative.AttachServerSlot, Value(header, "KILN_VISUALS_ATTACH_SERVER_SLOT"));
        Assert.Equal(VisualsNative.AttachNoWorld, Value(header, "KILN_VISUALS_ATTACH_NO_WORLD"));
        Assert.Equal(VisualsNative.AttachIncarnation, Value(header, "KILN_VISUALS_ATTACH_INCARNATION"));
        Assert.Equal(VisualsNative.AttachLayout, Value(header, "KILN_VISUALS_ATTACH_LAYOUT"));
        Assert.Equal(VisualsNative.AttachServices, Value(header, "KILN_VISUALS_ATTACH_SERVICES"));
        Assert.Equal(VisualsNative.AttachNotFound, Value(header, "KILN_VISUALS_ATTACH_NOT_FOUND"));
        Assert.Equal(VisualsNative.AttachNotACreature, Value(header, "KILN_VISUALS_ATTACH_NOT_A_CREATURE"));
        Assert.Equal(VisualsNative.AttachStale, Value(header, "KILN_VISUALS_ATTACH_STALE"));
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
        Assert.Equal(new EntityId(6002), list[1].Child);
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
        _table->V2.V1.Header.Size = 88;  // a 32.x core: no attachment members
        VisualsNative.Reset();
        var off = Assert.Throws<KilnUnavailableException>(() => CreatureAttachments.List(Wolf));
        Assert.Equal(CreatureAttachments.ListCapability, off.Capability);
        Assert.Contains("older", off.Message);
        Assert.Equal(0u, _calls);
    }

    // ---- the lease book ----

    private static readonly AttachmentLeaseBook.Key K = new(6001, 3);

    [Fact]
    public void VisualAttachment_book_hides_once_and_restores_on_the_last_release()
    {
        var book = new AttachmentLeaseBook();
        var a = book.Acquire(Row(6001, 3, "HandR", "Sword"), "mod-a");
        var b = book.Acquire(Row(6001, 3, "HandR", "Sword"), "mod-b");
        Assert.Equal(1, book.Count);
        Assert.Equal(AttachmentLeaseBook.Act.Hide, book.Step(K, same: true, hidden: false));
        Assert.Equal(AttachmentLeaseBook.Act.None, book.Step(K, true, false));  // pending: no second write
        book.Written(K, 1, ok: true, null);
        Assert.Equal(AttachmentLeaseBook.Act.None, book.Step(K, true, true));
        Assert.True(book.Release(a));
        Assert.False(book.Release(a));  // twice: nothing
        Assert.Equal(AttachmentLeaseBook.Act.None, book.Step(K, true, true));  // mod-b still holds it
        Assert.True(book.Release(b));
        Assert.Equal(AttachmentLeaseBook.Act.Show, book.Step(K, true, true));
        book.Written(K, 0, ok: true, null);
        Assert.Equal(0, book.Count);
        Assert.Equal(0, book.LeaseCount);
    }

    [Fact]
    public void VisualAttachment_book_keeps_a_conflicting_baseline()
    {
        // Hidden by the game before the lease: nothing written, nothing restored.
        var book = new AttachmentLeaseBook();
        var a = book.Acquire(Row(6001, 3, "HandR", "Sword"), null);
        Assert.Equal(AttachmentLeaseBook.Act.None, book.Step(K, true, hidden: true));
        book.Release(a);
        Assert.Equal(AttachmentLeaseBook.Act.Forget, book.Step(K, true, true));
        Assert.Equal(0, book.Count);

        // Hidden by the game, then shown by it while leased: Kiln hides it again and restores the game's latest (shown).
        a = book.Acquire(Row(6001, 3, "HandR", "Sword"), null);
        Assert.Equal(AttachmentLeaseBook.Act.None, book.Step(K, true, true));
        Assert.Equal(AttachmentLeaseBook.Act.Hide, book.Step(K, true, false));
        book.Written(K, 1, true, null);
        book.Release(a);
        Assert.Equal(AttachmentLeaseBook.Act.Show, book.Step(K, true, true));

        // Shown by the game after Kiln's hide went out (an interleaved write), then released: hide again, then restore.
        book = new AttachmentLeaseBook();
        a = book.Acquire(Row(6001, 3, "HandR", "Sword"), null);
        Assert.Equal(AttachmentLeaseBook.Act.Hide, book.Step(K, true, false));
        book.Written(K, 1, true, null);
        Assert.Equal(AttachmentLeaseBook.Act.Hide, book.Step(K, true, false));
        book.Written(K, 1, true, null);
        book.Release(a);
        Assert.Equal(AttachmentLeaseBook.Act.Show, book.Step(K, true, true));

        // Released, but the game showed it already: nothing to restore.
        book = new AttachmentLeaseBook();
        a = book.Acquire(Row(6001, 3, "HandR", "Sword"), null);
        book.Step(K, true, false);
        book.Written(K, 1, true, null);
        book.Release(a);
        Assert.Equal(AttachmentLeaseBook.Act.Forget, book.Step(K, true, false));
    }

    [Fact]
    public void VisualAttachment_book_retires_on_replacement_despawn_or_session_without_writing()
    {
        var book = new AttachmentLeaseBook();
        var a = book.Acquire(Row(6001, 3, "HandR", "Sword"), null);
        book.Step(K, true, false);
        book.Written(K, 1, true, null);
        Assert.Equal(AttachmentLeaseBook.Act.Forget, book.Step(K, same: false, hidden: null));  // replaced / despawned / other session
        Assert.False(book.IsHeld(a));
        Assert.False(book.Release(a));
        Assert.Equal(0, book.Count);

        // The same id with another incarnation is another attachment: its lease never touches the first.
        var first = book.Acquire(Row(6001, 3, "HandR", "Sword"), null);
        var second = book.Acquire(Row(6001, 4, "HandR", "Sword"), null);
        Assert.Equal(2, book.Count);
        Assert.Equal(AttachmentLeaseBook.Act.Forget, book.Step(K, false, null));
        Assert.True(book.IsHeld(second));
        Assert.False(book.IsHeld(first));

        // No Hide any more: retired too.
        Assert.Equal(AttachmentLeaseBook.Act.Forget, book.Step(new AttachmentLeaseBook.Key(6001, 4), true, null));
    }

    [Fact]
    public void VisualAttachment_book_releases_an_owner_and_stops_after_failed_writes()
    {
        var book = new AttachmentLeaseBook();
        var owner = new object();
        book.Acquire(Row(6001, 3, "HandR", "Sword"), owner);
        book.Acquire(Row(6001, 3, "HandR", "Sword"), owner);
        var other = book.Acquire(Row(6001, 3, "HandR", "Sword"), "someone else");
        Assert.Equal(2, book.ReleaseOwner(owner));
        Assert.True(book.IsHeld(other));

        for (var i = 0; i < AttachmentLeaseBook.MaxFailures; i++)
        {
            Assert.Equal(AttachmentLeaseBook.Act.Hide, book.Step(K, true, false));
            book.Written(K, 1, ok: false, "Dropped: no server world");
        }
        Assert.Equal(AttachmentLeaseBook.Act.None, book.Step(K, true, false));  // gave up: no write every step
        Assert.True(book.TryGet(K, out _, out var error));
        Assert.Equal("Dropped: no server world", error);
        book.Release(other);
        Assert.Equal(AttachmentLeaseBook.Act.Forget, book.Step(K, true, false));

        // A lease taken while the restoring write is out keeps the attachment hidden.
        var a = book.Acquire(Row(6001, 3, "HandR", "Sword"), null);
        book.Step(K, true, false);
        book.Written(K, 1, true, null);
        book.Release(a);
        Assert.Equal(AttachmentLeaseBook.Act.Show, book.Step(K, true, true));
        var again = book.Acquire(Row(6001, 3, "HandR", "Sword"), null);
        book.Written(K, 0, true, null);
        Assert.Equal(1, book.Count);
        Assert.Equal(AttachmentLeaseBook.Act.Hide, book.Step(K, true, false));
        Assert.True(book.IsHeld(again));
    }

    // ---- Hide() through the runtime ----

    private readonly List<(uint Child, byte Value)> _writes = [];
    private bool _same = true;
    private bool? _hidden = false;

    private void Script()
    {
        AttachmentLeases.Refusal = _ => null;
        AttachmentLeases.Check = _ => (_same, _same ? _hidden : null);
        AttachmentLeases.Write = (child, value) =>
        {
            _writes.Add((child.Value, value));
            _hidden = value == 1;
            return Task.FromResult<(bool, string?)>((true, null));
        };
    }

    private static CreatureAttachment Sword(uint flags = VisualsNative.AttachHasHide | VisualsNative.AttachRigid) =>
        new(Wolf, Row(6001, 3, "HandR", "Sword", flags), "HandR", "Sword");

    private static ModContext Mod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    private static IDisposable HideAs(ModContext? mod, CreatureAttachment a)
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { return a.Hide(); }
        finally { ModContext.CurrentMod = previous; }
    }

    [Fact]
    public void VisualAttachment_hide_writes_in_the_same_step_and_restores_after_dispose()
    {
        Script();
        var lease = Sword().Hide();
        Assert.Equal(new[] { (6001u, (byte)1) }, _writes);
        lease.Dispose();
        lease.Dispose();  // twice: once
        AttachmentLeases.PumpAll();
        Assert.Equal(new[] { (6001u, (byte)1), (6001u, (byte)0) }, _writes);
        Assert.Equal(0, AttachmentLeases.Book.Count);
        AttachmentLeases.PumpAll();
        Assert.Equal(2, _writes.Count);
    }

    [Fact]
    public void VisualAttachment_two_owners_and_an_unload_restore_once()
    {
        Script();
        var a = Mod("mod.a", 201);
        var b = Mod("mod.b", 202);
        var leaseA = HideAs(a, Sword());
        var leaseB = HideAs(b, Sword());
        Assert.Single(_writes);
        a.Retire();  // mod.a unloads: its lease ends, mod.b still holds the attachment
        AttachmentLeases.PumpAll();
        Assert.Single(_writes);
        leaseA.Dispose();  // after its unload: nothing more
        leaseB.Dispose();
        AttachmentLeases.PumpAll();
        Assert.Equal((6001u, (byte)0), _writes[^1]);
        Assert.Equal(2, _writes.Count);

        // An unload alone restores.
        var c = Mod("mod.c", 203);
        HideAs(c, Sword());
        c.Retire();
        AttachmentLeases.PumpAll();
        Assert.Equal(new[] { (6001u, (byte)1), (6001u, (byte)0), (6001u, (byte)1), (6001u, (byte)0) }, _writes);
    }

    [Fact]
    public void VisualAttachment_replacement_during_hide_ends_the_lease_without_a_write()
    {
        Script();
        var lease = Sword().Hide();
        _same = false;  // the creature swapped its weapon: the child (or its incarnation) is gone
        AttachmentLeases.PumpAll();
        lease.Dispose();
        AttachmentLeases.PumpAll();
        Assert.Equal(new[] { (6001u, (byte)1) }, _writes);
        Assert.Equal(0, AttachmentLeases.Book.Count);
        Assert.Throws<InvalidOperationException>(() => Sword().Hide());  // a stale attachment refuses
    }

    [Fact]
    public void VisualAttachment_hide_refuses_without_hide_or_capability()
    {
        Script();
        Assert.Throws<InvalidOperationException>(() => Sword(VisualsNative.AttachRigid).Hide());
        AttachmentLeases.Refusal = _ => "kiln.world took no tracked writes of Hide";
        var off = Assert.Throws<KilnUnavailableException>(() => Sword().Hide());
        Assert.Equal(CreatureAttachments.VisibilityCapability, off.Capability);
        Assert.Empty(_writes);
        Assert.Equal(0, AttachmentLeases.Book.Count);
    }

    [Fact]
    public void VisualAttachment_a_failed_write_is_retried_then_given_up()
    {
        Script();
        var tries = 0;
        AttachmentLeases.Write = (_, _) =>
        {
            tries++;
            return Task.FromResult<(bool, string?)>((false, "Dropped"));
        };
        using var lease = Sword().Hide();
        for (var i = 0; i < 5; i++) AttachmentLeases.PumpAll();
        Assert.Equal(AttachmentLeaseBook.MaxFailures, tries);
        Assert.True(AttachmentLeases.Book.TryGet(K, out _, out var error));
        Assert.Equal("Dropped", error);
    }
}
