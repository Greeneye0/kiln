// SPDX-License-Identifier: MIT
// The game behind PlacedTextRules (since 1.0), the capability row and what a mod's calls need besides the rules.
using System.Numerics;

namespace Kiln;

internal sealed class TextGame : ITextWorld
{
    public bool Running
    {
        get
        {
            try { return (Client.IsDedicatedServer || Client.IsHosting) && Spawn.Available && Spawn.WorldRunning; }
            catch (Exception e) when (Expected(e)) { return false; }
        }
    }

    internal static bool Expected(Exception e) => e is InvalidOperationException or KilnUnavailableException or NotSupportedException or ArgumentException or BuildException;

    public long Session => Lifecycle.ServerSession;

    public bool Exists(EntityId entity)
    {
        try { return Spawn.Exists(entity); }
        catch (Exception e) when (Expected(e)) { return true; }  // not known now: nothing is let go
    }

    public uint Incarnation(EntityId entity) => unchecked((uint)(IdentitySources.Incarnations?.StampOf(entity) ?? 0));

    public Guid? Template(EntityId entity)
    {
        try { return Spawn.Inspect(entity)?.Template; }
        catch (Exception e) when (Expected(e)) { return null; }
    }

    public uint PlacedBy(EntityId entity)
    {
        try { return Kiln.World.TryRead<uint>(entity, "UsedItem", out var item) && item != uint.MaxValue ? item : 0; }
        catch (Exception e) when (Expected(e)) { return 0; }
    }

    public TextPose? Pose(EntityId entity)
    {
        try
        {
            if (Build.Available && Build.Prop(entity) is { } p) return new(p.Position, p.Rotation, p.Scale);
        }
        catch (Exception e) when (Expected(e)) { /* the plain way below */ }
        try
        {
            return Spawn.Inspect(entity) is { } i
                ? new(i.Position, Quaternion.CreateFromAxisAngle(Vector3.UnitY, i.YawDegrees * MathF.PI / 180), Vector3.One) : null;
        }
        catch (Exception e) when (Expected(e)) { return null; }
    }

    public IReadOnlyList<(uint Item, EntityId Entity, WorldPosition At)> PlacedWith(IReadOnlySet<uint> items)
    {
        var found = new List<(uint, EntityId, WorldPosition)>();
        try
        {
            foreach (var e in Kiln.World.Find("UsedItem"))
                if (Kiln.World.TryRead<uint>(e, "UsedItem", out var by) && items.Contains(by) && Kiln.World.Position(e) is { } at) found.Add((by, e, at));
        }
        catch (Exception e) when (Expected(e)) { /* looked for again at the next check */ }
        return found;
    }

    public WorldPosition? PlayerAt(EntityId player)
    {
        try { return Kiln.World.Position(player); }
        catch (Exception e) when (Expected(e)) { return null; }
    }

    internal static Player PlayerOf(EntityId player)
    {
        try { return (Players.Available ? Players.Find(player) : null) ?? new Player { Entity = player }; }
        catch (Exception e) when (Expected(e)) { return new Player { Entity = player }; }
    }

    public bool? MayBuild(EntityId player, WorldPosition at)
    {
        try { return Bases.MayBuildAvailable ? Bases.MayBuild(PlayerOf(player), at).Allowed : null; }
        catch (Exception e) when (Expected(e)) { return null; }
    }

    public string? Language(EntityId player) => Players.LanguageOf(player);

    public string? ItemName(uint item, string? language)
    {
        if (item == 0) return null;
        try { return Items.DisplayNameIn(new ItemId(item), language ?? "en") ?? Items.DisplayName(new ItemId(item)); }
        catch (Exception e) when (Expected(e)) { return null; }
    }

    public bool CanType(EntityId player) => TextNet.IsLocal(player) ? Ui.Available : TextNet.PeerOf(player) is not null;

    public bool Ask(EntityId player, TextAsk ask)
    {
        if (!TextNet.IsLocal(player)) return TextNet.SendTo(player, ask);
        TextWindow.Show(ask);
        return true;
    }

    public void Answer(EntityId player, TextAnswer answer)
    {
        if (TextNet.IsLocal(player)) TextWindow.Answered(answer);
        else TextNet.SendTo(player, answer);
    }

    public void Tell(EntityId player, string text)
    {
        try
        {
            if (Chat.Available) Chat.Tell(player, text);
        }
        catch (Exception e) when (Expected(e)) { Log(LogLevel.Info, $"placed texts: player {player} was not told ({e.Message})"); }
    }

    public void Post(KilnEvent e) => Events.Post(e);

    public void Log(LogLevel level, string text) => BlocksBridge.Log(level, text);

    public long NowMs => Environment.TickCount64;
}

/// <summary>Kiln.Blocks' first service tick: the channel is there before anyone joins, and a world's kept texts are taken up when
/// it loads. No tick until a block has a text place.</summary>
internal static class PlacedTextStartup
{
    static PlacedTextStartup()
    {
        TextNet.Start();
        PlacedTextRules.Boot();
        PlacedTextCalls.ReportRow();
    }
}

internal static class PlacedTextCalls
{
    /// <summary>The capability row: a client needs Kiln's scene surfaces; a server always has them (a change says whether it is kept).</summary>
    internal static void ReportRow()
    {
        try
        {
            var client = Client.Available && Client.IsClient;
            if (client && !Render.SurfacesAvailable)
                Capabilities.Report(PlacedTexts.Capability, CapabilityState.Unavailable, CapabilityReason.ServiceMissing,
                    $"needs {Render.SurfacePassCapability} to draw them; a server keeps them all the same");
            else Capabilities.Report(PlacedTexts.Capability, CapabilityState.Available, CapabilityReason.None, null);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            // no capability table in this process (a tool, a test without a harness)
        }
    }

    internal static PlacedTextStats Stats()
    {
        var s = PlacedTextView.Stats;
        return new(s.Known, s.Drawn, s.Pictures, s.Sheets, s.Bytes);
    }
}
