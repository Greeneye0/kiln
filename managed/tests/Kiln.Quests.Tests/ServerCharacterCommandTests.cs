// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.QuestTests;

public sealed class ServerCharacterCommandTests
{
    [Fact]
    public void ResetRequiresAnExplicitAllOrKnownNamedParts()
    {
        Assert.Empty(ServerCharacterCommands.Parts(["all"]));
        Assert.Equal([CharacterPart.ModData, CharacterPart.Inventory],
            ServerCharacterCommands.Parts(["modData", "inventory", "Inventory"]));
        Assert.Throws<CommandException>(() => ServerCharacterCommands.Parts([]));
        Assert.Throws<CommandException>(() => ServerCharacterCommands.Parts(["5"]));
        Assert.Throws<CommandException>(() => ServerCharacterCommands.Parts(["all", "quests"]));
        Assert.Throws<CommandException>(() => ServerCharacterCommands.Parts(["skills,quest"]));
    }

    [Fact]
    public void ResetReplyUsesPendingForConfirmationAndReasonForFailure()
    {
        var key = new CharacterKey(23, Guid.NewGuid());
        Assert.Equal($"ok {key.Text} Scheduled for the next join.", ServerCharacterCommands.ResetReply(key, new(true, true, [])));
        Assert.Equal($"ok {key.Text}", ServerCharacterCommands.ResetReply(key, new(true, false, [])));
        var error = Assert.Throws<CommandException>(() => ServerCharacterCommands.ResetReply(key, new(false, false, [], "Cannot reset.")));
        Assert.Equal("Cannot reset.", error.Message);
    }

    [Fact]
    public void AmbiguousNamesDoNotPickACharacterForAResetOrDelete()
    {
        ServerCharacterInfo first = new(new(23, Guid.NewGuid()), "Hero", "fresh", 1, default, default, 0, 1, false);
        var second = first with { Key = new(23, Guid.NewGuid()), Name = "HERO" };
        Assert.Equal(first.Key, ServerCharacterCommands.Find([first], "hero"));
        Assert.Equal(second.Key, ServerCharacterCommands.Find([first, second], second.Key.Text));
        Assert.Equal(second.Key, ServerCharacterCommands.Find([first, second], second.Key.Id.ToString()));
        Assert.Equal(second.Key, ServerCharacterCommands.Find([first with { Name = second.Key.Text }, second], second.Key.Text));
        Assert.Equal(second.Key, ServerCharacterCommands.Find([first with { Name = second.Key.Id.ToString() }, second], second.Key.Id.ToString()));
        Assert.Throws<CommandException>(() => ServerCharacterCommands.Find([first, second], "Hero"));
        Assert.Throws<CommandException>(() => ServerCharacterCommands.Find([first, second], "Other"));
    }
}
