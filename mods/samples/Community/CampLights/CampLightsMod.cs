// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed record CampLamp : IBlock
{
    public string Name { get; init; } = "";
    public int Portions { get; init; }
}

public sealed class CampLightsMod : Mod
{
    private BlockHandle? _lamp;
    private LibraryBinding<int, int> _duration;
    private string? _last;
    private BlockApplyResult? _waiting;
    private ulong _quoted;

    private sealed class LampKind : IBlockKind<CampLamp>
    {
        public BlockPlan Compile(BlockCompileContext context, CampLamp lamp)
        {
            if (string.IsNullOrWhiteSpace(lamp.Name)) throw new BlockError(context.Name, "name", "choose a lantern name");
            var torch = context.Item("light", new ItemBlock
            {
                Name = lamp.Name,
                Tool = new ToolBlock { Harvests = ToolClass.Torch, Durability = 30 },
                Recipe = new RecipeBlock { Needs = { ["Material_T1_Twigs"] = 2 } },
            });
            // The generated key is data. Compilation never looks up or calls Wick.
            return context.PlanQuery("light", [torch], Wick.Api.Duration, lamp.Portions);
        }
    }

    public override void OnLoad()
    {
        try
        {
            var kind = Blocks.RegisterKind(new BlockKindDescriptor
            {
                Id = "camp-lights:lantern", JsonSection = "camp-lights:lanterns",
                SchemaJson = """
                    {"type":"object","properties":{
                      "name":{"type":"string","minLength":1},
                      "portions":{"type":"integer","minimum":1,"maximum":90}},
                      "required":["name","portions"],"additionalProperties":false}
                    """,
                Clients = ClientsLevel.Kiln,
            }, new LampKind());
            if (!kind.Ok) { Log.Warn(kind.Reason); return; }
            _duration = Context.Libraries.Bind(Wick.Api.Duration);
            _lamp = Blocks.Define("camp", new CampLamp { Name = "Camp lantern", Portions = 6 });
            Context.Tick.Pre += Quote;
        }
        catch (KilnUnavailableException error) { Log.Warn($"Camp Lights disabled. {error.Message}"); }
    }

    private void Quote(in TickInfo tick)
    {
        string message;
        try
        {
            var applied = Blocks.Application(_lamp!);
            // A refused replay keeps the generation of the last successful
            // application. Report its reason before skipping unchanged quotes.
            if (!applied.Ok)
            {
                if (_waiting == applied) return;
                _waiting = applied;
                _last = null;
                Log.Info($"Camp Lights {applied.State}: {applied.Reason}");
                return;
            }
            _waiting = null;
            if (_quoted != 0 && _quoted == applied.Generation) return;
            var answer = Blocks.Query(_lamp!, _duration, Context.Libraries.World);
            if (answer.Succeeded) _quoted = applied.Generation;
            message = answer.Succeeded ? $"Camp Lights estimated {answer.Value} seconds for {applied.GameName}" :
                $"Camp Lights {answer.Status}. {answer.Remedy}";
        }
        catch (KilnUnavailableException error) { message = $"Camp Lights unavailable. {error.Message}"; }
        if (message == _last) return;
        _last = message;
        Log.Info(message);
    }
}
