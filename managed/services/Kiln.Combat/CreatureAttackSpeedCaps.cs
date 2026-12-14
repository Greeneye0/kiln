// SPDX-License-Identifier: MIT
// Kiln.CreatureAttackSpeed in the capability registry (docs/kiln/services/caps.md; since 0.2.0-dev.33.3): two rows of
// kiln.combat.speed's own. combat.creature_speed is the authority's part (a dedicated server, or a client while it hosts):
// the sequence and graph sites, kiln.world's wraps, kiln.creatures' arsenals and kiln.world's lifetime ledger, with a
// server world running; combat.creature_speed.client is a host's presentation of its own scaled attacks.
// Refreshed every 25 steps: the ledger covers a server world only while one runs.
namespace Kiln;

internal static unsafe class CreatureSpeedCaps
{
    public const string Service = SpeedNative.Name;
    public const string Authority = CreatureAttackSpeedState.Capability;            // "combat.creature_speed"
    public const string Presentation = CreatureAttackSpeedState.ClientCapability;   // "combat.creature_speed.client"

    internal static readonly ServiceCapRows Rows = new(Service + " creatures", Report, everySteps: 25);

    private static void Report()
    {
        var s = CreatureSpeedNative.Read();
        var client = global::Kiln.Mods.Side == ModSide.Client;
        if (s is not { } v)
        {
            var (reason, text) = SpeedNative.T == null
                ? ServiceCaps.Cause(CapabilityReason.ServiceMissing, "kiln.combat.speed is not loaded (an older kiln-combat.dll, or none)", Service)
                : (CapabilityReason.ServiceMissing, "this kiln-combat.dll has no creature attack speed (update Kiln)");
            ServiceCaps.Report(Authority, CapabilityState.Unavailable, reason, text);
            ServiceCaps.Report(Presentation, CapabilityState.Unavailable, client ? reason : CapabilityReason.WrongSide,
                client ? text : "only a hosting client presents local attacks");
            return;
        }
        var detail = CreatureSpeedNative.Detail(v);
        var why = detail.Length > 0 ? detail : "see kiln.log (speed:)";
        bool joined;
        try
        {
            joined = CreatureAttackSpeedState.IsJoinedClient();
        }
        catch (Exception)
        {
            joined = false;
        }
        if ((v.Parts & CreatureSpeedNative.Authority) == 0)
            ServiceCaps.Report(Authority, CapabilityState.Unavailable, CapabilityReason.Faulted, $"creature attacks cannot be scaled here: {why}");
        else if (joined)
            ServiceCaps.Report(Authority, CapabilityState.Unavailable, CapabilityReason.WrongSide,
                "a joined client: only the host or server can set creature attack speed");
        else if (CreatureAttackSpeedState.Stopping || (v.Parts & CreatureSpeedNative.Ledger) == 0)
            ServiceCaps.Report(Authority, CapabilityState.Pending, CapabilityReason.Session,
                "waiting for a server world (kiln.world's lifetime ledger covers a running one)");
        else
            ServiceCaps.Report(Authority, CapabilityState.Available);
        if (!client)
            ServiceCaps.Report(Presentation, CapabilityState.Unavailable, CapabilityReason.WrongSide,
                "only a hosting client presents local attacks");
        else if (joined)
            ServiceCaps.Report(Presentation, CapabilityState.Unavailable, CapabilityReason.WrongSide, CreatureAttackSpeedState.JoinedReason);
        else if ((v.Parts & (CreatureSpeedNative.Presentation | CreatureSpeedNative.Authority)) !=
            (CreatureSpeedNative.Presentation | CreatureSpeedNative.Authority))
            ServiceCaps.Report(Presentation, CapabilityState.Unavailable, CapabilityReason.SymbolMissing,
                $"host presentation requires both creature clocks: {why}");
        else if (CreatureAttackSpeedState.Stopping || (v.Parts & CreatureSpeedNative.Ledger) == 0)
            ServiceCaps.Report(Presentation, CapabilityState.Pending, CapabilityReason.Session, "waiting for a hosted server world");
        else
            ServiceCaps.Report(Presentation, CapabilityState.Available);
    }

    /// <summary>The exception a member throws when <paramref name="capability"/> is off; the rows are reported first.</summary>
    public static KilnUnavailableException Off(string capability, string detail)
    {
        Rows.Ensure();
        return ServiceCaps.Unavailable(capability, detail);
    }
}
