// SPDX-License-Identifier: MIT
// Lab probe for server.crowded.
//   csl room    the places for programs, and what each of the lab's settings mods says of its settings
//   csl put <hex>   the game's half of the look, as a save brings it; then as look
//   csl look    how the server has the caller: size, the game's half of the look as bytes, place; and every change of a look it heard of
using System.Text.Json.Nodes;
using Kiln;

namespace CrowdedServerLab;

public sealed class CrowdedServerLabMod : Mod
{
    private const string Me = "crowded-server-lab";
    private readonly JsonArray _changes = [];

    public override void OnLoad()
    {
        Events.On<CharacterLookChangingEvent>(e => _changes.Add(new JsonObject
        {
            ["who"] = e.Character.Value, ["source"] = e.Source.ToString(), ["height"] = e.Look.Shape.Height,
        }));
        Commands.Register("csl", OnCommand, usage: "<room|look|put>", description: "Crowded server lab");
    }

    private void Tell(string kind, JsonObject what) => Log.Info($"{Me}: {kind} {what.ToJsonString()}");

    private void OnCommand(CommandContext ctx) => _ = Run([.. ctx.Args], ctx.Source.Player);

    private async Task Run(string[] args, EntityId player)
    {
        try
        {
            if (args.FirstOrDefault() == "room") Room();
            else if (args.FirstOrDefault() == "look") Look(player);
            else if (args.FirstOrDefault() == "put") await Put(player, Convert.FromHexString(args[1]));
            else throw new ArgumentException($"unknown: {string.Join(' ', args)}");
            Log.Info($"{Me}: DONE");
        }
        catch (Exception e)
        {
            Log.Info($"{Me}: FAILED {e.GetType().Name}: {e.Message}");
        }
    }

    private void Room()
    {
        var b = World.GetProgramBudget();
        Tell("ROOM", new() { ["ok"] = b.Ok, ["reason"] = b.Reason, ["kiln"] = Say(b.KilnSlots), ["game"] = Say(b.EngineSlots) });
    }

    private static JsonObject Say(CapacityInfo c) => new() { ["text"] = c.ToString() };

    /// <summary>The game's half of a look as a player's save brings it: a bot that comes back has none.</summary>
    private async Task Put(EntityId player, byte[] setup)
    {
        for (var i = 0; i + 4 <= setup.Length; i += 4)
            if (!World.WriteRaw(player, "CharacterSetup", i, BitConverter.ToUInt32(setup, i))) throw new InvalidOperationException($"CharacterSetup +{i} was not written");
        for (var i = 0; i < 120; i++) await Context.Scheduler.NextTick();
        Look(player);
    }

    private void Look(EntityId player)
    {
        if (player.IsNone) throw new InvalidOperationException("no player asked");
        var look = Appearance.Of(player);
        var at = World.Position(player);
        var legs = look?.Shape.Proportions?.Legs;
        Tell("LOOK", new()
        {
            ["setup"] = World.ReadBytes(player, "CharacterSetup") is { } raw ? Convert.ToHexString(raw) : null,
            ["entity"] = player.Value, ["height"] = look?.Shape.Height, ["normal"] = look?.Shape.IsNormal, ["legs"] = legs?.Length, ["arms"] = look?.Shape.Proportions?.Arms?.Length,
            ["at"] = at is { } p ? new JsonArray(Math.Round(p.X, 3), Math.Round(p.Y, 3), Math.Round(p.Z, 3)) : null,
            ["changes"] = _changes.DeepClone(),
        });
    }
}
