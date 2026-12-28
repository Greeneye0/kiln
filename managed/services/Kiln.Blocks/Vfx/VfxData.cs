// SPDX-License-Identifier: MIT
// What a Vfx field becomes. The server never has a VFX: it decides that something happens, and each client draws it from its own copy of the same
// data, so a block's VFX is a reference in the game's own data routes (docs/re/vfx.md 4.2):
//   a cast        a VfxNotifierEvent of the generated sequence        Notifier
//   a projectile  VfxComponent + VfxComponentResource of its template Component
//   a status      a BuffType.whileApplied or onCreate entry           BuffEntry
//   an effect     a hidden template that carries it, spawned where the effect happens: impact programs have no "play VFX" op. Carrier
// A dedicated server has no VFX resources and needs none of this to work: it carries the GUIDs. kiln.gamedata leaves a client without kiln.vfx only
// the VFX its game has.
using System.Numerics;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>A <see cref="VfxRef"/> at a place in a block: which VFX, on which slot. A game VFX by name has its GUID only once the game's data is there.</summary>
internal sealed record VfxTarget(string Text, Guid? Known, string? GameName, VfxBlock? Block, Slot Slot, Vector3 Offset, bool Attach, double? Seconds, string Owner, string Path)
{
    /// <summary>A Kiln VfxBlock's start block (VfxParameterBlock), when the reference sets its parameters: data routes write it as the game's own data does.</summary>
    public uint[]? Play { get; init; }

    // A staged declaration is private to its lowering. Only the native published generation can teach Vfx.Layout.
    public Guid? CopyBase { get; init; }

    /// <summary>A game VFX's parameters as the reference names them (since 0.2.0-dev.32.37): laid out by the VFX's layout (<see cref="Kiln.Vfx.Layout"/>) once its GUID is known.</summary>
    public VfxParams? GameParams { get; init; }

    /// <summary>A game VFX's <see cref="VfxRef.Tint"/>: its layout's tint parameter.</summary>
    public Color? Tint { get; init; }

    /// <summary>A game VFX's <see cref="VfxRef.Size"/>: its layout's size parameter.</summary>
    public float? Size { get; init; }

    /// <summary>The radius of the zone or area it shows: a game VFX with a number parameter <c>radius</c> that the reference leaves alone draws at it, whenever
    /// its block is written (the reference sets something, or its GUID's layout is known when the block compiles).</summary>
    public float? FillRadius { get; init; }

    /// <summary>How long it plays (<see cref="VfxRef.Seconds"/>, or the zone's): a game VFX with a number parameter <c>duration</c> that the reference leaves
    /// alone runs that long, whenever its block is written (as <see cref="FillRadius"/>). Since 0.2.0-dev.32.37.</summary>
    public float? FillDuration { get; init; }

    /// <summary>It plays again each time it ends (<see cref="VfxRef.Loop"/>: a zone's). Since 0.2.0-dev.32.37.</summary>
    public bool Loop { get; init; }

    /// <summary>The reference sets something of a game VFX's block.</summary>
    public bool SetsGame => GameParams is { Count: > 0 } || Tint != null || Size != null;

    /// <summary>A block is written for this VFX: a Kiln VFX's play settings, or a game VFX's values. A zone's radius alone writes one only for a VFX whose layout is
    /// known now (by GUID) and can take a block of Kiln's: by name it would add the parameter components before Kiln knows the VFX.</summary>
    public bool HasBlock => Play != null || SetsGame || (Known is { } g && ((FillRadius != null && Fills(g, "radius")) || (FillDuration != null && Fills(g, "duration"))));

    private bool Fills(Guid vfx, string parameter) =>
        Kiln.Vfx.Layout(VfxId.Of(CopyBase ?? vfx)) is { } l && VfxData.Refusal(l) == null && l.Find(parameter) is { Type: VfxParameterType.Float };
}

/// <summary>A game VFX's name, as the running game answers it.</summary>
internal sealed record VfxResolved(Guid Vfx, uint[]? Parameters, double? Seconds);

/// <summary>Fills in, when content is ready, what a game VFX's name stands for. <paramref name="Fill"/> writes into rules that are applied afterwards.</summary>
internal sealed record VfxLate(VfxTarget Vfx, Action<VfxResolved> Fill)
{
    public bool Done { get; set; }
}

internal static class VfxData
{
    /// <summary>What a carrier starts from: a game template that is exactly transforms, DoNotSave, LifeTime, SpawnTime and the VFX component. With no parameter component, a VFX plays its own defaults.</summary>
    internal const string CarrierBase = "VFX_NPC_Place";
    /// <summary>A carrier shorter than this may never reach a client; the game's own explosions and VFX templates start here.</summary>
    internal const double ShortestCarrier = 1;
    /// <summary>How long a game VFX's carrier lives when nothing says.</summary>
    internal const double GameCarrierSeconds = 5;

    public static Slot SlotOf(VfxSlot s) => s switch
    {
        VfxSlot.Head => Slot.Head,
        VfxSlot.Chest => Slot.Chest,
        VfxSlot.LeftHand => Slot.HandL,
        VfxSlot.RightHand or VfxSlot.Weapon => Slot.HandR,
        VfxSlot.Feet => Slot.FootR,
        _ => Slot.Root,
    };

    /// <summary>What a Vfx field names. A new VFX needs the mod on every client; a game VFX by name needs only what its data does.</summary>
    /// <param name="ctx">The block being compiled.</param>
    /// <param name="r">The VFX reference as the block wrote it.</param>
    /// <param name="path">Where it is in the block, for errors.</param>
    /// <param name="defaultSlot">Where it shows when the field does not say.</param>
    /// <param name="radius">The radius of the zone or area it shows: a game VFX's <c>radius</c> follows it unless the reference sets it.</param>
    /// <param name="loops">The place plays it again each time it ends (a zone): <see cref="VfxRef.Loop"/> is an error anywhere else.</param>
    /// <remarks>Since 0.2.0-dev.32.37 every route lays a game VFX's block out from Kiln.Vfx's catalog of the game's VFX, so parameters, <see cref="VfxRef.Tint"/> and
    /// <see cref="VfxRef.Size"/> work on casts, statuses, effects, deliveries, projectiles and props. Since 0.2.0-dev.33.42 held templates get the parameter
    /// components too. A worn look passes its values to the viewer's local play.</remarks>
    public static VfxTarget Lower(BlockContext ctx, VfxRef r, string path, Slot defaultSlot = Slot.Root, float? radius = null, bool loops = false)
    {
        var name = r.Name?.Trim();
        if (string.IsNullOrEmpty(name)) throw new BlockError(ctx.Block, path, "a VFX needs a name: a VfxBlock of this mod, \"other-mod:name\", or \"game:<name>\" for one of the game's");
        // NaN and infinity too: a carrier that never ends is a leak
        if (r.Seconds is { } secs0 && !(double.IsFinite(secs0) && secs0 > 0)) throw new BlockError(ctx.Block, $"{path}.seconds", $"{secs0} must be more than 0");
        if (r.Loop && !loops)
            throw new BlockError(ctx.Block, $"{path}.loop", "only a zone's VFX loops (the zone plays it again each time it ends): here the game plays it once; give it Seconds, or a game VFX's duration parameter");
        if (r.Size is { } size && (!float.IsFinite(size) || size < 0)) throw new BlockError(ctx.Block, $"{path}.size", $"{size} is not a size: a number from 0");
        Color? tint = null;
        if (r.Tint is { } t) tint = ColourOf(t) ?? throw new BlockError(ctx.Block, $"{path}.tint", $"\"{t}\" is not a colour: #rrggbb or #rrggbbaa");
        var named = r.Parameters is { Count: > 0 };
        var slot = r.Slot is { } s ? SlotOf(s) : defaultSlot;
        var game = name.StartsWith("game:", StringComparison.Ordinal) ? name[5..] : Guid.TryParse(name, out _) ? name : null;
        if (game != null)
        {
            if (game.Length == 0) throw new BlockError(ctx.Block, path, "\"game:\" needs a name: a template that carries the VFX, a sequence that plays it, or a GUID");
            var parsedGuid = Guid.TryParse(game, out var g) ? (Guid?)g : null;
            Guid? copyBase = null;
            if (parsedGuid is { } pg)
            {
                var declared = ctx.Mod.Authored.ResourceCopies.Values.FirstOrDefault(c => c.Guid == pg && c.Type == ResourceCopies.VfxType);
                if (declared.Base != Guid.Empty) copyBase = declared.Base;
                else if (!Lowered._bootLowering) copyBase = VfxLayouts.BaseOf(pg);
            }
            if (copyBase != null)
                ctx.Need(ClientsLevel.Mod, path, $"\"{name}\" is a copied game VFX, which has to be on every player's game: the server does not send resource copies");
            else
                ctx.Need(ClientsLevel.Kiln, path, "new data that names a VFX has to reach the players' games: Kiln clients get it from the server");
            return LowerGameOrCopy(ctx, r, path, game, parsedGuid, parsedGuid is null ? game : null, slot, tint, named, radius, copyBase);
        }
        if (TryResolveCopiedVfx(ctx, name, out var copied))
        {
            if (string.Equals(copied.Owner, ctx.Mod.Id, StringComparison.Ordinal) &&
                ctx.Mod.Authored.Handles.TryGetValue(copied.Local, out var clash) && clash is BlockHandle<VfxBlock>)
                throw new BlockError(ctx.Block, path, $"\"{name}\" is both a VfxBlock and a resourceCopy in {copied.Owner}; rename one so they do not share one VFX GUID");
            ctx.Need(ClientsLevel.Mod, path, $"\"{name}\" is a copied game VFX, which has to be on every player's game: the server does not send resource copies");
            var text = copied.Owner == ctx.Mod.Id ? copied.Local : $"{copied.Owner}:{copied.Local}";
            return LowerGameOrCopy(ctx, r, path, text, copied.Guid, null, slot, tint, named, radius, copied.Base);
        }
        var handle = ctx.Find(name, path);
        if (handle is BlockHandle<VfxBlock> v)
        {
            ctx.Need(ClientsLevel.Mod, path, $"\"{name}\" is a new VFX, which has to be on every player's game: the server does not send assets");
            // what its carrier's id follows from: the same however the reference was written
            var text = v.Mod == ctx.Mod.Id ? v.Name : $"{v.Mod}:{v.Name}";
            // Every Kiln VFX has the same parameters, so their block is known here, on a server too. Tint and size are its color and size.
            var values = BlockValues(r);
            var play = values.Count > 0 ? VfxParameterBlock.Of(values, (field, why) => new BlockError(ctx.Block, field == "color" && r.Tint != null ? $"{path}.tint"
                : field == "size" && r.Size != null ? $"{path}.size" : $"{path}.parameters.{field}", why)) : null;
            return new VfxTarget(text, v.Guid, null, v.Block, slot, r.Offset, r.Attach, r.Seconds, ctx.Block, path) { Play = play, Loop = r.Loop };
        }
        if (handle != null) throw new BlockError(ctx.Block, path, $"\"{name}\" is a {handle.BlockType.Name.Replace("Block", "").ToLowerInvariant()}, not a VFX");
        var own = ctx.Mod.Handles.Where(x => x.Value is BlockHandle<VfxBlock>).Select(x => x.Key).Order();
        throw new BlockError(ctx.Block, path, $"no VfxBlock \"{name}\" in this mod; define it first, say \"other-mod:{name}\", or \"game:{name}\" for one of the game's; there are: {string.Join(", ", own)}");
    }

    private static VfxTarget LowerGameOrCopy(BlockContext ctx, VfxRef r, string path, string text, Guid? known, string? gameName, Slot slot, Color? tint, bool named, float? radius, Guid? copyBase)
    {
        var gameParams = named ? Parameters(ctx, r, path) : null;
        var gameSize = r.Size;
        // a game whose data build the catalog is not for (an update Kiln has not caught up with): the VFX plays as the game made it, never with a block
        // laid out from an old layout, which could put a number where a client reads a model
        if (VfxLayouts.Unusable is { } why)
        {
            if (named || tint != null || r.Size != null)
                lock (ctx.Mod.Warnings)
                {
                    var warn = $"block {ctx.Block}: {path}: its parameters, tint and size are left out, and the VFX plays as the game made it: Kiln's catalog of the game's VFX is not used here ({why})";
                    if (!ctx.Mod.Warnings.Contains(warn)) ctx.Mod.Warnings.Add(warn);
                }
            gameParams = null;
            tint = null;
            gameSize = null;
            radius = null;
        }
        float? duration = r.Seconds is { } secs && VfxLayouts.Unusable is null ? (float)secs : null;
        var target = new VfxTarget(text, known, gameName, null, slot, r.Offset, r.Attach, r.Seconds, ctx.Block, path)
        { CopyBase = copyBase, GameParams = gameParams, Tint = tint, Size = gameSize, FillRadius = radius, FillDuration = duration, Loop = r.Loop };
        // a GUID's layout is known now: a wrong name or type is said here, not when content is ready
        if (target.Known is { } g && target.SetsGame) GameBlock(target, g, null, (why) => new BlockError(ctx.Block, $"{path}.parameters", why));
        return target;
    }

    private static bool TryResolveCopiedVfx(BlockContext ctx, string name, out (Guid Guid, Guid Base, string Owner, string Local) copy)
    {
        copy = default;
        var colon = name.IndexOf(':');
        var owner = colon > 0 ? name[..colon] : ctx.Mod.Id;
        var local = colon > 0 ? name[(colon + 1)..] : name;
        if (string.IsNullOrEmpty(owner) || string.IsNullOrEmpty(local)) return false;
        if (!Lowered._bootLowering && ResourceCopies.Find(local, owner) is { Type: ResourceCopies.VfxType } published)
        {
            if (!published.Served && !published.ClientOnly) throw new BlockError(ctx.Block, "vfx", $"{name}: {published.Error}");
            copy = (published.Guid, published.BaseResource, owner, local);
            return true;
        }
        if (string.Equals(owner, ctx.Mod.Id, StringComparison.Ordinal) &&
            ctx.Mod.Authored.ResourceCopies.TryGetValue(local, out var own) &&
            string.Equals(own.Type, ResourceCopies.VfxType, StringComparison.Ordinal))
        {
            copy = (own.Guid, own.Base, owner, local);
            return true;
        }
        if (!Lowered._bootLowering && Blocks.TryFindResourceCopy(owner, local, out var other) &&
            string.Equals(other.Type, ResourceCopies.VfxType, StringComparison.Ordinal))
        {
            copy = (other.Guid, other.Base, owner, local);
            return true;
        }
        return false;
    }

    // Fresh offsets start at zero. Replacing a clone's existing offset must also clear inherited coordinates.
    private static void Offset(JsonObject into, string path, Vector3 v, bool replace = false)
    {
        if (replace || v.X != 0) into[$"{path}.x"] = v.X;
        if (replace || v.Y != 0) into[$"{path}.y"] = v.Y;
        if (replace || v.Z != 0) into[$"{path}.z"] = v.Z;
    }

    // Both the start block in game data and PlayOn use the same named values, including the shorthand overrides.
    internal static Dictionary<string, VfxValue> BlockValues(VfxRef r)
    {
        var values = new Dictionary<string, VfxValue>(r.Parameters ?? []);
        if (r.Tint is { } tint) values["color"] = tint;
        if (r.Size is { } size) values["size"] = size;
        return values;
    }

    /// <summary>The block a target writes when its VFX's GUID is known now: a Kiln VFX's, or a game VFX's laid out by its layout. Null: none, or not known until content is ready.</summary>
    private static uint[]? BlockNow(BlockContext ctx, VfxTarget v)
    {
        if (v.Play is { } play) return play;
        if (v.Known is not { } g || !v.HasBlock) return null;
        return GameBlock(v, g, null, why => new BlockError(ctx.Block, $"{v.Path}.parameters", why));
    }

    /// <summary>A game VFX's block with what the reference sets: over <paramref name="start"/> (the template's own block the name stands for), else over the VFX's defaults.</summary>
    internal static uint[] GameBlock(VfxTarget v, Guid vfx, uint[]? start, Func<string, Exception> error)
    {
        var layout = Kiln.Vfx.Layout(VfxId.Of(v.CopyBase ?? vfx));
        // a zone's radius only: a VFX with no parameters reads no block, and the template's own (or none) stands
        if (layout == null && !v.SetsGame) return start is { Length: VfxLayout.Words } kept ? kept : new uint[VfxLayout.Words];
        if (layout == null) throw error(VfxLayouts.Unknown($"game VFX {vfx} (\"{v.Text}\")") + ": leave them out, or pick one of Vfx.GameLayouts");
        if (Refusal(layout) is { } refused) throw error(refused);
        var values = new VfxParams();
        if (v.GameParams != null) values.Items.AddRange(v.GameParams.Items);
        if (v.Tint is { } tint)
            values.Set(layout.TintParameter?.Name ?? throw error($"{layout.DisplayName} has no colour to tint; it has {layout.Describe()}"), tint);
        if (v.Size is { } size)
            values.Set(layout.SizeParameter?.Name ?? throw error($"{layout.DisplayName} has no size parameter; it has {layout.Describe()}"), size);
        if (v.FillRadius is { } radius && layout.Find("radius") is { Type: VfxParameterType.Float } && values.Items.All(x => x.Hash != VfxParam.Fnv1a("radius")))
            values.Set("radius", radius);
        if (v.FillDuration is { } duration && layout.Find("duration") is { Type: VfxParameterType.Float } && values.Items.All(x => x.Hash != VfxParam.Fnv1a("duration")))
            values.Set("duration", duration);
        try
        {
            return start is { Length: VfxLayout.Words } own ? layout.Apply(own, values) : layout.Block(values);
        }
        catch (ArgumentException e)
        {
            throw error(e.Message);
        }
    }

    /// <summary>The VFX draws at a radius of its own: a game VFX whose layout (by its GUID, or by the template the catalog says carries it) has a number
    /// parameter <c>radius</c>. A Kiln VFX, or a game VFX Kiln has no layout for, does not (a zone shows copies of it instead). Since 0.2.0-dev.32.37.</summary>
    internal static bool DrawsAtRadius(VfxTarget v)
    {
        if (v.Block != null) return false;
        var layout = v.Known is { } g ? Kiln.Vfx.Layout(VfxId.Of(v.CopyBase ?? g))
            : v.GameName is { } name ? VfxLayouts.Game.FirstOrDefault(l => string.Equals(l.CarrierTemplate, name, StringComparison.Ordinal)) : null;
        return layout?.Find("radius") is { Type: VfxParameterType.Float };
    }

    /// <summary>Why Kiln won't write a block of its own for this VFX, or null. A VFX that takes a model, a mesh or a joint collection has them twice: their GUIDs in
    /// the block and the loaded references beside it in the game's parameter component, which Kiln's components start without; what a client does with a block
    /// whose references are missing is not known, so Kiln writes none (since 0.2.0-dev.32.37).</summary>
    internal static string? Refusal(VfxLayout layout) => VfxLayouts.Refusal(layout);

    /// <summary>A game VFX's block once its name says which VFX it is; null with <paramref name="problem"/> when it can't be laid out, and the caller then shows
    /// nothing in its place (no block from a guess: the reference is reported, and the VFX left out).</summary>
    private static uint[]? LateBlock(VfxTarget v, VfxResolved r, out string? problem)
    {
        problem = null;
        try
        {
            return GameBlock(v, r.Vfx, r.Parameters, why => new ArgumentException(why));
        }
        catch (ArgumentException e)
        {
            problem = e.Message;
            return null;
        }
    }

    /// <summary>The fields of a generated sequence that make its <paramref name="index"/>-th VFX event play this one. A game VFX has its GUID later.</summary>
    /// <param name="ctx">The block being compiled.</param>
    /// <param name="v">The VFX the event plays.</param>
    /// <param name="sequence">The generated sequence's field prefix.</param>
    /// <param name="index">Which VFX event of the sequence (the first by default).</param>
    /// <param name="time">Seconds into the sequence; null: when the event already plays.</param>
    public static JsonObject Notifier(BlockContext ctx, VfxTarget v, string sequence, int index = 0, double? time = null)
    {
        var at = $"events[VfxNotifierEvent#{index}]";
        var fields = new JsonObject { [$"{at}.slot"] = v.Slot.ToString(), [$"{at}.attach"] = v.Attach };
        if (time is { } t) fields[$"{at}.time"] = t;
        Offset(fields, $"{at}.notifierOffset.localOffset", v.Offset);
        if (BlockNow(ctx, v) is { } play)
        {
            fields[$"{at}.hasVfxParameters"] = true;
            for (var i = 0; i < play.Length; i++) fields[$"{at}.vfxParameters.parameters.data[{i}]"] = play[i];
        }
        if (v.Known is { } g) fields[$"{at}.vfx"] = g.ToString();
        else
        {
            // until the name is known it shows nothing, rather than the event's own VFX in another's place
            fields[$"{at}.vfx"] = "none";
            ctx.Low!.Late(v, "sequences", sequence, (rules, r) =>
            {
                // Every event of the game has parameters. A VFX named after a template or sequence takes that one's (with what the reference sets over it);
                // without any it plays its own defaults.
                string? problem = null;
                var p = v.HasBlock ? LateBlock(v, r, out problem) : r.Parameters;
                if (problem != null)
                {
                    rules[$"{at}.hasVfxParameters"] = false;
                    throw new ArgumentException(problem);   // the event stays "none"
                }
                rules[$"{at}.vfx"] = r.Vfx.ToString();
                if (p is not null)
                {
                    rules[$"{at}.hasVfxParameters"] = true;
                    for (var i = 0; i < p.Length; i++) rules[$"{at}.vfxParameters.parameters.data[{i}]"] = p[i];
                }
                else rules[$"{at}.hasVfxParameters"] = false;
            });
        }
        return fields;
    }

    /// <summary>The fields of a generated template that make its VFX component play this one, while the entity lives. With a block (since 0.2.0-dev.32.37)
    /// the template gets the game's two parameter components, which <paramref name="add"/> collects for the clone's <c>addComponents</c>: the template's block
    /// (what every client starts the VFX with) and the entity's own (<c>Vfx.SetParameters(EntityId, ...)</c> changes one entity's), both the same block.</summary>
    public static JsonObject Component(BlockContext ctx, VfxTarget v, string template, ICollection<string>? add = null, bool replaceOffset = false)
    {
        var withBlock = v.HasBlock;
        if (withBlock && add == null)
            throw new BlockError(ctx.Block, $"{v.Path}.parameters", "a VFX that this entity carries can't take parameters (its template takes no parameter component here): leave them out, or put the VFX on an effect, a cast, a status, a projectile or a prop");
        var fields = new JsonObject { ["VfxComponent.slot"] = v.Slot.ToString() };
        Offset(fields, "VfxComponent.attachmentOffset.localOffset", v.Offset, replaceOffset);
        if (withBlock) BlockComponents(fields, add!);
        if (BlockNow(ctx, v) is { } play) Words(fields, play);
        if (v.Known is { } g) fields["VfxComponentResource.vfx"] = g.ToString();
        else
        {
            fields["VfxComponentResource.vfx"] = "none";
            ctx.Low!.Late(v, "templates", template, (rules, r) =>
            {
                // the block starts from the template the name stands for, when it has one: the game tunes its VFX there
                if (withBlock)
                {
                    // the template stays without a VFX ("none") rather than one with a block Kiln could not lay out
                    Words(rules, LateBlock(v, r, out var problem) ?? throw new ArgumentException(problem));
                }
                rules["VfxComponentResource.vfx"] = r.Vfx.ToString();
            });
        }
        return fields;
    }

    private static readonly string[] BlockComponentNames = [Kiln.Vfx.TemplateParametersComponent, Kiln.Vfx.EntityParametersComponent];

    // The two parameter components, and the entity's set to be used.
    private static void BlockComponents(JsonObject fields, ICollection<string> add)
    {
        foreach (var c in BlockComponentNames)
            if (!add.Contains(c)) add.Add(c);
        fields[$"{Kiln.Vfx.EntityParametersComponent}.useVfxDefaultParameters"] = false;
    }

    // Both parameter components' words: the template's and the entity's.
    private static void Words(JsonObject into, uint[] block)
    {
        for (var i = 0; i < block.Length; i++)
        {
            into[$"{Kiln.Vfx.TemplateParametersComponent}.parameters.data[{i}]"] = block[i];
            into[$"{Kiln.Vfx.EntityParametersComponent}.parameters.data[{i}]"] = block[i];
        }
    }

    /// <summary>A row of a status's <c>whileApplied</c> or <c>onCreate</c>. A field a row does not say is zero, so it says the rotation. The game gives these rows no default
    /// parameters, so a game VFX takes those of the template or sequence it is named after.</summary>
    public static JsonObject BuffEntry(BlockContext ctx, VfxTarget v, string buff, bool onCreate = false)
    {
        var row = new JsonObject { ["slot"] = v.Slot.ToString(), ["offset.orientationOffset.w"] = 1 };
        Offset(row, "offset.localOffset", v.Offset);
        if (onCreate) row["attach"] = v.Attach;
        if (BlockNow(ctx, v) is { } play)
        {
            if (onCreate) row["hasVfxParameters"] = true;
            for (var i = 0; i < play.Length; i++)
                if (play[i] != 0) row[$"parameters.data[{i}]"] = play[i];
        }
        if (v.Known is { } g) row["vfx"] = g.ToString();
        else
            ctx.Low!.Late(v, "buffs", buff, (_, r) =>
            {
                string? problem = null;
                var p = v.HasBlock ? LateBlock(v, r, out problem) : r.Parameters;
                if (problem != null) throw new ArgumentException(problem);   // the row names no VFX
                row["vfx"] = r.Vfx.ToString();
                if (p is null) return;
                if (onCreate) row["hasVfxParameters"] = true;
                for (var i = 0; i < p.Length; i++)
                    if (p[i] != 0) row[$"parameters.data[{i}]"] = p[i];
            });
        return row;
    }

    /// <summary>The hidden template that carries this VFX: spawned by a program, it plays for as long as it lives, and it lives as long as the VFX takes. One per VFX, offset, time
    /// and block, in the mod that uses it. The game's own pattern, and so what a joiner, range and replication already handle. With a block (parameters, a tint, a size, a zone's
    /// radius; since 0.2.0-dev.32.37) the carrier gets the game's parameter components, so every client starts the VFX with it.</summary>
    public static Guid Carrier(BlockContext ctx, VfxTarget v)
    {
        double seconds;
        if (v.Seconds is { } said) seconds = said;
        else if (v.Block is { } block)
        {
            var (stop, loops) = VfxTiming.Of(block, VfxParameterBlock.Speed(v.Play));
            if (loops)
                throw new BlockError(ctx.Block, v.Path, $"\"{v.Text}\" runs until it is stopped, and nothing stops what an effect spawns: give its particles and light an end, say how long with Seconds, or put it on a status");
            seconds = stop;
        }
        else seconds = GameCarrierSeconds;
        seconds = Math.Max(seconds, ShortestCarrier);

        var mod = ctx.Mod.Id;
        var key = $"vfx.{v.Text}.{v.Offset.X:0.###}.{v.Offset.Y:0.###}.{v.Offset.Z:0.###}.{seconds:0.###}";
        var withBlock = v.HasBlock;
        if (withBlock) key += "." + BlockKey(v);
        var guid = BlockIds.Derive(mod, "template", key);
        var name = $"{mod}.{new string(key.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '-').ToArray())}";
        var low = ctx.Low!;
        var fields = new JsonObject { ["LifeTime.lifeTime"] = seconds };
        Offset(fields, "VfxComponent.attachmentOffset.localOffset", v.Offset);
        // the base's own VFX must never show in this one's place
        fields["VfxComponentResource.vfx"] = v.Known?.ToString() ?? "none";
        List<string>? add = null;
        if (withBlock)
        {
            add = [];
            BlockComponents(fields, add);
            if (BlockNow(ctx, v) is { } play) Words(fields, play);
        }
        low.Carrier(guid, name, CarrierBase, fields, add);
        if (v.GameName != null)
            low.Late(v, "templates", name, (rules, r) =>
            {
                // the carrier stays without a VFX ("none") rather than one with a block Kiln could not lay out
                if (withBlock) Words(rules, LateBlock(v, r, out var problem) ?? throw new ArgumentException(problem));
                rules["VfxComponentResource.vfx"] = r.Vfx.ToString();
                if (v.Seconds == null && r.Seconds is { } own) rules["LifeTime.lifeTime"] = Math.Max(own, ShortestCarrier);
            });
        return guid;
    }

    // What sets a carrier's block apart, for its id: a short hash of what the reference sets.
    private static string BlockKey(VfxTarget v)
    {
        var text = new System.Text.StringBuilder();
        if (v.Play is { } play) text.AppendJoin(',', play);
        foreach (var p in v.GameParams?.Items ?? []) text.Append($";{p.Hash:x8}:{p.Type:x8}:{Convert.ToHexString(p.Data)}");
        text.Append($";t{v.Tint};s{v.Size};r{v.FillRadius}");
        if (v.FillDuration is { } d) text.Append($";d{d}");
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())))[..10].ToLowerInvariant();
    }

    /// <summary>A game VFX by name, on the thread that may read the game's data (a tick): a template that carries it, or a sequence that plays it. Null: the game has no such thing.</summary>
    public static VfxResolved? ResolveGame(string name)
    {
        var id = VfxId.Game(name).Guid;
        if (id == Guid.Empty) return null;
        uint[]? parameters = null;
        double? seconds = null;
        var template = Content.Templates.Get(name);
        if (template != null)
        {
            parameters = Words(() => template.GetJson("VfxParametersTemplateComponent.parameters.data")?["value"]);
            try { seconds = template.GetNumber("LifeTime.lifeTime"); }
            catch (Exception e) when (e is KeyNotFoundException or ArgumentException or InvalidOperationException) { seconds = null; }
        }
        else if (Content.Sequences.Get(name) is { } sequence)
            parameters = Words(() => sequence.GetJson("events[VfxNotifierEvent#0].vfxParameters.parameters.data")?["value"]);
        return new VfxResolved(id, parameters, seconds);
    }

    /// <summary>The parameters as the reference names them (laid out once the VFX's layout is known), or what is wrong by name.</summary>
    public static VfxParams Parameters(BlockContext ctx, VfxRef r, string path)
    {
        var all = new VfxParams();
        foreach (var (name, value) in r.Parameters ?? [])
        {
            if (string.IsNullOrWhiteSpace(name)) throw new BlockError(ctx.Block, $"{path}.parameters", "a parameter needs a name");
            var at = $"{path}.parameters.{name}";
            switch (value.Value)
            {
                case float f: all.Set(name, f); break;
                case int i: all.Set(name, i); break;
                case Vector3 x: all.Set(name, x); break;
                case string s: all.Set(name, ColourOf(s) ?? throw new BlockError(ctx.Block, at, $"\"{s}\" is not a colour: #rrggbb or #rrggbbaa")); break;
                default: throw new BlockError(ctx.Block, at, "a parameter is a number, a colour, three numbers or a whole number");
            }
        }
        return all;
    }

    private static Color? ColourOf(string s)
    {
        var t = s.StartsWith('#') ? s[1..] : s;
        if (t.Length is not (6 or 8) || !t.All(char.IsAsciiHexDigit)) return null;
        byte B(int i) => Convert.ToByte(t.Substring(i, 2), 16);
        return new Color(B(0), B(2), B(4), t.Length == 8 ? B(6) : (byte)255);
    }

    private static uint[]? Words(Func<JsonNode?> read)
    {
        try
        {
            return read() is JsonArray a && a.Count > 0 ? a.Select(x => x?.GetValue<uint>() ?? 0).ToArray() : null;
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException) { return null; }
    }
}

/// <summary>
/// The per-play parameters every Kiln VfxBlock has (KX_* in native/services/vfx/shaders/kiln_vfx_params.h). Five are factors on what the block says:
/// <c>color</c> (a tint, <c>"#rrggbb"</c> or <c>"#rrggbbaa"</c>; alpha multiplies alpha), <c>size</c>, <c>speed</c>, <c>brightness</c> (particles and light), <c>count</c> (burst and rate), each 0 to 16.
/// <c>age</c> (since 1.0; seconds, 0 by default) starts the effect that far into its life: given at the start, not changed afterwards.
/// And, since 0.2.0-dev.33.28, the effect's own numbers <c>number0</c> to <c>number7</c>: any finite number, 0 when not set, with no meaning
/// but what the block's own shader hooks give them.
/// The 64-byte block is the same on every client, so a server lays it out for a sequence or a buff with no VFX of its own.
/// </summary>
public static class VfxParameterBlock
{
    /// <summary>The names, in the block's order.</summary>
    public static readonly IReadOnlyList<string> Names =
        ["color", "size", "speed", "brightness", "count", "age", "number0", "number1", "number2", "number3", "number4", "number5", "number6", "number7"];
    private const uint Magic = 0x4e4c494b;   // KX_MAGIC_VALUE, "KILN"
    private const float MaxFactor = 16, MaxAge = 1_000_000;  // KX_MAX_FACTOR, KX_MAX_AGE: what the modules hold a value to
    private const int Age = 5;
    private const int FirstNumber = 6;       // in Names; its word in the block is NumberWord (KX_NUMBERS)
    private const int NumberWord = 6;

    /// <summary>The defaults: white, all factors 1, and the word that says the block is Kiln's.</summary>
    public static uint[] Defaults()
    {
        var w = new uint[16];
        w[0] = 0xffffffff;
        w[1] = w[2] = w[3] = w[4] = BitConverter.SingleToUInt32Bits(1f);
        w[15] = Magic;
        return w;
    }

    /// <summary>The speed in a block of <see cref="Of"/>, 1 without one.</summary>
    internal static float Speed(uint[]? block) => block is { Length: > 2 } w ? BitConverter.UInt32BitsToSingle(w[2]) : 1;

    /// <summary>The block with these values over the defaults. <paramref name="error"/> makes the exception for a field and what is wrong with it.</summary>
    public static uint[] Of(IReadOnlyDictionary<string, VfxValue> values, Func<string, string, Exception> error)
    {
        var w = Defaults();
        foreach (var (name, value) in values)
        {
            var index = Names.ToList().IndexOf(name);
            if (index < 0) throw error(name, $"a Kiln VFX has no parameter \"{name}\"; there are {string.Join(", ", Names.Take(FirstNumber))} and number0 to number7");
            if (index >= FirstNumber)
            {
                if (value.Value is not float n || !float.IsFinite(n)) throw error(name, "takes a number");
                w[NumberWord + index - FirstNumber] = BitConverter.SingleToUInt32Bits(n);
            }
            else if (index == 0)
            {
                if (value.Value is not string s || ColourWord(s) is not { } c) throw error(name, "takes a colour: \"#rrggbb\" or \"#rrggbbaa\"");
                w[0] = c;
            }
            else if (index == Age)
            {
                if (value.Value is not float a || !float.IsFinite(a) || a < 0)
                    throw error(name, "takes a finite number of seconds >= 0: how far into its life the effect starts");
                if (a > MaxAge)
                    SoftLimits.WarnOnce("VfxParameterBlock.age",
                        () => $"VfxParameterBlock: age {a:G} s exceeds the tested {MaxAge:0} s (long ages lose float32 precision and starter GPU modules clamp at {MaxAge:0} s); keeping requested value");
                w[index] = BitConverter.SingleToUInt32Bits(a);
            }
            else
            {
                if (value.Value is not float f || !float.IsFinite(f) || f < 0 || f > MaxFactor) throw error(name, $"takes a number from 0 to {MaxFactor}: it multiplies what the block says");
                w[index] = BitConverter.SingleToUInt32Bits(f);
            }
        }
        return w;
    }

    // RGBA8 as the game stores a colour parameter: red in the low byte.
    private static uint? ColourWord(string s)
    {
        var t = s.StartsWith('#') ? s[1..] : s;
        if (t.Length is not (6 or 8) || !t.All(char.IsAsciiHexDigit)) return null;
        uint B(int i) => Convert.ToUInt32(t.Substring(i, 2), 16);
        return B(0) | B(2) << 8 | B(4) << 16 | (t.Length == 8 ? B(6) : 255u) << 24;
    }
}

/// <summary>How long a block runs: the builder's rule (native/services/vfx/cook/build.cpp), since a server has to know it with no builder and no VFX.</summary>
internal static class VfxTiming
{
    private const int MaxSpawnsPerTick = 64;
    private const float BurstDuration = 0.001f, TicksPerSecond = 60;

    /// <summary>Seconds until a one-shot, played at <paramref name="speed"/>, has spawned everything and the last particle is gone. Loops: it runs until stopped.</summary>
    public static (double Seconds, bool Loops) Of(VfxBlock block, float speed = 1)
    {
        var (length, loops) = Length(block);
        return (length.At(speed), loops);
    }

    /// <summary>The same for a play at any speed.</summary>
    public static (VfxLength Length, bool Loops) Length(VfxBlock block)
    {
        var stop = 0f;
        // of the emitters on the play's clock (ParticleTime.Speed): the longest delay and duration at speed 1, and the longest rest
        float emission = 0, after = 0;
        var loops = false;
        var particles = block.Particles ?? [];
        foreach (var p in particles)
        {
            var rate = p.Rate ?? 0;
            var duration = p.Duration ?? 0;
            if (p.Loop == true || (duration <= 0 && rate > 0))
            {
                loops = true;
                continue;
            }
            if (rate <= 0 && duration <= 0) duration = BurstDuration;
            var spawning = MathF.Ceiling((float)(p.Burst ?? 0) * 16 / MaxSpawnsPerTick) / TicksPerSecond;
            var life = p.Lifetime?.Max ?? 1;
            if (p.Time == ParticleTime.Speed)
            {
                emission = Math.Max(emission, (p.Delay ?? 0) + duration);
                after = Math.Max(after, spawning + life);
            }
            else stop = Math.Max(stop, (p.Delay ?? 0) + duration + spawning + life);
        }
        if (block.Light is { } light)
        {
            if (light.Lifetime is > 0) stop = Math.Max(stop, light.Lifetime.Value);
            else if (particles.Count == 0) loops = true;
        }
        // cook/build.cpp: a decal without a lifetime lasts as long as its effect, so with nothing else that ends it the effect runs until stopped
        foreach (var decal in block.Decals ?? [])
        {
            if (decal.Lifetime is > 0) stop = Math.Max(stop, decal.Lifetime.Value);
            else if (particles.Count == 0 && block.Light?.Lifetime is not > 0) loops = true;
        }
        return (new(stop, emission, after), loops);
    }
}
