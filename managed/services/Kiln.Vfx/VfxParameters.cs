// SPDX-License-Identifier: MIT
// A VFX's parameters on what carries it (K12, since 0.2.0-dev.32.37): a template (a clone, or any template that has the parameter
// component) and an entity. The game's clients start a carried VFX with the block its template gives (VfxParametersTemplateComponent,
// read by the client program update_vfx through a tpl slot) or, when the entity has one, the block of its VfxParametersOverwriteComponent
// (read_opt of the same program). A dedicated server has no VFX, so the layout comes from Vfx.Layout's catalog.
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Kiln;

public static unsafe partial class Vfx
{
    /// <summary>The template component that gives every entity of a template its VFX's starting block.</summary>
    public const string TemplateParametersComponent = "VfxParametersTemplateComponent";

    /// <summary>The per-entity component that overrides it: <c>useVfxDefaultParameters</c> (a bool at 0), then the block at 4.</summary>
    public const string EntityParametersComponent = "VfxParametersOverwriteComponent";

    /// <summary>What <paramref name="vfx"/> takes: its parameters, their types and places, its defaults and a name for players. Any side,
    /// any thread (a game VFX named by a template or sequence resolves on the tick, as <see cref="VfxId.Guid"/> says). The game's VFX
    /// come from a catalog Kiln ships, read from the game's own VFX data (<see cref="GameLayoutsSource"/> says which game data); a mod's
    /// VFX (<see cref="VfxId.Named(string, string)"/>, a <c>VfxBlock</c>) have Kiln's six. Null: a VFX with no parameters, or one Kiln
    /// does not know; and every game VFX in a game whose data build the catalog is not for (a game update Kiln has not caught up with:
    /// <see cref="GameLayoutsSource"/> says so), since an old layout could write a number where a client reads a model.
    /// Since 0.2.0-dev.32.37.</summary>
    [AnyThread]
    public static VfxLayout? Layout(VfxId vfx) => VfxLayouts.Of(vfx.Guid);

    /// <summary>Every game VFX that takes parameters, in GUID order (about 1,400): for a picker, or to find a VFX by its
    /// <see cref="VfxLayout.DisplayName"/> or <see cref="VfxLayout.CarrierTemplate"/>. Empty in a game whose data build the catalog is not
    /// for (<see cref="Layout"/>). Since 0.2.0-dev.32.37.</summary>
    [AnyThread]
    public static IReadOnlyList<VfxLayout> GameLayouts => VfxLayouts.Game;

    /// <summary>The game data the catalog of <see cref="GameLayouts"/> was read from (its header line, with <c>svn=</c> its data build), and
    /// in a game it is not for, why it is not used. Since 0.2.0-dev.32.37.</summary>
    [AnyThread]
    public static string GameLayoutsSource => VfxLayouts.Source;
}

/// <summary>
/// A VFX's parameters on what carries it (K12, since 0.2.0-dev.32.37): a template (a clone, or any template with the parameter component) and an
/// entity. The game's clients start a carried VFX with its template's block (<see cref="Vfx.TemplateParametersComponent"/>) or, when the entity has
/// one in use, the entity's own (<see cref="Vfx.EntityParametersComponent"/>). The layout comes from <see cref="Vfx.Layout"/>, so a dedicated server
/// writes them too. Tick thread. Docs: docs/kiln/services/vfx.md, "Parameters on templates and entities".
/// <para>Why a class of its own: <see cref="Vfx"/>'s calls play effects and follow the side (a server relays them to Kiln clients), so by Kiln's
/// contract none of its members is tick-thread-only; these change game data (a template, an entity's component) and need the tick on every side.
/// The catalog (<see cref="Vfx.Layout"/>) stays on <see cref="Vfx"/>, as it answers on any thread.</para>
/// </summary>
public static unsafe class VfxCarried
{
    private const string TemplateWords = Vfx.TemplateParametersComponent + ".parameters.data";
    private const string EntityWords = Vfx.EntityParametersComponent + ".parameters.data";
    private const string TemplateParametersComponent = Vfx.TemplateParametersComponent;
    private const string EntityParametersComponent = Vfx.EntityParametersComponent;

    // ---- templates (per clone) ----------------------------------------------------------------------------------

    /// <summary>
    /// Sets parameters of the VFX a template carries, for every entity of it that starts after: the words of its
    /// <see cref="Vfx.TemplateParametersComponent"/> (and of <see cref="Vfx.EntityParametersComponent"/> when the template has that too), as the
    /// calling mod's layer (it comes off when the mod unloads; the content sync takes it to Kiln clients). The template needs the component:
    /// a clone gets it with <see cref="VfxCloneExtensions.WithVfxParameters"/> (or <c>"addComponents"</c>), a block's projectile or prop
    /// gets it when its VFX has <c>parameters</c>. Since 0.2.0-dev.32.37.
    /// </summary>
    /// <returns>How many words changed.</returns>
    /// <exception cref="ArgumentException">Not a template; a value names no parameter of the VFX, or has the wrong type.</exception>
    /// <exception cref="InvalidOperationException">The template carries no VFX Kiln knows the parameters of, or has no parameter component.</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public static int SetParameters(GameDataEntry template, VfxParams values)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(values);
        if (template.Section != GameDataSection.Templates) throw new ArgumentException($"{template} is not a template", nameof(template));
        var layout = LayoutOf(template);
        var start = Words(template, TemplateWords) ?? throw new InvalidOperationException(
            $"{template.Name} has no {TemplateParametersComponent}: give its clone one with WithVfxParameters or \"addComponents\"");
        var next = layout.Apply(start, values);
        var changed = 0;
        for (var i = 0; i < next.Length; i++)
            if (next[i] != start[i])
            {
                template.Set($"{TemplateWords}[{i}]", (long)next[i]);
                changed++;
            }
        if (Words(template, EntityWords) is { } own)
            for (var i = 0; i < next.Length; i++)
                if (next[i] != own[i]) template.Set($"{EntityWords}[{i}]", (long)next[i]);
        return changed;
    }

    /// <summary>One number parameter of a template's VFX (<see cref="SetParameters(GameDataEntry, VfxParams)"/>).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public static int SetParameter(GameDataEntry template, string name, float value) => SetParameters(template, new VfxParams().Set(name, value));

    /// <summary>One whole-number (or true-or-false, 0 or 1) parameter of a template's VFX.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public static int SetParameter(GameDataEntry template, string name, int value) => SetParameters(template, new VfxParams().Set(name, value));

    /// <summary>One true-or-false parameter of a template's VFX.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public static int SetParameter(GameDataEntry template, string name, bool value) => SetParameters(template, new VfxParams().Set(name, value));

    /// <summary>One three-number parameter (a position, a direction, a size) of a template's VFX.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public static int SetParameter(GameDataEntry template, string name, Vector3 value) => SetParameters(template, new VfxParams().Set(name, value));

    /// <summary>One colour parameter of a template's VFX.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public static int SetParameter(GameDataEntry template, string name, Color value) => SetParameters(template, new VfxParams().Set(name, value));

    /// <summary>Tints a template's VFX: its <see cref="VfxLayout.TintParameter"/>, the parameter named <c>color</c> or else its first colour.
    /// A Kiln VFX's <c>color</c> multiplies what its block says; a game VFX's colour is the colour it draws with. <see cref="Color"/> is Kiln.Api's
    /// (since 0.2.0-dev.32.37), so a tint asks for no Ui service in <c>KilnServices</c>.</summary>
    /// <exception cref="InvalidOperationException">As <see cref="SetParameters(GameDataEntry, VfxParams)"/>, or the VFX has no colour.</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public static int Tint(GameDataEntry template, Color color) => SetParameter(template, TintName(LayoutOf(template)), color);

    // ---- entities -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Sets parameters of the VFX an entity carries, on that entity only: the block of its <see cref="Vfx.EntityParametersComponent"/>, written
    /// through the game's write tracking (<see cref="World.WriteAt{T}"/>; list <c>"VfxParametersOverwriteComponent"</c> under
    /// <c>"writes"</c> in the mod's kiln.mod.json). The entity needs that component: a block's projectile or prop has it when its VFX has
    /// <c>parameters</c>, a clone gets it with <see cref="VfxCloneExtensions.WithVfxParameters"/>, a spawn can bring it
    /// (<c>SpawnOptions.Components</c>). The block starts from the entity's own, so earlier values stay. Server side.
    /// <para>What players' games see: the game's client reads this component when the entity's VFX starts, and the server's component
    /// registry marks it replicated, so the change should reach them; not yet seen in a client (docs/kiln/services/vfx.md, "Parameters on
    /// templates and entities"). The template's block (<see cref="SetParameters(GameDataEntry, VfxParams)"/>) is what every player's game is
    /// known to read.</para>
    /// Since 0.2.0-dev.32.37.
    /// </summary>
    /// <exception cref="ArgumentException">The entity is none; a value names no parameter of its VFX, or has the wrong type.</exception>
    /// <exception cref="InvalidOperationException">The entity carries no VFX Kiln knows the parameters of, or has no parameter component.</exception>
    /// <exception cref="KilnUnavailableException"><c>world.tracked_writes</c> is off.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(World.TrackedWritesCapability)]
    public static Task<WorldWriteResult> SetParameters(EntityId entity, VfxParams values)
    {
        if (entity.IsNone) throw new ArgumentException("no entity", nameof(entity));
        ArgumentNullException.ThrowIfNull(values);
        var layout = LayoutOf(entity);
        var bytes = World.ReadBytes(entity, EntityParametersComponent);
        if (bytes is not { Length: >= EntityBlock.Size })
            throw new InvalidOperationException($"entity {entity} has no {EntityParametersComponent}: spawn a clone that has it (WithVfxParameters, or a block's VFX with parameters)");
        var start = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan(4, VfxLayout.Words * 4)).ToArray();
        var next = layout.Apply(start, values);
        var block = default(EntityBlock);
        var into = new Span<byte>(block.B, EntityBlock.Size);
        bytes.AsSpan(0, EntityBlock.Size).CopyTo(into);
        into[0] = 0;  // useVfxDefaultParameters: false, the block is what plays
        MemoryMarshal.AsBytes(next.AsSpan()).CopyTo(into[4..]);
        return World.WriteAt(entity, EntityParametersComponent, 0, block);
    }

    /// <summary>One number parameter of an entity's VFX (<see cref="SetParameters(EntityId, VfxParams)"/>).</summary>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(World.TrackedWritesCapability)]
    public static Task<WorldWriteResult> SetParameter(EntityId entity, string name, float value) => SetParameters(entity, new VfxParams().Set(name, value));

    /// <summary>One whole-number (or true-or-false, 0 or 1) parameter of an entity's VFX.</summary>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(World.TrackedWritesCapability)]
    public static Task<WorldWriteResult> SetParameter(EntityId entity, string name, int value) => SetParameters(entity, new VfxParams().Set(name, value));

    /// <summary>One true-or-false parameter of an entity's VFX.</summary>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(World.TrackedWritesCapability)]
    public static Task<WorldWriteResult> SetParameter(EntityId entity, string name, bool value) => SetParameters(entity, new VfxParams().Set(name, value));

    /// <summary>One three-number parameter of an entity's VFX.</summary>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(World.TrackedWritesCapability)]
    public static Task<WorldWriteResult> SetParameter(EntityId entity, string name, Vector3 value) => SetParameters(entity, new VfxParams().Set(name, value));

    /// <summary>One colour parameter of an entity's VFX.</summary>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(World.TrackedWritesCapability)]
    public static Task<WorldWriteResult> SetParameter(EntityId entity, string name, Color value) => SetParameters(entity, new VfxParams().Set(name, value));

    /// <summary>Tints an entity's VFX (<see cref="VfxLayout.TintParameter"/>).</summary>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(World.TrackedWritesCapability)]
    public static Task<WorldWriteResult> Tint(EntityId entity, Color color) => SetParameter(entity, TintName(LayoutOf(entity)), color);

    /// <summary>The block an entity's VFX starts with now: its <see cref="Vfx.EntityParametersComponent"/>'s when it has one and uses it, else its
    /// template's. Null: neither. Server side; for checks and tests.</summary>
    [ServerOnly]
    [TickThreadOnly]
    public static uint[]? ParametersOf(EntityId entity)
    {
        if (entity.IsNone) return null;
        if (World.ReadBytes(entity, EntityParametersComponent) is { Length: >= EntityBlock.Size } b && b[0] == 0)
            return MemoryMarshal.Cast<byte, uint>(b.AsSpan(4, VfxLayout.Words * 4)).ToArray();
        if (World.TryReadTemplate<TemplateBlock>(entity, TemplateParametersComponent, out var t)) return new ReadOnlySpan<uint>(t.W, VfxLayout.Words).ToArray();
        return TemplateOf(entity) is { } template ? Words(template, TemplateWords) : null;
    }

    // ---- shared -------------------------------------------------------------------------------------------------

    private static string TintName(VfxLayout layout) => layout.TintParameter?.Name
        ?? throw new InvalidOperationException($"{layout.DisplayName} has no colour to tint; it has {layout.Describe()}");

    private static VfxLayout LayoutOf(GameDataEntry template)
    {
        var g = VfxOf(template);
        if (g == Guid.Empty) throw new InvalidOperationException($"{template.Name} carries no VFX (VfxComponentResource)");
        return VfxLayouts.Of(g) ?? throw new InvalidOperationException(VfxLayouts.Unknown($"{template.Name} carries VFX {g}"));
    }

    private static VfxLayout LayoutOf(EntityId entity)
    {
        // kiln.world's template read where it answers; else the entity's template by GUID, through kiln.gamedata (a dedicated server's lab, 32.37: the
        // template read had no VfxComponentResource for a clone's entity)
        if (!World.TryReadTemplate<Guid>(entity, "VfxComponentResource", out var g) || g == Guid.Empty)
            g = TemplateOf(entity) is { } t ? VfxOf(t) : Guid.Empty;
        if (g == Guid.Empty) throw new InvalidOperationException($"entity {entity} carries no VFX (VfxComponentResource on its template)");
        return VfxLayouts.Of(g) ?? throw new InvalidOperationException(VfxLayouts.Unknown($"entity {entity} carries VFX {g}"));
    }

    // The entity's template, as the game's data has it (a mod's code on the tick).
    private static GameDataEntry? TemplateOf(EntityId entity)
    {
        try
        {
            var open = WorldConcurrent.Open(entity);
            if (open.Status != ReadStatus.Ok) return null;
            var t = WorldConcurrent.Template(open.Value);
            return t.Status == ReadStatus.Ok ? Content.Templates.Get(t.Value) : null;
        }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException or ArgumentException) { return null; }
    }

    private static Guid VfxOf(GameDataEntry template)
    {
        try
        {
            return template.GetJson("VfxComponentResource.vfx")?["value"] is JsonValue v && v.TryGetValue<string>(out var s) && Guid.TryParse(s, out var g) ? g : Guid.Empty;
        }
        catch (KeyNotFoundException) { return Guid.Empty; }
    }

    private static uint[]? Words(GameDataEntry template, string path)
    {
        try
        {
            return template.GetJson(path)?["value"] is JsonArray a && a.Count == VfxLayout.Words ? a.Select(x => x?.GetValue<uint>() ?? 0).ToArray() : null;
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException) { return null; }
    }

    [StructLayout(LayoutKind.Sequential, Size = Size)]
    private struct EntityBlock
    {
        public const int Size = 68;
        public fixed byte B[Size];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TemplateBlock
    {
        public fixed uint W[VfxLayout.Words];
    }
}

/// <summary>A VFX's parameters on a template clone (K12, since 0.2.0-dev.32.37).</summary>
public static class VfxCloneExtensions
{
    /// <summary>
    /// Makes the clone carry <paramref name="vfx"/> with these parameters: its <c>VfxComponentResource.vfx</c>, and the block (the VFX's
    /// defaults with <paramref name="values"/> over them) in a <see cref="Vfx.TemplateParametersComponent"/> and a
    /// <see cref="Vfx.EntityParametersComponent"/>, added when the base lacks them. Every client with the clone starts the VFX with it, a
    /// joiner too; <see cref="VfxCarried.SetParameters(GameDataEntry, VfxParams)"/> and <see cref="VfxCarried.SetParameters(EntityId, VfxParams)"/> change
    /// it later. The base must carry a VFX already (a projectile, an explosion, a VFX template): this sets which one and how.
    /// </summary>
    /// <returns>The clone, to chain.</returns>
    /// <exception cref="ArgumentException">The VFX is not known yet (a game VFX by name resolves on the tick: pass its GUID, or call on the
    /// tick), Kiln does not know its parameters (or its catalog is not for this game's data build), it takes a model, a mesh or a joint
    /// collection (their references are not Kiln's to give: <see cref="VfxParameterType.Model"/>), or a value is wrong for it.</exception>
    public static GameDataClone WithVfxParameters(this GameDataClone clone, VfxId vfx, VfxParams? values = null)
    {
        ArgumentNullException.ThrowIfNull(clone);
        var g = vfx.Guid;
        if (g == Guid.Empty) throw new ArgumentException($"VFX \"{vfx}\" is not known (yet): pass its GUID, or call this on the tick", nameof(vfx));
        var layout = VfxLayouts.Of(g) ?? throw new ArgumentException(VfxLayouts.Unknown($"VFX {vfx}"), nameof(vfx));
        if (VfxLayouts.Refusal(layout) is { } refused) throw new ArgumentException(refused, nameof(vfx));
        var block = layout.Block(values);
        foreach (var c in new[] { Vfx.TemplateParametersComponent, Vfx.EntityParametersComponent })
            if (!clone.AddComponents.Contains(c)) clone.AddComponents.Add(c);
        clone.Fields["VfxComponentResource.vfx"] = g.ToString();
        clone.Fields[$"{Vfx.EntityParametersComponent}.useVfxDefaultParameters"] = false;
        for (var i = 0; i < block.Length; i++)
        {
            clone.Fields[$"{Vfx.TemplateParametersComponent}.parameters.data[{i}]"] = block[i];
            clone.Fields[$"{Vfx.EntityParametersComponent}.parameters.data[{i}]"] = block[i];
        }
        return clone;
    }
}
