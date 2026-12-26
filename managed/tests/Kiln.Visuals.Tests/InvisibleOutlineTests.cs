// SPDX-License-Identifier: MIT
using Kiln;
using Xunit;

namespace InvisibleOutlineSuite;

public sealed class InvisibleOutlineTests
{
    [Fact]
    public void Top_tracks_status_stack_replacement_clear_and_leave()
    {
        var player = new EntityId(77);
        Assert.Null(InvisibleOutlines.Top(player));
        InvisibleOutlines.Set(player, null, 3, Color.Cyan);
        InvisibleOutlines.Set(player, null, 4, Color.Red);
        Assert.Equal(Color.Red, InvisibleOutlines.Top(player));
        InvisibleOutlines.Set(player, null, 3, Color.White);
        Assert.Equal(Color.White, InvisibleOutlines.Top(player));
        Assert.True(InvisibleOutlines.Set(player, null, 3, null));
        Assert.False(InvisibleOutlines.Set(player, null, 3, null));
        Assert.Equal(Color.Red, InvisibleOutlines.Top(player));
        InvisibleOutlines.Purge(player);
        Assert.Null(InvisibleOutlines.Top(player));
    }

    [Fact]
    public void The_wire_identifies_the_recipient_and_retains_strength()
    {
        var player = new EntityId(12);
        var tint = new Color(2, 3, 4, 99);
        var bytes = InvisibleOutlines.Encode(player, tint);
        Assert.True(InvisibleOutlines.Decode(bytes, out var target, out var color));
        Assert.Equal(player, target);
        Assert.Equal(tint, color);
        Assert.False(InvisibleOutlines.Decode(bytes.AsSpan(1), out _, out _));
        Assert.False(InvisibleOutlines.Decode(new byte[8], out _, out _));
        Assert.True(InvisibleOutlines.Decode(InvisibleOutlines.Encode(player, default), out _, out var off));
        Assert.Equal(0, off.A);
    }
}
