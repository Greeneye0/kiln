// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

// kiln.ui.hudpanels v1. The native service copies only these static Kiln.Ui entry points.
// Keep only transport handles here. Placement, visibility, edits and snapshots live in HudPanels.
internal static unsafe class UiHudNativePanels
{
    private const int Ok = 0, Invalid = 1, Missing = 2, Unavailable = 3, Internal = 7;
    private static readonly Dictionary<ulong, HudPanel> Handles = [];
    private static ulong _last;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Options
    {
        public uint Size, Flags, Anchor;
        public float Width, Height, OffsetX, OffsetY, PivotX, PivotY, MinScale, MaxScale;
        public NativeStr Title;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Layout
    {
        public uint Size, Flags;
        public ulong Frame;
        public float X, Y, Width, Height, Scale;
    }

    // Private kiln-ui.dll handshake (native/services/ui/hud_panels.h).
    [StructLayout(LayoutKind.Sequential)]
    internal struct Provider
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, NativeStr, Options*, ulong*, int> Add;
        public delegate* unmanaged[Cdecl]<ulong, ulong, uint, int> Visible;
        public delegate* unmanaged[Cdecl]<ulong, ulong, UiNative.Frame*, Layout*, int> Read;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> Release;
        public delegate* unmanaged[Cdecl]<ulong, void> Retire;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Host
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<Provider*, int> Attach;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Owners
    {
        public ServiceHeader Header;
        public nint Grant, Grants;
        public delegate* unmanaged[Cdecl]<ulong, byte*, nuint, nuint*, int> Id;
    }

    private static Owners* LookupOwners()
    {
        var owners = (Owners*)Backend.Current.Service("kiln.internal.owners", 2);
        return owners != null && owners->Header.Version >= 2 && owners->Header.Size >= sizeof(Owners) &&
            owners->Id != null ? owners : null;
    }

    internal static void Start()
    {
        // Only a process-lifetime Kiln.Ui can lend a callback table to kiln-ui.dll. Probe the host view
        // directly so an older core or overlay never gets a public capability row for a private service.
        if (!UiEngine.HudReady || typeof(UiHudNativePanels).Assembly.IsCollectible) return;
        try
        {
            var host = (Host*)Backend.Current.Service("kiln.internal.ui.hudpanels", 1);
            if (host == null || host->Header.Version < 1 || host->Header.Size < sizeof(Host) ||
                host->Attach == null || LookupOwners() == null) return;
            var provider = new Provider
            {
                Header = new() { Size = (uint)sizeof(Provider), Version = 1 },
                Add = &Add, Visible = &Visible, Read = &Read, Release = &Release, Retire = &Retire,
            };
            host->Attach(&provider);
        }
        catch (Exception) { } // Optional. A missing bridge must not disable managed UI.
    }

    private static string Decode(NativeStr value)
    {
        if (value.Ptr == null || value.Len is 0 or > 1024) throw new ArgumentException();
        var text = Utf8.GetString(value.Ptr, (int)value.Len);
        return HudLayouts.ValidId(text) ? text : throw new ArgumentException();
    }

    private static HudPanelOptions Convert(Options* o) => new()
    {
        Title = o->Title.Len == 0 ? null : Decode(o->Title),
        Width = o->Width, Height = o->Height,
        Anchor = (HudAnchor)o->Anchor,
        OffsetX = o->OffsetX, OffsetY = o->OffsetY,
        Units = (o->Flags & 1) != 0 ? HudPanelUnits.Canvas1080 : HudPanelUnits.UiPixels,
        Resizable = (o->Flags & 2) == 0,
        PlayHudOnly = (o->Flags & 4) != 0,
        PivotX = (o->Flags & 8) == 0 ? null : o->PivotX,
        PivotY = (o->Flags & 16) == 0 ? null : o->PivotY,
        MinScale = o->MinScale == 0 ? .5f : o->MinScale,
        MaxScale = o->MaxScale == 0 ? 2 : o->MaxScale,
    };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Add(ulong owner, NativeStr id, Options* options, ulong* result)
    {
        try
        {
            if (!UiEngine.HudReady) return Unavailable;
            *result = 0;
            if ((options->Flags & ~31u) != 0) return Invalid;
            var name = Decode(id);
            var owners = LookupOwners();
            if (owners == null) return Unavailable;
            byte* buffer = stackalloc byte[1025];
            nuint length;
            lock (HudPanels.Gate)
            {
                // Recheck under the same lock as Retire. Core erases an owner before calling observers
                // outside its lock. An in-flight registration cannot resurrect a retired generation.
                int rc = owners->Id(owner, buffer, 1025, &length);
                if (rc != Ok) return rc == 5 ? Invalid : rc;
                string modName = Decode(new() { Ptr = buffer, Len = length });
                var key = new HudPanelKey("native:" + modName, name);
                foreach (var (handle, existing) in Handles)
                {
                    if (existing.Key != key) continue;
                    if (existing.NativeOwner != owner) return Invalid;
                    *result = handle;
                    return Ok;
                }
                var settings = Convert(options);
                if (_last == ulong.MaxValue) return Unavailable;
                var panel = HudPanels.RegisterNative(owner, key.Mod, modName, name, settings);
                Handles.Add(++_last, panel);
                *result = _last;
                return Ok;
            }
        }
        catch (ArgumentException) { return Invalid; }
        catch (Exception) { return Internal; }
    }

    private static HudPanel? Find(ulong owner, ulong handle)
    {
        lock (HudPanels.Gate)
            return Handles.TryGetValue(handle, out var panel) && panel.NativeOwner == owner ? panel : null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Visible(ulong owner, ulong handle, uint shown)
    {
        try
        {
            if (Find(owner, handle) is not { } panel) return Missing;
            panel.Visible = shown != 0;
            return Ok;
        }
        catch (Exception) { return Internal; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(ulong owner, ulong handle, UiNative.Frame* f, Layout* output)
    {
        try
        {
            if (!UiEngine.HudReady) return Unavailable;
            if (Find(owner, handle) is not { } panel) return Missing;
            // The native subscriber may precede UiEngine.Frame. Planning uses the real frame, does
            // no drawing and calls no mods. Later subscribers reuse it, regardless of their order.
            if (!HudPanels.TryReadNative(panel, out var rect, out var scale, out var visible, out var arranging,
                    out var frame) || frame != f->Number)
            {
                HudPanels.Plan(new(f->Width, f->Height, f->DpiScale), f->Number,
                    HudPanels.NeedsScreen && Ui.Screens.TryRead(out var screen) && screen.CoversWorld);
                if (!HudPanels.TryReadNative(panel, out rect, out scale, out visible, out arranging, out frame) ||
                    frame != f->Number) return Unavailable;
            }
            *output = new()
            {
                Size = (uint)sizeof(Layout), Flags = (visible ? 1u : 0) | (arranging ? 2u : 0), Frame = frame,
                X = rect.X, Y = rect.Y, Width = rect.Width, Height = rect.Height, Scale = scale,
            };
            return Ok;
        }
        catch (Exception) { return Internal; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Release(ulong owner, ulong handle)
    {
        try
        {
            lock (HudPanels.Gate)
            {
                if (Find(owner, handle) is not { } panel) return Missing;
                Handles.Remove(handle);
                panel.Dispose();
                return Ok;
            }
        }
        catch (Exception) { return Internal; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Retire(ulong owner)
    {
        try
        {
            lock (HudPanels.Gate)
                foreach (var (handle, panel) in Handles)
                    if (panel.NativeOwner == owner)
                    {
                        Handles.Remove(handle);
                        panel.Dispose();
                    }
        }
        catch (Exception) { } // No exception can leave a reverse P/Invoke.
    }
}
