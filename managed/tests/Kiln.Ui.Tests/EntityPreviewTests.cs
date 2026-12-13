// SPDX-License-Identifier: MIT
// Ui.CreateCharacterPreview(EntityId, ...) (api-appearance G, since 0.2.0-dev.33): the local player's own entity is the local-character preview,
// any other entity an Unavailable preview that says why (ui.character_preview.entity is held), and nothing native is created for it.
// The native row: native/services/ui/tests/character_preview_backend_test.cpp (entity_capability_row).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;
using Kiln;
using FakeUi = Kiln.FakeUi;

namespace EntityPreviewTestSuite;

[Collection(FakeUi.UiSerial.Name)]
public sealed unsafe class EntityPreviewTests : IDisposable
{
    private static readonly EntityId Me = new(1234), Villager = new(4321);
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly Func<EntityId?> _local = Ui.LocalPlayer;
    private static PreviewNative.TableV2* _table;
    private static int _created, _released;
    private static PreviewNative.Info _info;

    public EntityPreviewTests()
    {
        FakeUi.FakeUiTable.Install();
        Backend.Current = new FakeUi.FakeUiTable.Backend();
        _table = (PreviewNative.TableV2*)NativeMemory.AllocZeroed((nuint)sizeof(PreviewNative.TableV2));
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
        (_created, _released) = (0, 0);
        _info = new() { Size = (uint)sizeof(PreviewNative.Info), State = (uint)UiCharacterPreviewState.Waiting, Session = 19, Frame = 0 };
        Ui.LocalPlayer = static () => Me;
        UiNative.ResetForTests(); PreviewNative.ResetForTests();
    }

    public void Dispose()
    {
        Ui.LocalPlayer = _local;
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
    public void Another_entity_is_unavailable_and_says_why()
    {
        using var p = Ui.CreateCharacterPreview(Villager, 200, 300);
        Assert.Equal(0, _created);  // nothing native: no stand-in, never the local character in its place
        Assert.Equal(Villager, p.Subject);
        Assert.Equal(UiCharacterPreviewState.Unavailable, p.State);
        Assert.Equal(1u, p.Reason);
        Assert.Contains(Ui.CharacterPreviewEntityCapability, p.Detail);
        Assert.Equal("Character preview of entity 4321", p.DisplayName);
        Assert.Equal(0ul, p.ImageHandle);
        Assert.Equal((200, 300), (p.Width, p.Height));
        p.Resize(64, 64);
        Assert.Equal((64, 64), (p.Width, p.Height));
        p.Dispose();
        Assert.Equal(UiCharacterPreviewState.Ended, p.State);
        Assert.Equal(0, _released);
        Assert.Equal(Villager, p.Subject);
    }

    [Fact]
    public void The_local_players_own_entity_is_the_local_preview()
    {
        using var p = Ui.CreateCharacterPreview(Me, 128, 256);
        Assert.Equal(1, _created);
        Assert.Equal(Me, p.Subject);
        Assert.Equal("Local character preview", p.DisplayName);
        Assert.Equal(UiCharacterPreviewState.Waiting, p.State);
        Assert.Equal((128, 256), (p.Width, p.Height));
        Assert.Equal(91ul, p.ImageHandle);
        p.Dispose();
        Assert.Equal(1, _released);
    }

    [Fact]
    public void The_local_preview_names_its_subject()
    {
        using (var p = Ui.CreateCharacterPreview(32, 32)) Assert.Equal(Me, p.Subject);
        Ui.LocalPlayer = static () => null;  // in the menu, on a server, or a build where Kiln can't tell
        using (var p = Ui.CreateCharacterPreview(32, 32))
        {
            Assert.Equal(EntityId.None, p.Subject);
            Assert.Equal("Local character preview", p.DisplayName);
        }
        // and with no local player known, an entity is never taken for it
        using var other = Ui.CreateCharacterPreview(Me, 32, 32);
        Assert.Equal(UiCharacterPreviewState.Unavailable, other.State);
        Assert.Equal(2, _created);
    }

    [Theory]
    [InlineData(0, 1)] [InlineData(1, 0)] [InlineData(4097, 1)] [InlineData(1, 4097)]
    public void Arguments_are_checked_before_anything_is_made(int w, int h)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Ui.CreateCharacterPreview(Villager, w, h));
        Assert.Throws<ArgumentException>(() => Ui.CreateCharacterPreview(EntityId.None, 8, 8));
        Assert.Equal(0, _created);
    }

    [Fact]
    public void The_entity_capability_is_named()
    {
        Assert.Equal("ui.character_preview.entity", Ui.CharacterPreviewEntityCapability);
        Assert.StartsWith(Ui.CharacterPreviewEntityCapability + " is off", Ui.EntityPreviewOff);
    }
}
