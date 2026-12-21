// SPDX-License-Identifier: MIT
// KeyBinding.Context and ContextValue (Kiln 1.0, "every do has a get"): what KeyBinding.SetContext set, read back from the
// binding itself, per binding, cleared by SetContext(null), unchanged by a refused call and kept after Dispose.
using Kiln.FakeUi;
using Xunit;

namespace Kiln.KeyContextReadTests;

[Collection(UiSerial.Name)]
public sealed class KeyContextReadTests
{
    private static KeyBinding Binding(string id) => new(id, KeyChord.Parse("F8"), null, "Test", "Tests", null);

    [Fact]
    public void SetContext_reads_back_the_selector_instance_and_the_value()
    {
        var map = Binding("t.map");
        var find = Binding("t.find");
        Assert.Null(map.Context);  // never restricted
        Assert.Null(map.ContextValue);

        var mode = new KeyContext();
        map.SetContext(mode, "map");
        find.SetContext(mode, "find");
        Assert.Same(mode, map.Context);
        Assert.Equal("map", map.ContextValue);
        Assert.Same(mode, find.Context);  // each binding reads its own value
        Assert.Equal("find", find.ContextValue);

        mode.Active = "find";  // the selector's active value is not the binding's
        Assert.Equal("map", map.ContextValue);

        var other = new KeyContext();  // another instance is another selector, even with the same value
        map.SetContext(other, "map");
        Assert.Same(other, map.Context);
        Assert.NotSame(mode, map.Context);

        Assert.Throws<ArgumentException>(() => map.SetContext(mode, " "));  // refused: the read keeps what was set
        Assert.Throws<ArgumentNullException>(() => map.SetContext(mode));
        Assert.Same(other, map.Context);
        Assert.Equal("map", map.ContextValue);

        map.SetContext(null);
        Assert.Null(map.Context);
        Assert.Null(map.ContextValue);
        map.SetContext(null, "ignored");  // no selector: the value is not kept either
        Assert.Null(map.ContextValue);

        find.Dispose();  // kept after Dispose
        Assert.Same(mode, find.Context);
        Assert.Equal("find", find.ContextValue);
    }
}
