// SPDX-License-Identifier: MIT
// The kit's wired DualSense (Fakes/UiInput/, since 0.2.0-dev.33.3, kiln#271): a mod's PadInput.Touchpad and
// PadInput.OnTouchpad through the public harness (KilnHarness.Input.PlugDualSense, Touch, UnplugDualSense, FocusLost,
// WorldChange), as a mod author's test would use them. The samples follow native/services/ui/dualsense.h's Feed.
using Xunit;

namespace Kiln.TestKit.Tests;

[Collection("UiInputFake")]
public sealed class PadTouchKitTests
{
    [Fact]
    public void AModFollowsAWiredDualSensesTouchpad()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var none = kiln.Run(() => PadInput.Touchpad(1));
        Assert.False(none.Available);
        Assert.Contains("no controller", none.Reason);

        kiln.Input.PlugDualSense(1);
        var status = kiln.Run(() => PadInput.Touchpad(1));
        Assert.True(status.Available);
        Assert.Equal((PadBackend.DualSenseUsb, 1), (status.Backend, status.Contacts));

        var got = new List<PadTouch>();
        using var sub = kiln.Run(() => PadInput.OnTouchpad(got.Add));
        Assert.True(kiln.Input.Touch(1, clicked: false, x: 0.25f));  // a finger down
        Assert.False(kiln.Input.Touch(1, clicked: false, x: 0.25f));  // no change: nothing
        Assert.True(kiln.Input.Touch(1, clicked: true, x: 0.25f));
        Assert.True(kiln.Input.Touch(1, clicked: false, x: 0.75f));
        Assert.True(kiln.Input.Touch(1, clicked: false));  // lifted
        Assert.Equal(4, got.Count);
        Assert.True(got[0].Fingers[0].Active && got[0].Fingers[0].X == 0.25f);
        Assert.True(got[1].ClickDown && got[1].Clicked);
        Assert.True(got[2].ClickUp && got[2].Fingers[0].X == 0.75f);
        Assert.False(got[3].Fingers[0].Active);
        Assert.Equal(1, got[3].Controller);

        // Kiln lets go at a focus loss; the press held through it counts only once released
        got.Clear();
        kiln.Input.Touch(1, clicked: true, x: 0.5f);
        kiln.Input.FocusLost();
        Assert.True(got[^1].Reset && got[^1].ClickUp && !got[^1].Clicked);
        kiln.Input.Touch(1, clicked: true, x: 0.6f);
        Assert.False(got[^1].Clicked);  // still the held press: up
        kiln.Input.Touch(1, clicked: false, x: 0.6f);
        kiln.Input.Touch(1, clicked: true, x: 0.6f);
        Assert.True(got[^1].ClickDown);
        kiln.Input.WorldChange();
        Assert.True(got[^1].Reset);

        // unplugged: Kiln's release (nothing held now), then the slot says so
        kiln.Input.Touch(1, clicked: false, x: 0.1f);
        got.Clear();
        kiln.Input.UnplugDualSense(1);
        Assert.Single(got);
        Assert.True(got[0].Reset && !got[0].Fingers[0].Active);
        Assert.Contains("unplugged", kiln.Run(() => PadInput.Touchpad(1)).Reason);
        Assert.Throws<InvalidOperationException>(() => kiln.Input.Touch(1, true));

        // the kit has no motors; an XInput slot is XInput's
        Assert.False(PadRumble.Available);
        Assert.Equal(PadBackend.None, PadRumble.State(1).Backend);
        kiln.Input.SetPad(0, PadButtons.A);
        Assert.Equal(PadBackend.XInput, kiln.Run(() => PadInput.Touchpad(0)).Backend);
        Assert.Throws<InvalidOperationException>(() => kiln.Input.PlugDualSense(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => kiln.Input.Touch(2, false, 1.5f));
    }

    [Fact]
    public void WorldChangeInsideAHandlerReleasesBeforeTheNextInput()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        kiln.Input.PlugDualSense();
        var got = new List<PadTouch>();
        using var first = kiln.Run(() => PadInput.OnTouchpad(t => { if (t.ClickDown) kiln.Input.WorldChange(); }));
        using var second = kiln.Run(() => PadInput.OnTouchpad(got.Add));
        kiln.Input.Touch(0, true);
        Assert.Collection(got, t => Assert.True(t.ClickDown), t => Assert.True(t.Reset && t.ClickUp));
    }

    [Fact]
    public void ARepeatedPlugKeepsThePressAndXInputReleasesIt()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var got = new List<PadTouch>();
        using var sub = kiln.Run(() => PadInput.OnTouchpad(got.Add));
        kiln.Input.PlugDualSense();
        kiln.Input.Touch(0, true);
        kiln.Input.PlugDualSense();
        Assert.False(kiln.Input.Touch(0, true));
        kiln.Input.SetPad(0, PadButtons.A);
        Assert.Equal(PadBackend.XInput, kiln.Run(() => PadInput.Touchpad(0)).Backend);
        Assert.True(got[^1].Reset && got[^1].ClickUp);
        Assert.Throws<InvalidOperationException>(() => kiln.Input.Touch(0, true));
    }

    [Fact]
    public unsafe void TheFakeRumbleWriterPreservesTheCallersSizeAndPartialTail()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var table = (byte*)KitBackend.Instance.Service("kiln.ui.input", 1);
        Assert.True(table != null && *(uint*)table >= 96);
        // KilnServiceHeader followed by five input and three effect functions, then rumble_state.
        var state = *(delegate* unmanaged[Cdecl]<uint, uint*, int>*)(table + 8 + 8 * sizeof(nint));
        uint* record = stackalloc uint[12];
        for (uint size = 32; size <= 48; ++size)
        {
            new Span<uint>(record, 12).Fill(0xFEEDBEEFu);
            record[0] = size;
            Assert.Equal(FakeTables.Unavailable, state(2, record));
            Assert.Equal(size, record[0]);
            Assert.Equal(2u, record[1]);
            Assert.Equal(uint.MaxValue, record[5]);
            Assert.Equal(size < 40 ? 0xFEEDBEEFu : 0u, record[8]);
            Assert.Equal(record[8], record[9]);
            Assert.Equal(0xFEEDBEEFu, record[10]);
        }
    }

    [Fact]
    public void TouchCapabilityFollowsAllWiredSlotsIncludingXInputDisplacement()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        Assert.False(kiln.Capabilities.Is(PadInput.TouchpadCapability));
        kiln.Input.PlugDualSense(1);
        Assert.True(kiln.Capabilities.Is(PadInput.TouchpadCapability));
        Assert.False(kiln.Capabilities.Is(PadRumble.UsbCapability));
        kiln.Input.PlugDualSense(3);
        kiln.Input.UnplugDualSense(1);
        Assert.True(kiln.Capabilities.Is(PadInput.TouchpadCapability));
        kiln.Input.SetPad(3, PadButtons.A);
        Assert.False(kiln.Capabilities.Is(PadInput.TouchpadCapability));
    }

    [Fact]
    public void WithTheTouchRowOffNothingComes()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        kiln.Input.PlugDualSense(0);
        var got = new List<PadTouch>();
        using var sub = kiln.Run(() => PadInput.OnTouchpad(got.Add));
        kiln.Capabilities.Override(UiInputFake.TouchRow, false);
        try
        {
            Assert.False(kiln.Run(() => PadInput.Touchpad(0)).Available);
            kiln.Input.Touch(0, clicked: true);
            Assert.Empty(got);  // kiln.ui.input answers UNAVAILABLE: the subscription stays, nothing is handed over
        }
        finally { kiln.Capabilities.ClearOverride(UiInputFake.TouchRow); }
        kiln.Input.Touch(0, clicked: false);
        Assert.Single(got);  // the change after the row came back (the one while it was off was never read)
    }
}
