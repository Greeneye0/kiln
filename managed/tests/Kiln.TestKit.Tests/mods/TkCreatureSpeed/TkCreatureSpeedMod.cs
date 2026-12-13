// SPDX-License-Identifier: MIT
using System.Globalization;
using Kiln;

namespace TkCreatureSpeed;

/// <summary>Sets and clears its own creature attack speed values on console commands named after its id
/// (<c>&lt;id&gt;-set &lt;entity&gt; &lt;multiplier&gt;</c>, <c>&lt;id&gt;-clear &lt;entity&gt;</c>, <c>&lt;id&gt;-get &lt;entity&gt;</c>), and clears the
/// creature it set last when it unloads (the modding guide's cleanup).</summary>
public sealed class TkCreatureSpeedMod : Mod
{
    private EntityRef _last;

    public override void OnLoad()
    {
        var id = Context.Info.Id;
        Commands.Register($"{id}-set", ctx =>
        {
            var creature = new EntityRef(new EntityId(uint.Parse(ctx.Args[0], CultureInfo.InvariantCulture)), 0);
            try
            {
                CreatureAttackSpeed.Set(creature, double.Parse(ctx.Args[1], CultureInfo.InvariantCulture));
                _last = creature;
                ctx.Reply("set");
            }
            catch (Exception e) when (e is ArgumentException or KilnUnavailableException or InvalidOperationException)
            {
                ctx.Reply($"refused {e.GetType().Name}");
            }
        });
        Commands.Register($"{id}-clear", ctx =>
        {
            CreatureAttackSpeed.Clear(new EntityRef(new EntityId(uint.Parse(ctx.Args[0], CultureInfo.InvariantCulture)), 0));
            ctx.Reply("cleared");
        });
        Commands.Register($"{id}-get", ctx =>
            ctx.Reply(CreatureAttackSpeed.Get(new EntityRef(new EntityId(uint.Parse(ctx.Args[0], CultureInfo.InvariantCulture)), 0))
                .ToString("R", CultureInfo.InvariantCulture)));
    }

    public override void OnUnload()
    {
        // Kiln drops a mod's values when it unloads; clearing what it set is harmless and reads well
        if (!_last.IsNone && CreatureAttackSpeed.Available) CreatureAttackSpeed.Clear(_last);
    }
}
