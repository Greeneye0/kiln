// SPDX-License-Identifier: MIT
// Kiln.Blocks' rows (docs/kiln/services/caps.md): blocks.weapon_moves, blocks.animated_held and blocks.animated_furniture (BlockCapabilities,
// at the first item block's compile), blocks.game_furniture and blocks.affixes, blocks.affixes.effects (AffixRuntime, following the session); kiln.vfx reports
// blocks.vfx_registration with its table, and where that is missing or older Kiln.Vfx's VfxCaps does it (also from here). Kiln.Blocks
// has no native table; its rows exist from its first use, so a manifest's features cannot require them. This set
// reports them again after a registry reset.
namespace Kiln;

internal static class BlocksRows
{
    internal static readonly ServiceCapRows Rows = new("kiln.blocks", Report);

    // Factions' wrapper remembers kiln.npcai's miss: forgotten when the refresh finds the table
    static BlocksRows()
    {
        ServiceCaps.WhenFound("kiln.npcai", AiNative.LookAgain);
        ServiceCaps.WhenFound(SpeechNative.Name, SpeechNative.LookAgain);
    }

    private static void Report()
    {
        if (!ServiceCaps.Probe("kiln.npcai")) ServiceCaps.NoteMissing("kiln.npcai");  // Factions needs it: its row says whether it is here
        // npcai.sight is sigdb's row (FoeSight); without kiln.npcai nothing serves it
        ServiceCaps.LowerFeatures("kiln.npcai", "npcai.sight");
        // routines.decisions is sigdb's row; without kiln.routines nothing serves it
        ServiceCaps.LowerFeatures(BlockCapabilities.RoutinesService, BlockCapabilities.RoutineDecisions);
        // BootDefinitions needs mods.boot, the core's row (sigdb and kiln.boot): with no core it has none, so it is reported here
        if (!ServiceCaps.Probe("kiln.boot"))
            ServiceCaps.Report("mods.boot", CapabilityState.Unavailable, CapabilityReason.Offline, "kiln.boot is not here (no Kiln core): no boot phase in this process");
        var body = BlockCapabilities.CurrentNpcBodyRow();
        ServiceCaps.Report(BlockCapabilities.NpcBody, body.State, body.Reason, body.Text);
        BlockCapabilities.Ensure();
        UiBlocksCaps.Report();
        KindCapabilities.Ensure();
        AffixRuntime.RefreshCapabilities();
        PlacedTextCalls.ReportRow();  // blocks.placed_texts: a client follows the scene surfaces
        UpgradeStations.ReportRow();  // blocks.upgrade_station follows items.gear.upgrade
        GameFurnitureRuntime.ReportRow();  // blocks.game_furniture (since 1.0) follows kiln.gameplay
        // blocks.vfx_registration is kiln.vfx's row (Blocks.Define(name, VfxBlock, options)); without its table nobody reports it
        VfxCaps.ReportBudgetRows();
        WorldTablesNative.ReportBudgetRows();
        SpeechNative.ReportRows();  // npcspeech.bubble / .voice: sigdb's rows on a client; said here where kiln.npcspeech is not
        NoticeChannel.ReportRow();  // ui.notices (since 0.2.0-dev.31.33): kiln:notice, opened at the first service tick
        Places.ReportRow();  // world.places (since 0.2.0-dev.31.35): the world's places are read at the first Places call
        LootChestRuntime.ReportRows();  // world.loot_chests and .locks (since 0.2.0-dev.32.16): from their input rows and the side
    }
}

/// <summary>blocks.npc_body from Kiln.Blocks' first NPC use (an NPC block's definition, <see cref="NpcBodies"/>), so that
/// <c>Capabilities.Get</c> finds the row a mod asks for (BlocksRows reports it too, with the other rows, from their first use).</summary>
internal static class NpcBodyCapRows
{
    internal static readonly ServiceCapRows Rows = new("kiln.blocks npc bodies", () =>
    {
        var body = BlockCapabilities.CurrentNpcBodyRow();
        ServiceCaps.Report(BlockCapabilities.NpcBody, body.State, body.Reason, body.Text);
    });
}
