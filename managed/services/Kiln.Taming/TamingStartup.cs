// SPDX-License-Identifier: MIT
// Kiln.Taming's start (ServiceTick.AutoStart): its rows and its tick. taming.native and taming.native_flow are sigdb
// features (the core reports them); taming.native_observe (who made a step) is Kiln.Taming's own row: on where both are on
// (lab-proven with a bot player on the dev.32 build, docs/re/taming.md 9).
namespace Kiln;

internal static class TamingCaps
{
    /// <summary>Kiln.Taming is loaded.</summary>
    public const string Service = Taming.ServiceCapability;
    /// <summary>The server sends owners their attempts' view (channel kiln:taming).</summary>
    public const string ProgressServer = TamingClient.ServerCapability;
    /// <summary>Who made a native step (NativeTaming.ObserveCapability).</summary>
    public const string NativeObserve = NativeTaming.ObserveCapability;

    internal static readonly ServiceCapRows Rows = new(Service, Report, everySteps: 25);

    /// <summary>Whether a capability is on (tests replace it).</summary>
    internal static Func<string, bool> Is = name => Capabilities.Is(name);

    internal static bool StepsOn() => Is(Taming.Capability);

    internal static void Require(string name)
    {
        Rows.Ensure();
        if (!Is(name)) throw ServiceCaps.Unavailable(name, Capabilities.Get(name).ReasonText);
    }

    /// <summary>What a definition's steps need: taming.steps, items.costs.exact (feed steps, and any refund of them),
    /// items.costs.wear (tool steps), taming.native (native steps), pets.records (a definition that names a pet).</summary>
    internal static void RequireFor(TamingDefinition d)
    {
        Require(Taming.Capability);
        if (d.Steps.Any(s => s is FeedStep)) Require(ItemCosts.StacksCapability);
        if (d.Steps.Any(s => s is UseToolStep)) Require(ItemCosts.WearCapability);
        if (d.Steps.Any(s => s is NativeStep)) Require(NativeTaming.Capability);
        if (d.Pet is not null) Require("pets.records");
    }

    private static void Report()
    {
        ServiceCaps.Report(Service, CapabilityState.Available);
        // attempts run on the server: on while a server world runs, waiting for one otherwise (a joined client never has one)
        ServiceCaps.Session(Taming.Capability, Lifecycle.IsServerRunning, "no server world runs here: taming runs on the server");
        // the game's taming is a sigdb feature the core reports; Kiln.Taming reads an animal's taming setup through
        // kiln.creatures (the Wildlife template by reflection path), so without that service it is lowered
        ServiceCaps.LowerFeatures("kiln.creatures", NativeTaming.Capability);
        // taming.native_bait (a bait Kiln places) is reported last, once taming.native is final (the layouts can lower it)
        // the owners' views of their attempts (channel kiln:taming): sent by the server, read by the owner's game
        var net = Network.Available && TamingClient.Channel is not null;
        var server = Lifecycle.IsServerRunning;
        if (server && net) ServiceCaps.Report(ProgressServer, CapabilityState.Available);
        else ServiceCaps.Report(ProgressServer, CapabilityState.Unavailable, server ? CapabilityReason.ServiceMissing : CapabilityReason.WrongSide,
            server ? "needs Kiln.Network (kiln.net) for the channel kiln:taming" : "owners' views are sent by the server");
        if (net) ServiceCaps.Report(TamingClient.Capability, CapabilityState.Available);
        else ServiceCaps.Report(TamingClient.Capability, CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "needs Kiln.Network (kiln.net) for the channel kiln:taming");
        // who made a step: the game's own state names the petting player while the step happens (the accepted offer, the
        // player's interaction host; sigdb taming.native_flow locates the flow and the layouts read; docs/re/taming.md 9)
        var native = Capabilities.Get(NativeTaming.Capability);
        // The feature's own refusal wins over a later layout refusal.
        if (native.State == CapabilityState.Available && NativeTamingRuntime.DynamicLayout().Why is { } dynamicWhy)
        {
            ServiceCaps.Report(NativeTaming.Capability, CapabilityState.Unavailable, CapabilityReason.SymbolMissing, dynamicWhy);
            native = Capabilities.Get(NativeTaming.Capability);
        }
        // farm-animal produce (AnimalProduce): the game's refill timer by this build's reflection, read and written through
        // kiln.world on the server (docs/re/taming.md 10); nothing is hooked
        if (ProduceRuntime.TimerLayout().Why is { } produceWhy)
            ServiceCaps.Report(AnimalProduce.Capability, CapabilityState.Unavailable, CapabilityReason.SymbolMissing, produceWhy);
        else
            ServiceCaps.Session(AnimalProduce.Capability, Lifecycle.IsServerRunning && Kiln.World.Available,
                "no server world runs here: animals produce on the server", "kiln.world");
        var flow = Capabilities.Get("taming.native_flow");
        if (native.State != CapabilityState.Available)
            ServiceCaps.Report(NativeObserve, CapabilityState.Unavailable, native.Reason == CapabilityReason.None ? CapabilityReason.ServiceMissing : native.Reason,
                $"needs taming.native: {native.ReasonText}");
        else if (flow.State != CapabilityState.Available)
            ServiceCaps.Report(NativeObserve, CapabilityState.Unavailable, flow.Reason == CapabilityReason.None ? CapabilityReason.SymbolMissing : flow.Reason,
                $"needs the sigdb feature taming.native_flow (the natural flow and the layouts it reads on this build): {flow.ReasonText}");
        else if ((NativeTamingRuntime.ActorLayout().Why ?? NativeTamingRuntime.OfferLayout().Why) is { } observeWhy)
            ServiceCaps.Report(NativeObserve, CapabilityState.Unavailable, CapabilityReason.SymbolMissing, observeWhy);
        else ServiceCaps.Report(NativeObserve, CapabilityState.Available);
        // a bait Kiln places: on while a server world runs here (a dedicated server, or a world this game hosts) and what a
        // placement needs is on; waiting in the menu and in a joined game, and in a server world for a need that still waits
        // (named: spawn.world until its save is loaded). PlaceBait also asks for the server world's thread.
        var waitingFor = server ? NativeBaitRuntime.Needs.FirstOrDefault(n => !Capabilities.Is(n)) : null;
        ServiceCaps.Session(NativeTaming.BaitCapability, server && waitingFor is null,
            waitingFor is null ? NativeTaming.NoServerWorld
            : Capabilities.Get(waitingFor).ReasonText is { Length: > 0 } why ? $"waiting for {waitingFor}: {why}" : $"waiting for {waitingFor}",
            NativeBaitRuntime.Needs);
    }
}

/// <summary>Started by Kiln at its first service tick: the rows, and the native taming watch.</summary>
internal static class TamingStartup
{
    private static IDisposable? _tick;
    private static long _generation = -1;

    static TamingStartup()
    {
        TamingCaps.Rows.Ensure();
        Start();
    }

    internal static void Start()
    {
        if (_tick is not null && _generation == ServiceTick.Generation) return;
        _generation = ServiceTick.Generation;
        TamingClient.Start();
        _tick = ServiceTick.Add("kiln.taming", (in TickInfo t) =>
        {
            GameTamingWorld.Advance(in t);
            TamingRuntime.Tick(t.Step);
        });
    }
}
