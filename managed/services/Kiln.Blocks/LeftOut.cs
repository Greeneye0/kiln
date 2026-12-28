// SPDX-License-Identifier: MIT
// One bad block doesn't take the mod with it (0.2.0-dev.33.31). A block that is broken is left out with what really needs
// it: a data block says so in kiln.log, and code that names such a block gets a handle that says it was left out instead
// of an exception out of OnLoad. "Left out because broken" is a list of its own (ModBlocks.Broken), so that a block left
// out on purpose can be another list beside it.

namespace Kiln;

/// <summary>A block Kiln left out because it is broken.</summary>
/// <param name="Label">"effect frost", "creature fox": how the log names it.</param>
/// <param name="Why">What is wrong, in the words of its <see cref="BlockError"/>.</param>
/// <param name="Needs">The block this one was left out for: a name of the same mod, "mod:name" of another; null: it is
/// broken itself.</param>
internal sealed record BrokenBlock(string Label, string Why, string? Needs);

internal static class LeftOutBlocks
{
    /// <summary>The kinds whose handle is a plain <see cref="BlockHandle{T}"/>: one can stand for a block that isn't
    /// there. A kind with a handle type of its own is listed in <see cref="StandIn{T}"/> or not at all.</summary>
    internal static readonly HashSet<Type> Plain =
    [
        typeof(AbilityBlock), typeof(AIBlock), typeof(AnimationBlock), typeof(ArmorBlock), typeof(AttackBlock), typeof(BeardBlock),
        typeof(BedBlock), typeof(BehaviourBlock), typeof(BodyBlock), typeof(BodyPartBlock), typeof(BodyPlaceBlock), typeof(BodyRegionBlock), typeof(CharacterColorBlock),
        typeof(CharacterPresetBlock), typeof(ContainerBlock), typeof(CosmeticBlock), typeof(DoorBlock), typeof(EffectBlock),
        typeof(GameFurnitureBlock), typeof(HairBlock), typeof(HudLineBlock), typeof(ItemBlock), typeof(KeyBindingBlock), typeof(NpcMotionsBlock),
        typeof(PerkBlock), typeof(PetBlock), typeof(PropBlock), typeof(RarityRollBlock), typeof(RarityUpgradeBlock),
        typeof(RecipeBlock), typeof(RoutineBlock), typeof(RuleBlock), typeof(ScreenEffectBlock), typeof(SeatBlock),
        typeof(SoundBlock), typeof(StatusBlock), typeof(StrengthBlock), typeof(SurfaceBlock), typeof(TalentBlock),
        typeof(TalentTreeBlock), typeof(TamingBlock), typeof(TerrainBrushBlock), typeof(TriggerBlock), typeof(WandBlock),
        typeof(WeaponBlock), typeof(WindowBlock),
    ];

    /// <summary>The handle code gets for a block that was left out, of the type <see cref="Blocks.Define{T}"/> promises
    /// for its kind. It has the ids the block has when it is there (<see cref="IdentityOf"/>): what a mod keeps or compares
    /// by them goes on matching, and an id of 0 would be every empty slot's. Null: a kind whose handle can't stand for a
    /// block that isn't there, and its Define throws.</summary>
    internal static BlockHandle<T>? StandIn<T>(ModBlocks ledger, string name, T block, string why) where T : class, IBlock
    {
        if (IdentityOf(ledger, name, block) is not var (guid, game)) return null;
        var mod = ledger.Id;
        BlockHandle? handle = (IBlock)block switch
        {
            SpellBlock s => new SpellHandle(mod, name, guid, game, s, EternalOf(mod, name, s)) { LeftOut = why },
            CreatureBlock c => new CreatureHandle(mod, name, guid, game, c, new NpcCreature
            {
                Mod = mod, Name = name, Variant = $"{mod}:{name}", Template = game, Owner = default,
                TemplateGuid = OwnBody(ledger, c) ? guid : Guid.Empty,
            }) { LeftOut = why },
            NpcBlock n => new NpcHandle(mod, name, guid, game, n,
                System.Collections.Frozen.FrozenDictionary<string, BodyAttachmentPoint>.Empty, null) { LeftOut = why },
            VfxBlock v => new VfxBlockHandle(mod, name, guid, v, VfxBlockStatus.NotHere) { LeftOut = why },
            MaterialBlock m => new MaterialBlockHandle(mod, name, guid, m, VfxBlockStatus.NotHere) { LeftOut = why },
            _ => Plain.Contains(block.GetType()) ? new BlockHandle<T>(mod, name, guid, game, block) { LeftOut = why } : null,
        };
        return handle as BlockHandle<T>;
    }

    /// <summary>The GUID and the game name each kind's compiler gives its handle, without compiling (LeftOutIdentityTests holds
    /// the two together, kind by kind). One name differs on purpose: a creature on a game body has that game creature's
    /// template as its name, and one that was left out must not name the game's. Null: a kind with no stand-in.</summary>
    internal static (Guid Guid, string Game)? IdentityOf(ModBlocks ledger, string name, IBlock block)
    {
        var mod = ledger.Id;
        string dotted = $"{mod}.{name}", colon = $"{mod}:{name}";
        Guid Of(string kind, string? was = null) => BlockIds.Derive(mod, kind, was ?? name);
        string Key(string? was) => $"{mod}:{was ?? name}";
        return block switch
        {
            // items: the item registry's id is what saves hold
            SpellBlock b => (Of("item", b.Was), dotted),
            ItemBlock b => (b.Identity?.Guid ?? Of("item", b.Was), dotted),
            TerrainBrushBlock b => (b.Identity?.Guid ?? Of("item", b.Was), dotted),
            WeaponBlock b => (Of("item", b.Was), dotted),
            WandBlock b => (Of("item", b.Was), dotted),
            ArmorBlock b => (Of("item", b.Was), dotted),
            CosmeticBlock b => (Of("item", b.Was), dotted),
            HairBlock b => (Of("item", b.Was), dotted),
            BeardBlock b => (Of("item", b.Was), dotted),
            BodyPartBlock b => (Of("item", b.Was), dotted),
            PropBlock b => (Of("item", b.Was), dotted),  // and doors, beds, seats, containers
            RecipeBlock b => (b.Identity?.Guid ?? Of("recipe", $"recipes/{name}"), dotted),
            // what runs on a character
            EffectBlock => (Of("effect"), name),
            StatusBlock b => (Of("buff", b.Was), dotted),
            PerkBlock b => (Of("perk", b.Was), dotted),
            AbilityBlock b => (Of("ability", b.Was), Key(b.Was)),
            TriggerBlock b => (Of("trigger", b.Was), name),
            TalentBlock b => (Of("talent", b.Was), b.Game is null ? name : dotted),
            TalentTreeBlock b => (Of("tree", b.Was), Key(b.Was)),
            // creatures
            CreatureBlock b => (Of(OwnBody(ledger, b) ? "template" : "creature", b.Was), dotted),
            NpcBlock b => (Of("npc", b.Was), $"Kiln_{mod}_{b.Was ?? name}"),
            BodyBlock => (Of("body"), dotted),
            NpcMotionsBlock => (Of("npcmotions"), dotted),
            AnimationBlock => (Of("graph"), dotted),
            AIBlock => (Of("ai"), dotted),
            BehaviourBlock => (Of("behaviour"), dotted),
            AttackBlock b => (RuleIds.Derive(mod, "attack", b.Name ?? name), b.Name ?? name),
            RuleBlock b => (RuleIds.Derive(mod, "rule", b.Name ?? name), b.Name ?? name),
            RoutineBlock b => (Of("routine", b.Was), Key(b.Was)),
            PetBlock b => (Of("pet", b.Was), Key(b.Was).ToLowerInvariant()),
            TamingBlock b => (Of("taming", b.Was), Key(b.Was).ToLowerInvariant()),
            // looks, sounds and the screen
            VfxBlock b => (Of("vfx", b.Was), dotted),
            MaterialBlock b => (Guid.TryParse(b.Edits ?? b.Replaces, out var replaced) ? replaced : Of("material", b.Was), dotted),
            ScreenEffectBlock b => (Of("screen", b.Was), dotted),
            SoundBlock => (Compiler.SoundCue(mod, BlocksBridge.ModDirectory(mod), name).Cue, name),
            BodyPlaceBlock b => (Of("body-place", b.Was), Key(b.Was)),
            BodyRegionBlock b => (Of("body-region", b.Was), Key(b.Was)),
            CharacterColorBlock b => (Of("character-color", b.Was), colon),
            CharacterPresetBlock b => (Of("character-preset", b.Was), colon),
            WindowBlock => (Of("window"), colon),
            HudLineBlock => (Of("hudline"), colon),
            KeyBindingBlock b => (Of("keybinding", b.Was), Key(b.Was)),
            // the rest
            StrengthBlock or SurfaceBlock => (Of("part"), name),
            RarityRollBlock => (Of("rarity-roll"), colon),
            RarityUpgradeBlock => (Of("rarity-upgrade"), colon),
            GameFurnitureBlock => (Of("game-furniture"), colon),
            _ => null,
        };
    }

    /// <summary>A creature on a model of the mod's own has a template of its own, which its saved creatures are kept under. A
    /// body that can't be read is one: a game body is not a block that can be broken.</summary>
    private static bool OwnBody(ModBlocks ledger, CreatureBlock c)
    {
        if (c.Body is not { } body) return true;
        if (body.Name is not { } named) return body.Inline?.Model != null;
        if (Bodies.All.Any(b => b.Key == named)) return false;
        var colon = named.IndexOf(':', StringComparison.Ordinal);
        var handle = colon > 0 ? Blocks.Find(named[(colon + 1)..], named[..colon]) : ledger.TryHandle(named, out var mine) ? mine : null;
        return handle is not BlockHandle<BodyBlock> { Block.Model: null };
    }

    /// <summary>The eternal twin of a left-out spell, by the ids it has when it is there.</summary>
    private static SpellItem? EternalOf(string mod, string name, SpellBlock s)
    {
        if (s.Eternal is not { } e) return null;
        var twin = name + "-eternal";
        return new SpellItem(BlockIds.Derive(mod, "item", $"{s.Was ?? name}-eternal"), $"{mod}.{twin}", $"{mod}:{twin}".ToLowerInvariant(), e.Name ?? "Eternal " + s.Name);
    }

    /// <summary>What a call that needs the block says when its handle is a left-out one's: which block, and why.</summary>
    internal static string Gone(BlockHandle handle) => $"{handle} was left out of this game: {handle.LeftOut}";

    /// <summary>A left-out look on a character: nothing changes on it, and kiln.log says once which block is missing.</summary>
    internal static bool SkipLook(BlockHandle look, string api)
    {
        if (look.LeftOut == null) return false;
        Blocks.WarnOnce($"look\0{look}", $"blocks: {look.Mod}: {api}: {Gone(look)}. The character keeps the look it has");
        return true;
    }

    /// <summary>The broken block at the end of <paramref name="name"/>'s chain of what it needs (itself when it is one).</summary>
    internal static string RootOf(ModBlocks mod, string name)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (mod.Broken.TryGetValue(name, out var b) && b.Needs is { } needs && mod.Broken.ContainsKey(needs) && seen.Add(name)) name = needs;
        return name;
    }

    /// <summary>After a data pass: one line for each block that is broken itself, with everything that went with it (what
    /// code defined before the pass too).</summary>
    /// <param name="failed">The pass's blocks that did not compile, in file order, each with its error line.</param>
    internal static void Say(ModBlocks mod, List<(string Name, string Message)> failed)
    {
        var here = failed.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var (name, message) in failed)
        {
            var root = RootOf(mod, name);
            if (root != name && here.Contains(root)) continue;  // said with the block it needs
            var with = mod.Broken.Where(x => x.Key != name && RootOf(mod, x.Key) == name).Select(x => x.Value.Label).Order(StringComparer.Ordinal).ToList();
            BlocksBridge.Log(LogLevel.Error, $"blocks: {mod.Id}: {message}" + (with.Count > 0 ? $"; left out with it: {string.Join(", ", with)}" : ""));
        }
    }
}
