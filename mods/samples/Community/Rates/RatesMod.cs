// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Registry;

namespace Community;

// An ordinary registry contributor. Market can still publish its other members without us.
public sealed class RatesMod : Mod
{
    public override void OnLoad() => Context.Tick.Pre += Apply;

    private void Apply(in TickInfo tick)
    {
        Context.Tick.Pre -= Apply;
        var price = new DeclaredNumberField("market:prices", "market:torch", "price",
            "0.3.2", 1, 1000, 100, AllowRelativeChanges: true, RegistryApplies.Now);
        DeclaredChange change;
        try { change = Registries.SetDeclaredNumber("starter", price, 120); }
        catch (KilnUnavailableException)
        {
            Log.Warn("Rates needs the declared registry service. Prices remain unavailable.");
            return;
        }
        if (change is { Handle: > 0, Accepted: 1 }) Log.Info("Rates submitted a 120% torch price");
        else Log.Warn("Rates could not apply its torch price. " + string.Join(" ", change.Refused));
    }
}
