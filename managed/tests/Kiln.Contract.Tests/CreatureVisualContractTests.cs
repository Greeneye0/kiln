// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class CreatureVisualContractTests : ManagedReflectionTest
{
    private static readonly Guid Wolf = new("3180813f-a50d-47fc-be92-29a2383bd47d");
    private static NativeStr _name;
    private static Guid _template, _model;
    private static ulong _active;
    private static bool _transient;
    private static int _sets;
    private static string _slot = "Chest";
    private static CreatureVisuals.Table* _table;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Find(uint section, NativeStr name, GameDataNative.Entry* entry)
    {
        if (name.ToString() != _template.ToString()) return ContentNative.NotFound;
        entry->Name = _name;
        entry->Flags = GameDataNative.Clone;
        _template.TryWriteBytes(new Span<byte>(entry->Guid, 16));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Get(uint section, uint id, NativeStr path, ContentNative.Value* current, ContentNative.Value* original)
    {
        if (path.ToString() != "ModelResource.model") return ContentNative.NotFound;
        current->Type = (uint)ContentValueType.Guid;
        _model.TryWriteBytes(new Span<byte>(current->Guid, 16));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Json(uint section, uint id, NativeStr path, byte* buffer, nuint cap, nuint* len)
    {
        var text = path.ToString() switch
        {
            "SlotAttachment.attachmentSlot" => $$"""{"value":"{{_slot}}"}""",
            "DoNotSave" when _transient => """{"value":{}}""",
            _ => """{"absent":true}""",
        };
        *len = (nuint)Encoding.UTF8.GetBytes(text, new Span<byte>(buffer, (int)cap));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Probe(ulong owner, uint id, CreatureVisuals.Rig* rig)
    {
        if (owner != 77 || id != 1500) return 1;
        // Chest and HandR are initialized on the live rig. The wolf's graph maps no HandR joint.
        *rig = new() { Entity = id, Generation = 2, World = 12, Graph = Wolf, Slots = (1UL << 9) | (1UL << 10) };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong Set(ulong owner, CreatureVisuals.Rig* rig, Guid* template, uint bit, ulong replace)
    {
        _sets++;
        if (owner != 77 || rig->Entity != 1500 || rig->Generation != 2 || rig->World != 12 || rig->Graph != Wolf ||
            *template != _template || bit != 9 || replace != _active) return 0;
        return _active = 42;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Status(ulong owner, ulong id) =>
        (uint)(owner == 77 && id == _active ? AttachmentStatus.Active : AttachmentStatus.Ended);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Remove(ulong owner, ulong id)
    {
        if (owner != 77 || id != _active) return 0;
        _active = 0;
        return 1;
    }

    private (CreatureVisualHandle Look, EntityRef Body, ContentNative.Utf8 Name) Arrange()
    {
        // Deliberately different from the stable Kiln slot ids.
        EnumType("keen::AttachmentSlot", 1, ("Chest", 9), ("HandR", 10));
        var gd = Alloc<GameDataNative.Table>();
        gd->Header = new() { Version = 1, Size = (uint)sizeof(GameDataNative.Table) };
        gd->Find = &Find;
        gd->Get = &Get;
        gd->GetJson = &Json;
        Serve(GameDataNative.Service, gd, typeof(Content), "_gd");
        Swap(typeof(Content), "_gdTried", false);
        _table = Alloc<CreatureVisuals.Table>();
        *_table = new() { Size = (uint)sizeof(CreatureVisuals.Table), Version = 1, Probe = &Probe,
            Set = &Set, Status = &Status, Remove = &Remove };
        Backend.Tables["kiln.internal.creature_visuals"] = (nint)_table;
        Capabilities.Report("attachments.visuals", CapabilityState.Available, CapabilityReason.None, "test");
        var look = Define(77, "badge", new CreatureVisualBlock { Model = "pack", Point = "Chest" });
        var name = new ContentNative.Utf8(look.GameName);
        _name = name.Str;
        _template = look.Guid;
        _model = look.Model;
        _slot = "Chest";
        _active = 0;
        _sets = 0;
        _transient = true;
        return (look, new EntityRef(new EntityId(1500), 0), name);
    }

    private static CreatureVisualHandle Define(ulong owner, string name, CreatureVisualBlock block) =>
        Assert.IsType<CreatureVisualHandle>(Compiler.Lower(
            new ModBlocks(owner == 77 ? "writer" : "other", owner) { ManifestClients = "mod" }, name, block).Item1);

    [Fact]
    public void A_live_wolf_uses_the_reflected_slot_and_the_mods_own_transient_clone()
    {
        Assert.Equal(48, sizeof(CreatureVisuals.Rig));
        Assert.Equal(40, sizeof(CreatureVisuals.Table));
        var (look, body, name) = Arrange();
        using var _ = name;
        Assert.True(CreatureVisuals.Available);
        Assert.Equal(["Chest"], CreatureVisuals.Points(body));
        Assert.Empty(CreatureVisuals.Points(EntityRef.None));
        Assert.Null(look.Attach(new EntityRef(new EntityId(1), 0)));
        _transient = false;
        Assert.Null(look.Attach(body));
        _transient = true;
        var child = Assert.IsType<CreatureVisualAttachment>(look.Attach(body));
        Assert.Equal(AttachmentStatus.Active, child.Status);
        Assert.Equal("badge", child.DisplayName);
        Assert.True(child.Change(look));
        _model = Guid.Empty;
        Assert.False(child.Change(look));
        Assert.True(child.Remove());
        Assert.False(child.Remove());
        Assert.Equal(AttachmentStatus.Ended, child.Status);
        _table->Size--;
        Assert.False(CreatureVisuals.Available);
    }

    [Fact]
    public void Another_mods_look_or_a_point_this_rig_lacks_never_reaches_the_server()
    {
        var (look, body, name) = Arrange();
        using var _ = name;
        var paw = Define(77, "paw", new CreatureVisualBlock { Model = "pack", Point = "HandR" });
        var cooked = new Dictionary<string, BodyAttachmentPoint>
        {
            ["saddle"] = new(Slot.Chest, Guid.NewGuid(), Guid.NewGuid(), "spine", 5, default),
        };
        var saddle = Define(77, "saddle", new CreatureVisualBlock { Model = "pack", Point = "saddle", BodyPoints = cooked });
        var foreign = Define(78, "badge", new CreatureVisualBlock { Model = "pack", Point = "Chest" });

        Assert.Equal(["Chest"], CreatureVisuals.Points(body)); // HandR is initialized but maps to no joint here
        Assert.Empty(CreatureVisuals.Points(body, cooked)); // cooked for another graph
        // Each look's own clone is served, so only the owner and rig checks can refuse it.
        foreach (var refused in new[] { paw, saddle, foreign })
        {
            using var served = new ContentNative.Utf8(refused.GameName);
            (_name, _template, _model, _slot) = (served.Str, refused.Guid, refused.Model, refused.Slot.ToString());
            Assert.Null(refused.Attach(body));
        }
        Assert.Equal(0, _sets);
        (_name, _template, _model, _slot) = (name.Str, look.Guid, look.Model, "Chest");

        var child = Assert.IsType<CreatureVisualAttachment>(look.Attach(body));
        Assert.False(child.Change(foreign));
        Assert.False(child.Change(paw));
        Assert.False(child.Change(saddle));
        Assert.Throws<ArgumentNullException>(() => child.Change(null!));
        Assert.Equal(1, _sets);
        Assert.Equal(AttachmentStatus.Active, child.Status);
    }
}
