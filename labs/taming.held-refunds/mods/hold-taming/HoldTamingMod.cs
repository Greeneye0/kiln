// Lab probe: a refund that Kiln holds while its owner is away, across a server restart.
// A bot runs: hold who | hold begin (tames the nearest dog) | hold feed (pays the first of two meals) | hold take (takes all
// the meat it has) | hold mark. Lines: "hold-taming: DEFINED|WHO|BEGUN|FED|TOOK|MARK|FAILED_ATTEMPT|RETURNED|FORFEITED {json}".
using System.Text.Json.Nodes;
using Kiln;

namespace HoldTaming;

public sealed class HoldTamingMod : Mod
{
    private const string Def = "hold-taming:dog", Meat = "Food_T1_raw_bad_meat_LeanMeat";
    private const string Json = """
        { "id": "hold-taming:dog", "creatures": ["game:animal_wildlife_dog_*"],
          "steps": [ { "kind": "feed", "item": "game:food_t1_raw_bad_meat_leanmeat", "count": 1 },
                     { "kind": "feed", "item": "game:food_t1_raw_bad_meat_leanmeat", "count": 1 } ],
          "rangeMeters": 8, "inactivitySeconds": 300, "maxAttemptSeconds": 3600, "refund": "refundOnFail", "holdRefundsSeconds": 7200 }
        """;

    private readonly Dictionary<PlayerRef, TameAttemptId> _attempts = [];
    private bool _defined;

    private void Say(string kind, JsonObject data) => Log.Info($"hold-taming: {kind} {data.ToJsonString()}");

    // why it did not happen, only when it did not
    private static JsonObject Note(JsonObject note, bool ok, string? why)
    {
        if (!ok) note["why"] = why;
        return note;
    }

    public override void OnLoad()
    {
        Context.Tick.Pre += (in TickInfo t) =>
        {
            if (_defined || t.Step % 25 != 0 || !Items.Available || Items.All.Count == 0 || !Taming.Available) return;
            _defined = true;
            foreach (var r in Taming.DefineJson(Json)) Say("DEFINED", Note(new JsonObject { ["ok"] = r.Ok }, r.Ok, r.Reason));
        };
        Events.On<TamingFailedEvent>(e => Say("FAILED_ATTEMPT", new JsonObject
        {
            ["character"] = e.After.Owner.CharacterId.ToString(), ["cause"] = e.Cause,
            ["held"] = new JsonArray([.. e.After.Refunds.Select(r => (JsonNode)r.Held)]),
            ["paid"] = new JsonArray([.. e.After.Spent.Select(r => (JsonNode)r.Taken)]),
        }));
        Events.On<TamingRefundsReturnedEvent>(e => Say("RETURNED", new JsonObject
        {
            ["character"] = e.Owner.CharacterId.ToString(),
            ["refunds"] = new JsonArray([.. e.Refunds.Select(r => (JsonNode)new JsonObject
            {
                ["taken"] = r.Refund?.Taken, ["committed"] = r.Refund?.Committed, ["uncertain"] = r.Refund?.Uncertain,
            })]),
        }));
        Events.On<TamingRefundsForfeitedEvent>(e => Say("FORFEITED", new JsonObject
        {
            ["character"] = e.Owner.CharacterId.ToString(), ["cause"] = e.Cause,
        }));
    }

    private static PlayerRef Player(CommandContext c) =>
        c.Source.Player.IsNone ? throw new CommandException("only a player in the world") : PlayerRef.Of(c.Source.Player);

    private static string Name(CommandContext c) => Players.Find(c.Source.Player)?.Name ?? "?";

    [Command("hold who")]
    private void Who(CommandContext c) => Say("WHO", new JsonObject { ["by"] = Name(c), ["character"] = Player(c).CharacterId.ToString() });

    [Command("hold mark")]
    private void Mark(CommandContext c) => Say("MARK", new JsonObject { ["by"] = Name(c) });

    [Command("hold begin")]
    private async Task Begin(CommandContext c)
    {
        var who = Player(c);
        var name = Name(c);
        var at = World.Position(c.Source.Player) ?? throw new CommandException("your position is not known");
        TamingResult? last = null;
        foreach (var e in Creatures.Near(at, 8))
        {
            var r = await Taming.Begin(who, EntityRef.Of(e), Def, TamingRequest.New());
            if (r.Refusal == TamingRefusal.TemplateMismatch) continue;
            last = r;
            if (!r.Ok) continue;  // another player's dog
            _attempts[who] = r.Progress!.Id;
            break;
        }
        Say("BEGUN", Note(new JsonObject { ["by"] = name, ["ok"] = last?.Ok ?? false }, last?.Ok ?? false, last is null ? "no dog within 8 m" : last.Reason));
    }

    [Command("hold feed")]
    private async Task Feed(CommandContext c)
    {
        var who = Player(c);
        var name = Name(c);
        var note = new JsonObject { ["by"] = name, ["ok"] = false, ["paid"] = 0 };
        if (_attempts.TryGetValue(who, out var id))
        {
            var choices = Taming.Choices(who, id);
            if (choices.Ok && choices.Choices.Count > 0)
            {
                var r = await Taming.Advance(who, id, TamingRequest.New(choices.Token), choices.Choices[0].Selection);
                note["ok"] = r.Ok;
                note["paid"] = r.Receipts.Sum(x => x.Taken);
                Note(note, r.Ok, r.Reason);
            }
            else note["why"] = choices.Reason ?? "nothing can pay";
        }
        else note["why"] = "no attempt";
        Say("FED", note);
    }

    [Command("hold take")]
    private async Task Take(CommandContext c)
    {
        var player = c.Source.Player;
        var name = Name(c);
        var meat = new ItemId((Content.Items.Get(Meat) ?? throw new CommandException("no meat item")).Id);
        var have = Items.Read(player)?.Slots.Where(s => !s.IsEmpty && s.Item == meat).Sum(s => s.Count) ?? 0;
        var done = have == 0 ? 0 : (await Items.Take(player, meat, have)).Done;
        Say("TOOK", new JsonObject { ["by"] = name, ["count"] = done });
    }
}
