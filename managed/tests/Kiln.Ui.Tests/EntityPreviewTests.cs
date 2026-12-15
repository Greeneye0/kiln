// SPDX-License-Identifier: MIT
// Both the original v2 prefix and the optional equipment tail use the same preview lifetime.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;
using Kiln;
using FakeUi = Kiln.FakeUi;

namespace EntityPreviewTestSuite;

[Collection(FakeUi.UiSerial.Name)]
public sealed unsafe class EntityPreviewTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private static PreviewNative.TableV2* _table;
    private static int _created, _released;
    private static PreviewNative.Info _info;
    private static uint _subject;

    public EntityPreviewTests()
    {
        FakeUi.FakeUiTable.Install();
        Backend.Current = new FakeUi.FakeUiTable.Backend();
        _table = (PreviewNative.TableV2*)NativeMemory.AllocZeroed((nuint)sizeof(PreviewNative.EntityTable));
        *_table = new()
        {
            Base = new()
            {
                Header = new() { Size = (uint)sizeof(PreviewNative.TableV2), Version = 2 },
                Create = &Create, Resize = &Resize, GetInfo = &Info, Release = &Release, Image = &Image, GetStatus = &Status,
            },
            SetRotation = &SetRotation,
        };
        FakeUi.FakeUiTable.Other[PreviewNative.Service] = (nint)_table;
        (_created, _released, _subject) = (0, 0, 0);
        _info = new() { Size = (uint)sizeof(PreviewNative.Info), State = (uint)UiCharacterPreviewState.Waiting, Session = 19, Frame = 0 };
        UiNative.ResetForTests(); PreviewNative.ResetForTests();
    }

    public void Dispose()
    {
        Backend.Current = _previous;
        UiNative.ResetForTests(); PreviewNative.ResetForTests();
        FakeUi.FakeUiTable.Other.Remove(PreviewNative.Service);
        FakeUi.FakeUiTable.Free();
        NativeMemory.Free(_table);
        _table = null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Create(ulong owner, uint width, uint height, ulong* h)
    { _created++; _info.Width = width; _info.Height = height; *h = 17; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Resize(ulong h, uint width, uint height) { _info.Width = width; _info.Height = height; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Info(ulong h, PreviewNative.Info* i) { *i = _info; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Release(ulong h) { _released++; _info.State = (uint)UiCharacterPreviewState.Ended; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Image(ulong h, ulong* image) { *image = 91; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(PreviewNative.Status* s) { s->Installed = 1; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetRotation(ulong h, float radians) => 0;

    [Fact]
    public void The_local_preview_is_as_before_and_has_a_display_name()
    {
        using var p = Ui.CreateCharacterPreview(128, 256);
        Assert.Equal(1, _created);
        Assert.Null(p.Subject);
        Assert.Equal("Local character preview", p.DisplayName);
        Assert.Equal(UiCharacterPreviewState.Waiting, p.State);
        Assert.Equal((128, 256), (p.Width, p.Height));
        Assert.Equal(91ul, p.ImageHandle);
        p.Dispose();
        Assert.Equal(1, _released);
        Assert.Equal(UiCharacterPreviewState.Ended, p.State);
        Assert.Equal("Local character preview", p.DisplayName);  // also after disposal
    }

    [Fact]
    public void Without_a_backend_the_display_name_is_still_there()
    {
        FakeUi.FakeUiTable.Other.Remove(PreviewNative.Service);
        UiNative.ResetForTests(); PreviewNative.ResetForTests();
        using var p = Ui.CreateCharacterPreview(32, 32);
        Assert.Equal(0, _created);
        Assert.Equal(UiCharacterPreviewState.Unavailable, p.State);
        Assert.False(string.IsNullOrEmpty(p.DisplayName));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CreateEntity(ulong owner, uint subject, uint width, uint height, ulong* h)
    {
        _subject = subject;
        if (subject == 404) return 2;
        if (subject == 415) return 3;  // KILN_ERR_UNAVAILABLE: static/non-equipped entity
        if (subject == 406) return 6;  // KILN_ERR_REVOKED
        _info.Width = width; _info.Height = height; *h = 33; return 0;
    }

    [Fact]
    public void Short_or_null_entity_tail_does_not_fall_back_to_the_local_character()
    {
        Assert.Equal(72, sizeof(PreviewNative.EntityTable));
        var t = (PreviewNative.EntityTable*)_table;
        t->CreateEntity = &CreateEntity;
        using var p = Ui.CreateEntityPreview(new EntityId(11), 64, 128);
        Assert.Equal(UiCharacterPreviewState.Unavailable, p.State);
        Assert.Equal(0ul, p.ImageHandle);
        Assert.Equal(new EntityId(11), p.Subject);
        UiCaps.Rows.Refresh();
        Assert.False(Capabilities.Is(Ui.CharacterPreviewEntityCapability));
        Assert.Equal(CapabilityReason.ServiceOlder, Capabilities.Get(Ui.CharacterPreviewEntityCapability).Reason);
        _table->Base.Header.Size = (uint)sizeof(PreviewNative.EntityTable);
        _table->Base.Header.Version = 1;
        using var legacy = Ui.CreateEntityPreview(new EntityId(33), 64, 128);
        Assert.Equal(UiCharacterPreviewState.Unavailable, legacy.State);
        Assert.Equal(0u, _subject);
        _table->Base.Header.Version = 2;
        t->CreateEntity = null;
        using var q = Ui.CreateEntityPreview(new EntityId(22), 64, 128);
        Assert.Equal(UiCharacterPreviewState.Unavailable, q.State);
        Assert.Equal(0, _created);
        Assert.Equal(0u, _subject);
        UiCaps.Rows.Refresh();
        Assert.False(Capabilities.Is(Ui.CharacterPreviewEntityCapability));
        Assert.Equal(CapabilityReason.ServiceOlder, Capabilities.Get(Ui.CharacterPreviewEntityCapability).Reason);
    }

    [Fact]
    public void Static_model_refusal_returns_unavailable_and_revoked_owner_throws()
    {
        var t = (PreviewNative.EntityTable*)_table;
        _table->Base.Header.Size = (uint)sizeof(PreviewNative.EntityTable);
        t->CreateEntity = &CreateEntity;

        using var staticNpc = Ui.CreateEntityPreview(new EntityId(415), 128, 256);
        Assert.Equal(UiCharacterPreviewState.Unavailable, staticNpc.State);
        Assert.Equal(new EntityId(415), staticNpc.Subject);
        Assert.Equal("Character preview of entity 415", staticNpc.DisplayName);
        Assert.Equal(0ul, staticNpc.ImageHandle);
        Assert.Contains("unavailable", staticNpc.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("equipped", staticNpc.Detail, StringComparison.OrdinalIgnoreCase);
        staticNpc.Resize(64, 64);
        staticNpc.Rotation = 0.5f;
        Assert.Equal((64, 64), (staticNpc.Width, staticNpc.Height));
        Assert.Equal(0.5f, staticNpc.Rotation);

        Assert.Throws<InvalidOperationException>(() => Ui.CreateEntityPreview(new EntityId(406), 128, 256));
    }

    [Fact]
    public void Entity_is_bound_separately_and_tracks_the_native_lifetime()
    {
        var t = (PreviewNative.EntityTable*)_table;
        _table->Base.Header.Size = (uint)sizeof(PreviewNative.EntityTable);
        t->CreateEntity = &CreateEntity;
        Assert.Throws<ArgumentOutOfRangeException>(() => Ui.CreateEntityPreview(default, 128, 256));
        Assert.Throws<ArgumentOutOfRangeException>(() => Ui.CreateEntityPreview(new EntityId(11), 0, 256));
        Assert.Throws<ArgumentOutOfRangeException>(() => Ui.CreateEntityPreview(new EntityId(11), 128, 4097));
        using var missing = Ui.CreateEntityPreview(new EntityId(404), 128, 256);
        Assert.Equal(UiCharacterPreviewState.Unavailable, missing.State);
        Assert.Contains("unavailable", missing.Detail);
        Assert.Contains("404", missing.Detail);
        using var p = Ui.CreateEntityPreview(new EntityId(22), 128, 256);
        Assert.Equal(22u, _subject);
        Assert.Equal(0, _created);
        Assert.Equal(new EntityId(22), p.Subject);
        Assert.Contains("22", p.DisplayName);
        Assert.Equal((128, 256), (p.Width, p.Height));
        Assert.Equal(UiCharacterPreviewState.Waiting, p.State);
        _info.State = (uint)UiCharacterPreviewState.Ready;
        Assert.Equal(91ul, p.ImageHandle);
        p.Rotation = 1;
        p.Resize(96, 96);
        Assert.Equal((96, 96), (p.Width, p.Height));
        _info.State = (uint)UiCharacterPreviewState.Ended;
        _info.Reason = 3;
        Assert.Equal(UiCharacterPreviewState.Ended, p.State);
        Assert.Equal(3u, p.Reason);
        p.Dispose();
        p.Dispose();
        Assert.Equal(1, _released);
        Assert.Equal(new EntityId(22), p.Subject);
    }

    [Fact]
    public void Method_groups_stay_separate_and_entity_preview_handles_missing_backend()
    {
        var t = (PreviewNative.EntityTable*)_table;
        _table->Base.Header.Size = (uint)sizeof(PreviewNative.EntityTable);
        t->CreateEntity = &CreateEntity;

        var localFactory = Ui.CreateCharacterPreview;
        var entityFactory = Ui.CreateEntityPreview;
        using (var local = localFactory(128, 256))
        {
            Assert.Equal(1, _created);
            Assert.Null(local.Subject);
            Assert.Equal("Local character preview", local.DisplayName);
        }
        using (var entity = entityFactory(new EntityId(77), 128, 256))
        {
            Assert.Equal(1, _created);
            Assert.Equal(77u, _subject);
            Assert.Equal(new EntityId(77), entity.Subject);
            Assert.Equal("Character preview of entity 77", entity.DisplayName);
        }

        FakeUi.FakeUiTable.Other.Remove(PreviewNative.Service);
        UiNative.ResetForTests(); PreviewNative.ResetForTests();
        using var offline = Ui.CreateEntityPreview(new EntityId(88), 64, 64);
        Assert.Equal(UiCharacterPreviewState.Unavailable, offline.State);
        Assert.Equal(new EntityId(88), offline.Subject);
        Assert.Equal("Character preview of entity 88", offline.DisplayName);
    }
}
