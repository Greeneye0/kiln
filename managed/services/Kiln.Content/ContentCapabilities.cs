// SPDX-License-Identifier: MIT
// Kiln.Content in the capability registry (Kiln.Capabilities; docs/kiln/services/caps.md). Reported at the service's
// start (the first service tick: Content's static constructor, in ServiceTick.AutoStart); content.ready follows the
// session and is refreshed on the service tick, never in a getter.
namespace Kiln;

internal static unsafe class ContentCaps
{
    /// <summary>kiln.content's table is here (the core's row).</summary>
    public const string Service = ContentNative.Service;

    /// <summary>kiln.gamedata's table is here (the core's row).</summary>
    public const string GameData = GameDataNative.Service;

    /// <summary>sigdb: new content (<see cref="NewContent"/>).</summary>
    public const string New = "content.new";

    /// <summary>sigdb: clones of the game's templates (<see cref="GameDataRegistry.Define(GameDataClone)"/>).</summary>
    public const string Clones = "gamedata.template_clones";

    /// <summary>Kiln.Content's own row: this kiln.content sets references (<see cref="ContentEntry.SetRef"/>, table v4).</summary>
    public const string References = "content.references";

    /// <summary>Kiln.Content's own row: typed gear values (<see cref="Content.Gear(string)"/>) and the data packs' "gear" section
    /// (since 0.2.0-dev.29.19). Off only without kiln.content; "gearRules" also need <c>mods.boot.resource_patches</c>.</summary>
    public const string Gear = Content.GearCapability;

    /// <summary>Kiln.Content's session row: the registries are loaded and the data packs applied
    /// (<see cref="Content.Ready"/>).</summary>
    public const string Ready = "content.ready";

    /// <summary>kiln.gamedata's buff budget (<see cref="GameDataRegistry.GetBudget"/>; native row, since 0.2.0-dev.29).</summary>
    public const string BuffBudget = "gamedata.buff_budget";

    /// <summary>Result-bearing buff definitions and their receipts (<see cref="GameDataRegistry.Define(GameDataClone, DefinitionRegistrationOptions)"/>,
    /// <see cref="GameDataRegistry.GetRegistration"/>; native row, since 0.2.0-dev.29).</summary>
    public const string BuffRegistration = "gamedata.buff_registration";

    /// <summary>The 4,096-clone buff room is reserved (native session row, since 0.2.0-dev.29).</summary>
    public const string ExpandedBuffRoom = "gamedata.expanded_buff_room";

    /// <summary>One entity's simultaneous Buff slot budget (<see cref="GameDataRegistry.GetSlotBudget(EntityId)"/>;
    /// managed row, since 0.2.0-dev.33.38). Needs <c>kiln.playerstate</c> reflection only: stays available at stock 16
    /// when expanded buff slots are off.</summary>
    public const string BuffSlotBudget = "gamedata.buff_slot_budget";

    /// <summary>The room left for creatures (<see cref="GameDataRegistry.GetCreatureBudget"/>; native row, since
    /// 0.2.0-dev.33.28).</summary>
    public const string CreatureBudget = "gamedata.creature_budget";

    /// <summary>The game's own texts (<see cref="Content.Text(uint)"/>; native session row, since 0.2.0-dev.29.18). kiln.content
    /// reports it; this file only when its table is missing or older.</summary>
    public const string Text = Content.TextCapability;

    /// <summary>Why the row is off with a kiln.content from before the game-text slots.</summary>
    public const string TextOlder = "this kiln.content has no game-text lookup (0.2.0-dev.29.18; update Kiln)";

    /// <summary>Installed synchronous server-world loot-roll hook (kiln.loot v1, since 0.2.0-dev.32.2).</summary>
    public const string LootRoll = "content.loot_roll";

    /// <summary>The server-side sigdb features kiln.content serves.</summary>
    public static readonly string[] Features =
    [
        "content.items", "content.recipes", "content.loot", "content.loot_new", "content.drops", New, "content.reflection",
        "content.stack_guard",
    ];

    internal static readonly ServiceCapRows Rows = new(Service, Report, everySteps: 25, refreshOnlyWithService: true);

    private static void Report()
    {
        LootNative.ReportCapability();  // installed native hook, not just the sigdb feature
        var t = Content.T;
        if (t == null) ServiceCaps.LowerFeatures(Service, Features);
        if (Content.GD == null) ServiceCaps.LowerFeatures(GameData, Clones, "gamedata.buff_lookup");
        // kiln.gamedata reports these with its table; missing or older, nobody would: say why here
        if (GameDataNative.Buffs(Content.GD) == null)
        {
            var (reason, text) = Content.GD == null
                ? (CapabilityReason.ServiceMissing, "kiln.gamedata is not loaded")
                : (CapabilityReason.ServiceOlder, "this kiln.gamedata has no buff budget or result-bearing buff definitions (update Kiln)");
            foreach (var row in (string[])[BuffBudget, BuffRegistration, ExpandedBuffRoom])
                ServiceCaps.Static(row, false, reason, text, GameData);
        }
        if (GameDataNative.Creatures(Content.GD) == null)
            ServiceCaps.Static(CreatureBudget, false, Content.GD == null ? CapabilityReason.ServiceMissing : CapabilityReason.ServiceOlder,
                Content.GD == null ? "kiln.gamedata is not loaded" : "this kiln.gamedata does not count the room left for creatures (update Kiln)",
                GameData);
        ServiceCaps.Static(References, t != null && ContentNative.Has(t, 4) && t->SetRef != null, CapabilityReason.ServiceOlder,
            "this kiln.content has no reference support (v4; update Kiln)", Service);
        // kiln.content reports content.text itself (pending, then available; wrong-side on a server); said here only when it cannot
        ServiceCaps.Static(Text, t != null && ContentNative.HasText(t), CapabilityReason.ServiceOlder, TextOlder, Service);
        ServiceCaps.Static(Gear, t != null, CapabilityReason.ServiceMissing, "kiln.content is not loaded", Service);
        ServiceCaps.Session(Ready, Content.Ready, "the registries load with the world's game data; the data packs are applied after that", Service);
        var slotBudget = DecideBuffSlotBudget(BuffRoomNative.PlayerStateReflection(),
            KnownRow(BuffRoomNative.PlayerStateService), KnownRow("players.reflection"));
        ServiceCaps.Report(BuffSlotBudget, slotBudget.State, slotBudget.Reason, slotBudget.Text);
    }

    private static Capability? KnownRow(string name) =>
        Capabilities.Get(name) is { Reason: not CapabilityReason.Unknown } r ? r : null;

    internal static (CapabilityState State, CapabilityReason Reason, string Text) DecideBuffSlotBudget(
        bool? reflection, Capability? service, Capability? reflectionRow)
    {
        if (reflection is null)
            return service is { State: CapabilityState.Unavailable, Reason: not CapabilityReason.Unknown } s
                ? (CapabilityState.Unavailable, s.Reason, $"needs kiln.playerstate: {s.ReasonText}")
                : (CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "kiln.playerstate is not loaded");
        if (reflection == false || reflectionRow is { State: CapabilityState.Unavailable, Reason: not CapabilityReason.Unknown })
            return reflectionRow is { State: CapabilityState.Unavailable, Reason: not CapabilityReason.Unknown } r
                ? (CapabilityState.Unavailable, r.Reason, $"needs players.reflection: {r.ReasonText}")
                : (CapabilityState.Unavailable, CapabilityReason.Faulted, "kiln.playerstate read nothing from the game's reflection");
        return (CapabilityState.Available, CapabilityReason.None, "");
    }

    public static KilnUnavailableException Off(string capability, string detail)
    {
        Rows.Ensure();
        return ServiceCaps.Unavailable(capability, detail);
    }
}
