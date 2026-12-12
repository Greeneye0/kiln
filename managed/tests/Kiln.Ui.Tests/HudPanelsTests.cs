// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.FakeUi;
using Xunit;

namespace HudPanelsTestSuite;

[Collection(UiSerial.Name)]
public sealed class HudPanelsTests
{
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
