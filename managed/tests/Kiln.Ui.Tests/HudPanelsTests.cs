// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.FakeUi;
using System.Reflection;
using Xunit;

namespace HudPanelsTestSuite;

[Collection(UiSerial.Name)]
public sealed class HudPanelsTests
{
    [Fact]
    public void Native_panel_provider_starts_after_layout_loading_even_without_managed_ui_consumers()
    {
        // Starting the real UI here would install process-wide menu and network hooks. Check the actual
        // bootstrap call sites, as in ModStartNoticeTests. UiHudNativePanelsTests exercises the handshake.
        Assert.Contains(("Kiln.Ui", "Kiln.UiStartup"), ServiceTick.AutoStart);
        var ensure = typeof(UiEngine).GetMethod(nameof(UiEngine.EnsureStarted))!;
        var load = typeof(HudLayouts).GetMethod(nameof(HudLayouts.Load))!;
        var attach = typeof(UiHudNativePanels).GetMethod(nameof(UiHudNativePanels.Start), BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.True(Call(typeof(UiStartup).TypeInitializer!, ensure) >= 0);
        var read = Call(ensure, load);
        Assert.True(read >= 0 && Call(ensure, attach) > read);

        static int Call(MethodBase source, MethodBase target)
        {
            var il = source.GetMethodBody()!.GetILAsByteArray()!;
            for (var i = 0; i + 4 < il.Length; i++)
                if (il[i] == 0x28 && BitConverter.ToInt32(il, i + 1) == target.MetadataToken) return i;
            return -1;
        }
    }

    [Fact]
    public void Snapshots_expose_geometry_without_a_foreign_callback_or_owner_handle()
    {
        var panels = typeof(Hud).GetProperty("Panels");
        Assert.NotNull(panels);
        var snapshot = Assert.Single(panels.PropertyType.GenericTypeArguments);
        Assert.Equal(typeof(UiRect), snapshot.GetProperty("Rect")?.PropertyType);
        Assert.Equal(typeof(string), snapshot.GetProperty("ModId")?.PropertyType);
        Assert.Empty(snapshot.GetConstructors());
        foreach (var property in snapshot.GetProperties())
        {
            Assert.False(property.CanWrite);
            var type = property.PropertyType;
            Assert.True(type.IsValueType || type == typeof(string), property.Name);
        }
    }
}
