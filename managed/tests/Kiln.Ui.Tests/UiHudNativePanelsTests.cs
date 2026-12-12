// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;
using static Kiln.UiHudNativePanels;
using PanelHost = Kiln.UiHudNativePanels.Host;

namespace Kiln.NativePanelTests;

[Collection(UiSerial.Name)]
public sealed unsafe class UiHudNativePanelsTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly bool _ready = UiEngine.HudReady;
    private readonly Owners* _owners = (Owners*)NativeMemory.AllocZeroed((nuint)sizeof(Owners));
    private readonly PanelHost* _host = (PanelHost*)NativeMemory.AllocZeroed((nuint)sizeof(PanelHost));
    private static Provider _provider;
    private static bool _retired;

    public UiHudNativePanelsTests()
    {
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        UiEngine.HudReady = true;
        _provider = default;
        _retired = false;
        _owners->Header = new() { Size = (uint)sizeof(Owners), Version = 2 };
        _owners->Id = &Id;
        _host->Header = new() { Size = (uint)sizeof(PanelHost), Version = 1 };
        _host->Attach = &Attach;
        FakeUiTable.Other["kiln.internal.owners"] = (nint)_owners;
        FakeUiTable.Other["kiln.internal.ui.hudpanels"] = (nint)_host;
    }

    public void Dispose()
    {
        if (_provider.Retire != null)
        {
            _provider.Retire(14);
            _provider.Retire(19);
        }
        _provider = default;
        UiEngine.HudReady = _ready;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        NativeMemory.Free(_host);
        NativeMemory.Free(_owners);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Id(ulong owner, byte* data, nuint capacity, nuint* length)
    {
        if (_retired && owner == 14) return 6;
        var name = "compass"u8;
        if (capacity <= (nuint)name.Length) return 5;
        name.CopyTo(new Span<byte>(data, name.Length));
        *length = (nuint)name.Length;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Attach(Provider* provider)
    {
        _provider = *provider;
        return 0;
    }

    [Fact]
    public void Attach_requires_a_live_matching_host_and_owner_lookup()
    {
        UiEngine.HudReady = false;
        Start();
        Assert.True(_provider.Add == null);
        UiEngine.HudReady = true;
        _host->Header.Size--;
        Start();
        Assert.True(_provider.Add == null);
        _host->Header.Size++;
        _owners->Header.Version = 1;
        Start();
        Assert.True(_provider.Add == null);
        _owners->Header.Version++;
        Start();
        Assert.True(_provider.Add != null);
        Assert.Equal(1u, _provider.Header.Version);
        Assert.Equal(48u, _provider.Header.Size);
        Assert.Equal(64, sizeof(Options));
        Assert.Equal(40, sizeof(Layout));
    }
}
