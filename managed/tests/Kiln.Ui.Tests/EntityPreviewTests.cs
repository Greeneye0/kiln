// SPDX-License-Identifier: MIT
// The character preview's DisplayName (api-appearance G, since 33.x), and the entity preview kept out of the API: a preview of another
// entity (the plan's Ui.CreateCharacterPreview(EntityId, ...) and ui.character_preview.entity) is held with no public surface, because
// the client-world source of another character's appearance and equipment is not proved. The local preview is unchanged.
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

    [Fact]
    public void A_preview_of_another_entity_is_not_in_the_api()
    {
        Assert.Null(typeof(Ui).GetMethod(nameof(Ui.CreateCharacterPreview), [typeof(EntityId), typeof(int), typeof(int)]));
        Assert.Null(typeof(UiCharacterPreview).GetProperty("Subject"));
        Assert.Null(typeof(Ui).GetField("CharacterPreviewEntityCapability"));
    }
}
