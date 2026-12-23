// SPDX-License-Identifier: MIT
// "timed" on a creature's state (blocks/*.json and AnimationBlock in C#): the server's clock says where in its clip it is.
using System.Text.Json;
using Xunit;

namespace Kiln.Blocks.Tests;

public class TimedClipTests
{
    [Fact]
    public void Timed_reads_and_writes_back_and_a_state_without_it_writes_none()
    {
        var clip = JsonSerializer.Deserialize<Clip>("""{ "clip": "Buck", "timed": true }""", BlockJson.SharedOptions)!;
        Assert.True(clip.Timed);
        Assert.True((bool?)JsonSerializer.SerializeToNode(clip, BlockJson.SharedOptions)!["timed"]);
        Assert.False(JsonSerializer.SerializeToNode(new Clip("Buck"), BlockJson.SharedOptions)!.AsObject().ContainsKey("timed"));
    }
}
