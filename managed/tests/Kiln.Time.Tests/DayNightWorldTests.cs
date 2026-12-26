// SPDX-License-Identifier: MIT
// DayStarted/NightStarted compare with the phase seen last: kept from the world before (a host back in the menu, then
// another world), a world that loads at night after one that ended in the day told of a night that never began.
using Kiln;
using Xunit;

namespace Kiln.TimeTests;

public sealed class DayNightWorldTests
{
    [Fact]
    public void The_first_look_in_another_world_tells_of_no_change()
    {
        bool? was = null;
        (ulong, ulong) seen = default;
        Assert.Equal(TimeEvents.Change.None, TimeEvents.Next(ref was, ref seen, (1, 0), isDay: true));   // world A, day
        Assert.Equal(TimeEvents.Change.Night, TimeEvents.Next(ref was, ref seen, (1, 0), isDay: false)); // a real night
        Assert.Equal(TimeEvents.Change.Day, TimeEvents.Next(ref was, ref seen, (1, 0), isDay: true));
        Assert.Equal(TimeEvents.Change.None, TimeEvents.Next(ref was, ref seen, (2, 0), isDay: false));  // world B loads at night
        Assert.Equal(TimeEvents.Change.Day, TimeEvents.Next(ref was, ref seen, (2, 0), isDay: true));
        Assert.Equal(TimeEvents.Change.None, TimeEvents.Next(ref was, ref seen, (0, 7), isDay: false));  // a client of a server
    }
}
