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
            "SlotAttachment.attachmentSlot" => """{"value":"Chest"}""",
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
        *rig = new() { Entity = id, Generation = 2, World = 12, Graph = Wolf, Slots = 1UL << 9 };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong Set(ulong owner, CreatureVisuals.Rig* rig, Guid* template, uint bit, ulong replace)
    {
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

    [Fact]
    public void A_live_wolf_uses_the_reflected_slot_and_the_mods_own_transient_clone()
    {
        Assert.Equal(48, sizeof(CreatureVisuals.Rig));
        Assert.Equal(40, sizeof(CreatureVisuals.Table));
        EnumType("keen::AttachmentSlot", 1, ("Chest", 9)); // deliberately different from the stable Kiln slot id
        var gd = Alloc<GameDataNative.Table>();
        gd->Header = new() { Version = 1, Size = (uint)sizeof(GameDataNative.Table) };
        gd->Find = &Find;
        gd->Get = &Get;
        gd->GetJson = &Json;
        Serve(GameDataNative.Service, gd, typeof(Content), "_gd");
        Swap(typeof(Content), "_gdTried", false);
        var table = Alloc<CreatureVisuals.Table>();
        *table = new() { Size = (uint)sizeof(CreatureVisuals.Table), Version = 1, Probe = &Probe,
            Set = &Set, Status = &Status, Remove = &Remove };
        Backend.Tables["kiln.internal.creature_visuals"] = (nint)table;
        Capabilities.Report("attachments.visuals", CapabilityState.Available, CapabilityReason.None, "test");
        var mod = new ModBlocks("writer", 77) { ManifestClients = "mod" };
        var look = Assert.IsType<CreatureVisualHandle>(Compiler.Lower(mod, "badge",
            new CreatureVisualBlock { Model = "pack", Point = "Chest" }).Item1);
        using var name = new ContentNative.Utf8(look.GameName);
        _name = name.Str;
        _template = look.Guid;
        _model = look.Model;
        _active = 0;
        var body = new EntityRef(new EntityId(1500), 0);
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
        table->Size--;
        Assert.False(CreatureVisuals.Available);
    }
}
