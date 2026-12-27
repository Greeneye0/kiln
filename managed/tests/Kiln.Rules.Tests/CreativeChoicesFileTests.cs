// SPDX-License-Identifier: MIT
// creative-choices.json is the server owner's to edit: a book whose "players" is null (or a player's "effects" null) is
// an empty book, not an exception that leaves every later choice failing.
using Xunit;

namespace Kiln.Rules.Tests;

public sealed class CreativeChoicesFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kiln-choices-" + Guid.NewGuid().ToString("N"));
    private string File => Path.Combine(_dir, CreativeChoices.FileName);

    public CreativeChoicesFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private CreativeChoices Choices() => new(() => File, (file, text, _) => System.IO.File.WriteAllText(file, text));

    [Fact]
    public void A_repeated_effect_uses_the_last_setting_and_keeps_the_other_players()
    {
        const string json = """{ "players": { "character/a": { "effects": { "Stamina": true, "stamina": false } }, "character/b": {"effects": {"mana": true}} } }""";
        System.IO.File.WriteAllText(File, json);
        var choices = Choices();
        Assert.False(choices.Get("character/a")!.Effects["STAMINA"]);
        Assert.True(choices.Put("character/a", "A", "stamina", true));
        Assert.True(Choices().Get("character/b")!.Effects["mana"]);
    }

    [Theory]
    [InlineData("""{ "players": null }""")]
    [InlineData("""{ "players": { "character/a": null } }""")]
    [InlineData("""{ "players": { "character/a": { "name": "A", "effects": null } } }""")]
    public void A_book_with_nulls_reads_as_far_as_it_goes_and_takes_new_choices(string json)
    {
        System.IO.File.WriteAllText(File, json);
        var choices = Choices();
        Assert.Null(choices.Get("character/b"));
        Assert.True(choices.Put("character/b", "B", "stamina", false));
        Assert.False(choices.Get("character/b")!.Effects["stamina"]);
        Assert.Null(choices.Problem);
        Assert.False(Choices().Get("character/b")!.Effects["stamina"]);
    }
}
