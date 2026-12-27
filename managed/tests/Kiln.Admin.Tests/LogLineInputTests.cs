// SPDX-License-Identifier: MIT
// Text the admin pages send that ends up in kiln.log is one line: the update ops' label and creature_set's value. The
// native log keeps a line break as it is, so a value with one would write a line of its own (one that looks like Kiln's).
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Admin.Tests;

public sealed class LogLineInputTests
{
    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Theory]
    [InlineData("{\"label\":\"ok\\nkiln: forged\"}", "label must be one line")]
    [InlineData("{\"label\":\"tab\\there\"}", "label must be one line")]
    [InlineData("{\"label\":5}", "label must be text")]
    public void An_update_label_that_is_not_one_line_of_text_is_refused(string json, string error) =>
        Assert.Contains(error, Assert.Throws<AdminError>(() => Ops.UpdateLabel(Obj(json))).Message);

    [Fact]
    public void An_update_label_is_trimmed_and_may_be_left_out()
    {
        Assert.Equal("removed on the launcher's Mods page", Ops.UpdateLabel(Obj("{\"label\":\" removed on the launcher's Mods page \"}")));
        Assert.Null(Ops.UpdateLabel(Obj("{}")));
        Assert.Contains("longer than", Assert.Throws<AdminError>(() => Ops.UpdateLabel(Obj($"{{\"label\":\"{new string('x', 201)}\"}}"))).Message);
    }

    [Fact]
    public void A_creature_value_must_be_one_line()
    {
        Assert.Contains("one line", Assert.Throws<AdminError>(() => Ops.CreatureValue(JsonValue.Create("no\nkiln: forged"))).Message);
        Assert.Equal("on", Ops.CreatureValue(JsonValue.Create("on")));
        Assert.Equal("12", Ops.CreatureValue(JsonValue.Create(12)));
        Assert.Contains("value required", Assert.Throws<AdminError>(() => Ops.CreatureValue(null)).Message);
    }
}
