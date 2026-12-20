// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>The icon a new item goes out with to players' games (SharedIcons): never the PNG, and always one that a game without any of the files can draw.</summary>
public sealed class SharedIconsTests
{
    private static Guid IdFor(string name) => new(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(name)));

    // "name = base | icon | fallback", an empty part left out; "own name" is an item the players have from its own mod
    private static Dictionary<string, JsonObject> Sent(out SharedIcons icons, params string[] items)
    {
        var all = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        icons = new SharedIcons();
        foreach (var item in items)
        {
            var (name, rest) = (item.Split('=')[0].Trim(), item.Split('=')[1].Split('|').Select(p => p.Trim()).ToArray());
            var own = name.StartsWith("own ", StringComparison.Ordinal);
            if (own) name = name[4..];
            var body = new JsonObject { ["name"] = name, ["base"] = rest[0] };
            if (rest.Length > 1 && rest[1].Length > 0) body["icon"] = rest[1];
            if (rest.Length > 2) body[NewContent.FallbackKey] = rest[2];
            all[name] = body;
            icons.Add(IdFor(name), body, sent: !own);
        }
        return all;
    }

    [Theory]
    // without a file of its own an icon is as written
    [InlineData("a = Twigs", null)]
    [InlineData("a = Twigs | item:Sword", "item:Sword")]
    [InlineData("a = Twigs | 3d1f2a40-5b6c-4d7e-8f90-a1b2c3d4e5f6", "3d1f2a40-5b6c-4d7e-8f90-a1b2c3d4e5f6")]
    // with one, the icon under it, else the base's
    [InlineData("a = Twigs | /m/a.png", null)]
    [InlineData("a = Twigs | /m/a.PNG | item:Sword", "item:Sword")]
    // an icon or a base of another item that is sent: the game item at the end of the line
    [InlineData("a = Twigs | item:b ; b = Twigs | /m/b.png | item:Sword", "item:Sword")]
    [InlineData("a = Twigs | item:B ; b = Logs | /m/b.png", "item:Logs")]
    [InlineData("a = b ; b = Logs | /m/b.png | item:Sword", "item:Sword")]
    [InlineData("a = Twigs | /m/a.png | item:b ; b = c ; c = Logs | /m/c.png", "item:Logs")]
    // an item that isn't sent, as every player has its mod: where it ends if a file draws it there, else on to the game item under it too
    [InlineData("a = Twigs | item:b ; own b = Logs | /m/b.png", "item:b")]
    [InlineData("a = b ; own b = Logs | /m/b.png", null)]
    [InlineData("a = Twigs | item:b ; own b = Logs", "item:Logs")]
    [InlineData("a = b ; own b = Logs | item:Sword", "item:Sword")]
    [InlineData("a = b ; own b = c ; c = Logs | /m/c.png", "item:Logs")]
    [InlineData("a = Twigs | item:b ; own b = Logs | item:a", "item:Twigs")]
    // a loop of icons: the game item under it
    [InlineData("a = Twigs | item:b ; b = Logs | item:a", "item:Twigs")]
    [InlineData("a = Twigs | item:a", "item:Twigs")]
    [InlineData("a = b | item:b ; b = Logs | item:a", "item:Logs")]
    // a loop of bases can't be registered; it ends here too
    [InlineData("a = b ; b = a", null)]
    public void What_goes_out(string items, string? icon)
    {
        var all = Sent(out var icons, items.Split(" ; "));
        var sent = (JsonObject)all["a"].DeepClone();
        icons.Apply(all["a"], sent);
        Assert.Equal(icon, (string?)sent["icon"]);
        Assert.False(sent.ContainsKey(NewContent.FallbackKey));
        Assert.Equal(icon is not null, sent.ContainsKey("icon"));
    }

    [Fact]
    public void An_item_is_found_by_its_guid_and_its_id_too()
    {
        foreach (var key in new[] { IdFor("b").ToString("D"), $"item:{IdFor("b"):D}", $"item:0x{NewContent.IdOf(IdFor("b")):x8}" })
        {
            var all = Sent(out var icons, $"a = Twigs | {key}", "b = Logs | /m/b.png | item:Sword");
            Assert.Equal((key, "item:Sword"), (key, icons.Of(all["a"])));
        }
    }

    [Fact]
    public void A_missing_mods_placeholder_keeps_the_icon_under_the_png()
    {
        var seen = new MissingContent.SeenItem { Name = "gem", DisplayName = "Gem", Mod = "gems" };
        JsonObject Body(string? icon, string? under) => Sent(out _, $"gem = Twigs | {icon} | {under}".TrimEnd(' ', '|'))["gem"];
        Assert.Equal("item:Sword", (string?)MissingContent.Placeholder(IdFor("gem"), seen, Body("/m/gem.png", "item:Sword"))["icon"]);
        Assert.Null(MissingContent.Placeholder(IdFor("gem"), seen, Body("/m/gem.png", null))["icon"]);
        Assert.Equal("item:Axe", (string?)MissingContent.Placeholder(IdFor("gem"), seen, Body("item:Axe", null))["icon"]);
        Assert.Null(MissingContent.Placeholder(IdFor("gem"), seen, Body("/m/gem.png", "item:Sword"))[NewContent.FallbackKey]);
    }
}
