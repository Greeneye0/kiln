// SPDX-License-Identifier: MIT
using Kiln;

namespace ReserveLab;

public sealed class ReserveLabMod : Mod
{
    public override void OnLoad() => Commands.Register("reserve", c =>
    {
        if (!c.Source.IsPlayer) return;
        var who = c.Source.Player;
        var before = Ui.ShieldBars.Get(who);
        Ui.ShieldBars.Set(who, 13);
        var after = Ui.ShieldBars.Get(who);
        Log.Info($"reserve-lab: EXTRA {{\"before\":{before},\"after\":{after}}}");
        Log.Info("reserve-lab: DONE");
        c.Reply("shield added");
    });
}
