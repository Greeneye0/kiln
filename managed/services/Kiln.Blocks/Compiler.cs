// SPDX-License-Identifier: MIT
// Block -> what the services take. Which game resource each block starts from is chosen here, never by the author:
//   SpellBlock    ItemInfo: the look's spell item; ActorSequenceResource: the CastAnimation's, cloned only with ReleaseAt
//   ProjectileBlock  TemplateResource: ProjectileLook.Projectile (the game's projectile program stays unless the spell has OnHit or OnCast: on impact it spawns the next template)
//   the impact    TemplateResource: ProjectileLook.Impact, keeping its VFX and sound, running a generated program
//   StatusBlock   BuffType: the look's starter (icon, body effect; without one: StatusLook.Blessing for a buff, StatusLook.Timer for a debuff), running a generated program
//   item blocks   Items/ItemCompiler.cs
//   EffectBlock   no resource of its own: statements in the program of whatever triggers it (EffectEmitter)
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>A block while it compiles: resolves references, names what it makes.</summary>
internal sealed class BlockContext(ModBlocks mod, string block)
{
    public ModBlocks Mod { get; } = mod;
    public string Block { get; } = block;
    /// <summary>What this block lowers to, for what a field adds on the way: a VFX's carrier template.</summary>
    public Lowered? Low { get; set; }

    /// <summary>While compiling a spell's delivery, collects its aim demands so they are scoped to the spell's own item
    /// ids on commit instead of casting aim rays for every player in game.</summary>
    internal List<(float Range, bool Ground)>? SpellAimDemands { get; set; }

    internal void WantAim(float range, bool ground = false)
    {
        if (SpellAimDemands is { } scoped) scoped.Add((range, ground));
        else AimCache.Want(range, ground);
    }

    /// <summary>What is wrong with the block but loaded in 0.2.0-dev.30.6 without harm: it still loads, as it did then, and says so in
    /// one warning when it is committed (BlockCompat). <c>kiln lint</c> and the schema report each as an error.</summary>
    public List<(string Field, string Problem)> Tolerated { get; } = new();

    /// <summary>Notes a field that loaded in 0.2.0-dev.30.6 and still loads, as it did then. <paramref name="problem"/>: what is wrong,
    /// and what the value does.</summary>
    public void Tolerate(string field, string problem) => Tolerated.Add((field, problem));

    /// <summary>Values outside what is known to work: the block loads as asked, and says so once per mod when committed.</summary>
    public List<(string Field, string Note)> Warnings { get; } = new();

    /// <summary>Notes a value outside what is known to work; the block loads as asked.</summary>
    public void Warn(string field, string note) => Warnings.Add((field, note));

    public EffectBlock Effect(EffectRef r, string path)
    {
        if (r.Name == null) return r.Inline!;
        var handle = Lookup(r.Name, path);
        return (handle as BlockHandle<EffectBlock>)?.Block
               ?? throw new BlockError(Block, path, $"\"{r.Name}\" is a {handle.BlockType.Name}, not an effect");
    }

    public (Guid Guid, double Seconds) Status(StatusRef r, string path)
    {
        if (r.Name == null)
        {
            var name = $"{Block.Split(' ')[^1]}.{path}".Replace('[', '.').Replace("]", "");
            // an effect compiles once where it is defined and once where it is used
            if (Mod.Handles.TryGetValue(name, out var known) && ReferenceEquals((known as BlockHandle<StatusBlock>)?.Block, r.Inline)) return (known.Guid, r.Inline!.Seconds);
            var h = Compiler.Define(Mod, name, r.Inline!);
            return (h.Guid, r.Inline!.Seconds);
        }
        var handle = Lookup(r.Name, path) as BlockHandle<StatusBlock>
                     ?? throw new BlockError(Block, path, $"\"{r.Name}\" is not a status");
        return (handle.Guid, handle.Block.Seconds);
    }

    /// <summary>A program's variable for a status: a block's, a game status's by its GUID, or by its <c>GameBuffs</c> id, which the running game
    /// turns into a GUID when content is ready. <paramref name="seconds"/>: its time, when Kiln knows it.</summary>
    public int StatusVar(ProgramBuilder b, string name, StatusRef r, string path, out double? seconds)
    {
        seconds = null;
        if (r.Name is { } n)
        {
            if (Guid.TryParse(n, out var game)) return b.VGuid(name, ImpactType.Buff, game);
            if (n.StartsWith("0x", StringComparison.Ordinal) || n.StartsWith("buff_", StringComparison.Ordinal))
                return b.VLate(name, ImpactType.Buff, "status", n, Block, path);
        }
        var (guid, own) = Status(r, path);
        seconds = own;
        return b.VGuid(name, ImpactType.Buff, guid);
    }

    /// <summary>Lays a program out. One that waits for the running game is finished by BlockRuntime when content is ready.</summary>
    public (Guid Guid, byte[] Blob) Build(ProgramBuilder b)
    {
        var built = b.Build(Mod.Id);
        KindBudget.Current?.Built(built.Blob.Length);
        if (b.IsLate) Mod.LateBuilders[built.Guid] = b;
        return built;
    }

    /// <summary>The block asks at least this of players' games: the mod's manifest must say so.</summary>
    public void Need(ClientsLevel level, string? path, string why)
    {
        Mod.ManifestClients ??= BlocksBridge.ManifestClients(Mod.Id);
        var have = Mod.ManifestClients switch { "none" => ClientsLevel.None, "mod" => ClientsLevel.Mod, _ => ClientsLevel.Kiln };
        if (have >= level) return;
        var want = level.ToString().ToLowerInvariant();
        throw new BlockError(Block, path, $"mod {Mod.Id} says \"clients\": \"{Mod.ManifestClients}\", and {why}. Set <KilnClients>{want}</KilnClients> in the project (\"clients\": \"{want}\" in kiln.mod.json)");
    }

    /// <summary>The block a field names, compiled now when it waits in a data file.</summary>
    public BlockHandle Named(string name, string path) => Lookup(name, path);

    /// <summary>This mod has a block of that name (no "mod:"): made, waiting in a data file, left out for a mistake, or of its boot
    /// definitions. For a word of Kiln's a mod may have used as a name before.</summary>
    public bool Has(string name)
    {
        if (Mod.TryHandle(name, out _)) return true;
        if (Lowered._bootLowering) return false;  // only what this OnBoot staged before it
        var authored = Mod.Authored;
        return authored.Pending.ContainsKey(name) || authored.Broken.ContainsKey(name) || BootHandles.Find(authored.Id, name) is not null;
    }

    private BlockHandle Lookup(string name, string path)
    {
        if (Lowered._bootLowering) return BootLowering.Reference(Mod, Block, name, path);  // only what this OnBoot staged before it
        var colon = name.IndexOf(':');
        // a product of a kind's plan names another by "consumer-mod:kind-...": staged with it, not published yet
        if (colon > 0 && Mod.StagesFor != null && name.AsSpan(0, colon).SequenceEqual(Mod.Id))
        {
            var local = name[(colon + 1)..];
            if (Mod.Handles.TryGetValue(local, out var staged)) return staged;
            // a product of the plan that is not staged yet: staged now, whatever order the plan lists them in
            if (Mod.Pending.TryGetValue(local, out var product))
            {
                if (!Mod.Compiling.Add(local)) throw new BlockError(Block, path, $"\"{name}\" refers back to itself");
                try { return product(); }
                finally { Mod.Compiling.Remove(local); }
            }
        }
        if (colon > 0)
        {
            if (Blocks.Find(name[(colon + 1)..], name[..colon]) is { } other) return other;
            ThrowIfLeftOut(name, path);
            if (name[..colon] == Mod.Id && Mod.Authored.Pending.TryGetValue(name[(colon + 1)..], out var mine)) return Compile(mine, name[(colon + 1)..], path);
            throw new BlockError(Block, path, $"no block \"{name[(colon + 1)..]}\" in mod {name[..colon]} (is it loaded before this one?)");
        }
        if (Mod.TryHandle(name, out var h)) return h;
        ThrowIfLeftOut(name, path);
        var authored = Mod.Authored;
        if (authored.Pending.TryGetValue(name, out var pending)) return Compile(pending, name, path);
        // a committed boot definition of the mod: in the game since the boot generation, before (and after) its runtime activation
        if (BootHandles.Find(authored.Id, name) is { } boot) return boot;
        throw new BlockError(Block, path, $"no block \"{name}\" in this mod; define it first, or say \"other-mod:{name}\"; there are: {string.Join(", ", Mod.Handles.Keys.Order())}");
    }

    /// <summary>A block of this mod's data files this one names, compiled now: what is wrong with it is why this one can't be.</summary>
    public BlockHandle Compile(Func<BlockHandle> pending, string name, string path)
    {
        var authored = Mod.Authored;
        if (!authored.Compiling.Add(name)) throw new BlockError(Block, path, $"\"{name}\" refers back to itself");
        try { return pending(); }
        catch (Exception e) when (e is ArgumentException or System.Text.Json.JsonException or NotSupportedException or InvalidOperationException or KeyNotFoundException)
        {
            throw new BlockError(Block, path, $"needs \"{name}\", which does not compile: {e.Message}") { Needs = name };
        }
        finally { authored.Compiling.Remove(name); }
    }

    /// <summary>A name that is a left-out block's (bare, "mod:name", or an item's "mod.name"): what names it goes with it.</summary>
    public void ThrowIfLeftOut(string name, string path)
    {
        var colon = name.IndexOf(':');
        var (mod, local) = colon > 0 ? (name[..colon], name[(colon + 1)..])
            : name.StartsWith(Mod.Id + ".", StringComparison.Ordinal) && !Mod.Authored.Broken.ContainsKey(name) ? (Mod.Id, name[(Mod.Id.Length + 1)..])
            : (Mod.Id, name);
        var ledger = mod == Mod.Id ? Mod.Authored : Blocks.AllMods.FirstOrDefault(m => m.Id == mod);
        if (ledger == null || !ledger.Broken.TryGetValue(local, out var broken)) return;
        var needs = mod == Mod.Id ? local : $"{mod}:{local}";
        throw new BlockError(Block, path, $"needs \"{needs}\", which is left out: {broken.Why}") { Needs = needs };
    }
}

internal static partial class Compiler
{
    // The game's damage power: int(int(seed * creep * level + seed) * dmgMod * speedMod), keen::BalancingTable +0 genericWeaponSeed,
    // +0x28 powerCreepWeapon (0x91e9d0). Checked against the running game when content is ready (BlockRuntime). The formulas live
    // in Kiln.Content's GearMath, the one C# solver Content.Gear uses too (G6b): the blocks call it, and these are forwarders only.
    internal static uint Seed => GearMath.Seed;
    internal static float Creep => GearMath.Creep;

    public static int BasePower(int level) => GearMath.BasePower(level);

    /// <summary>The dmgMod that makes a level's power (with speedMod 1) this number, as the tooltip shows it.</summary>
    public static double DmgModFor(int power, int level) => GearMath.DmgModFor(power, level);

    internal static string Label<T>(string name) => $"{typeof(T).Name.Replace("Block", "").ToLowerInvariant()} {name}";

    public static BlockHandle<T> Define<T>(ModBlocks mod, string name, T block) where T : class, IBlock
    {
        // A kind's plan is being staged on this thread: whoever asked (an inline status, a data file's block named for the
        // first time, a closure over the mod's own ledger), the block joins the plan and nothing is committed.
        if (KindTransaction.Current is { } staging) return staging.Define(mod, name, block);
        if (KindApply.NameReserved(mod, name)) throw new BlockError(name, null, "the name belongs to a block kind's pending or applied plan");
        var (handle, low, label) = Lower(mod, name, block);
        low.Commit();
        mod.Broken.TryRemove(name, out _);
        mod.Handles[name] = handle;
        mod.Lowered[name] = low.Json;
        mod.ReportDirty = true;
        BlocksBridge.Log(LogLevel.Info, $"blocks: {mod.Id}: {label} -> {low.Summary()}");
        return (BlockHandle<T>)handle;
    }

    /// <summary>What a block becomes, before anything reaches the game: <see cref="Define{T}"/> without the commit (tests read <see cref="Lowered.Json"/>).</summary>
    internal static (BlockHandle Handle, Lowered Low, string Label) Lower<T>(ModBlocks mod, string name, T block, bool uiGenerated = false) where T : class, IBlock
    {
        var label = Label<T>(name);
        if (!ValidName(name)) throw new BlockError(label, null, "a block name takes letters, digits, '-', '_' and '.'");
        // Check authored names before lowering: a later block (or an ability's Was alias) must not replace an
        // earlier UI-generated ability in the case-insensitive runtime registry.
        if (!uiGenerated)
        {
            if (name.StartsWith("ui-apply.", StringComparison.OrdinalIgnoreCase)) throw new BlockError(label, "name", "ui-apply.* names are reserved for UI actions' hidden abilities");
            if (block is AbilityBlock { Was: { } was } && was.StartsWith("ui-apply.", StringComparison.OrdinalIgnoreCase)) throw new BlockError(label, "was", "ui-apply.* names are reserved for UI actions' hidden abilities");
        }
        AffixNameFree(mod, name, block, label);
        TwinNameFree(mod, name, block, label);
        var ctx = new BlockContext(mod, label);
        // a new item or template is drawn by the player's game; an effect alone is nothing a client sees; a VFX or material asks for more, and says so itself
        if (block is not EffectBlock and not VfxBlock and not MaterialBlock and not AbilityBlock and not TriggerBlock and not MaterialTweakBlock and not StrengthBlock and not SurfaceBlock and not BuildingMaterialBlock and not BuildingMaterialPoolBlock and not TerrainMaterialBlock and not ScreenEffectBlock and not LootTableBlock and not INpcBlock and not IQuestBlock and not IUiBlock and not AffixBlock and not AffixPoolBlock and not RarityRollBlock and not RarityUpgradeBlock and not GameFurnitureBlock and not PetBlock and not TamingBlock and not CharacterColorBlock and not CharacterPresetBlock and not BoneSetBlock and not BoneClipBlock) ctx.Need(ClientsLevel.Kiln, null, "vanilla clients cannot show new items, spells or statuses: Kiln clients then get the definitions from the server");
        var low = new Lowered(mod);
        ctx.Low = low;
        BlockHandle handle = block switch
        {
            EffectBlock e => DefineEffect(ctx, low, name, e),
            CreatureVisualBlock v => DefineCreatureVisual(ctx, low, name, v),
            StatusBlock s => DefineStatus(ctx, low, name, s),
            SpellBlock s => DefineSpell(ctx, low, name, s),
            VfxBlock v => DefineVfx(ctx, low, name, v),
            MaterialBlock m => DefineMaterial(ctx, low, name, m),
            MaterialTweakBlock t => DefineMaterialTweak(ctx, low, name, t),
            BuildingMaterialBlock m => DefineBuildingMaterial(ctx, low, name, m),
            BuildingMaterialPoolBlock p => DefineMaterialPool(ctx, low, name, p),
            ToolMaterialPoolBlock p => DefineToolPool(ctx, low, name, p),
            TerrainBrushBlock b => DefineTerrainBrush(ctx, low, name, b),
            BuildingToolBlock t => DefineBuildingTool(ctx, low, name, t),
            StrengthBlock s => DefineStrength(ctx, low, name, s),
            SurfaceBlock s => DefineSurface(ctx, low, name, s),
            SoundBlock s => DefineSound(ctx, low, name, s),
            AffixBlock a => DefineAffix(ctx, low, name, a),
            AffixPoolBlock p => DefineAffixPool(ctx, low, name, p),
            RoutineBlock r => DefineRoutine(ctx, low, name, r),
            RarityRollBlock r => DefineRarityRoll(ctx, low, name, r),
            RarityUpgradeBlock u => DefineRarityUpgrade(ctx, low, name, u),
            GameFurnitureBlock f => DefineGameFurniture(ctx, low, name, f),
            CharacterColorBlock c => DefineCharacterColor(ctx, low, name, c),
            CharacterPresetBlock p => DefineCharacterPreset(ctx, low, name, p),
            _ => DefineItemBlock(ctx, low, name, block) ?? DefineAbilityBlock(ctx, low, name, block) ?? DefineScreenBlock(ctx, low, name, block) ?? DefineNpcBlock(ctx, low, name, block) ?? DefineQuestBlock(ctx, low, name, block) ?? DefineUiBlock(ctx, low, name, block) ?? DefinePetBlock(ctx, low, name, block) ?? DefineTamingBlock(ctx, low, name, block) ?? DefineBoneBlock(ctx, low, name, block) ?? throw new BlockError(label, null, $"{typeof(T).Name} is not a block Kiln can compile yet"),
        };
        NameItemClass(ctx, low, handle.GameName, block);
        if (block is ITweakable { Tweak.Count: > 0 } tweak)
        {
            var section = block is StatusBlock ? "buffs" : block is PerkBlock ? "perks" : "items";
            low.Tweak(label, section, handle.GameName, tweak.Tweak, block switch
            {
                CosmeticBlock { Slot: CosmeticSlot.Glider } => (ctx, "a cosmetic glider"),
                _ => low.CloakItem ? (ctx, "a cloak") : null,
            });
        }
        if (ctx.Tolerated.Count > 0)
        {
            low.Tolerated.AddRange(ctx.Tolerated);
            var notes = ctx.Tolerated.ToList();
            low.AfterCommit(() => BlockCompat.Warn(mod, label, notes));
        }
        if (ctx.Warnings.Count > 0)
        {
            var notes = ctx.Warnings.ToList();
            low.AfterCommit(() =>
            {
                foreach (var (field, note) in notes)
                {
                    var text = $"{label}, {field}: {note}";
                    lock (mod.Warnings)
                    {
                        if (mod.Warnings.Contains(text)) continue;
                        mod.Warnings.Add(text);
                    }
                    mod.ReportDirty = true;
                    BlocksBridge.Log(LogLevel.Warn, $"blocks: {mod.Id}: {text}");
                }
            });
        }
        return (handle, low, label);
    }

    internal static bool ValidName(string s) => s.Length > 0 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    // ---- effects ------------------------------------------------------------------------------------------------

    private static BlockHandle DefineEffect(BlockContext ctx, Lowered low, string name, EffectBlock e)
    {
        // An effect has no resource of its own. Compiling it once as "on a target" catches what is wrong at the place it was written.
        var check = new ProgramBuilder("check");
        check.BeginCode();
        var em = new EffectEmitter(check, ctx);
        em.OnTarget([e], check.V("target", ImpactType.Entity), "effect");
        low.Json["effect"] = name;
        return new BlockHandle<EffectBlock>(ctx.Mod.Id, name, BlockIds.Derive(ctx.Mod.Id, "effect", name), name, e);
    }

    // ---- statuses -----------------------------------------------------------------------------------------------

    /// <summary>A debuff's <c>color</c>: white, as the game's own debuffs for enemies (Poisoned, Bleeding, the weapons' Burning) have it.</summary>
    internal const uint DebuffColor = 0xFFFFFFFF;

    private static BlockHandle DefineStatus(BlockContext ctx, Lowered low, string name, StatusBlock s)
    {
        if (string.IsNullOrWhiteSpace(s.Name)) throw new BlockError(ctx.Block, "name", "a status needs a name players can read");
        BlockTexts.Check(ctx, s.Texts, s.Description, "a status");
        if (s.While == null && s.Seconds <= 0) throw new BlockError(ctx.Block, "seconds", $"{s.Seconds} must be more than 0");
        // 0.2.0-dev.30.6 refused it only with onTick (the status program's wait); without, nothing reads it
        if (s.TickEvery <= 0 && s.OnTick is { Count: > 0 }) throw new BlockError(ctx.Block, "tickEvery", $"{s.TickEvery} must be more than 0");
        if (s.TickEvery <= 0) ctx.Tolerate("tickEvery", $"{s.TickEvery} must be more than 0; the status has no onTick, so nothing reads it");
        if (s.Seconds < 0) throw new BlockError(ctx.Block, "seconds", $"{s.Seconds} is less than 0");
        var key = s.Was ?? name;
        var guid = BlockIds.Derive(ctx.Mod.Id, "buff", key);
        var game = $"{ctx.Mod.Id}.{name}";
        var aura = StatusVfx(ctx, low, game, s);
        var (controlled, signal) = StatusControlsOf(ctx, low, key, name, s, guid, aura);
        if (ResistOverflow.Adds(controlled.Modifies)) low.AfterCommit(ResistOverflow.Need);
        var (program, blob, _, listing) = EffectEmitter.StatusProgram(ctx, $"{key}.status", controlled, signal);
        low.Program(program, $"{key}.status", blob, listing);
        StatusHooks.Define(ctx, low, key, guid, s);
        if (s.Icon is { } png && png.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            BlockIcons.Own(ctx, low, "buffs", game, Content.Buffs, StatusLook.Of(s).Starter, png, key, "icon");
        else if (s.Icon is { } icon)
        {
            if (!icon.StartsWith("0x", StringComparison.Ordinal) && !icon.StartsWith("buff_", StringComparison.Ordinal))
                throw new BlockError(ctx.Block, "icon", $"\"{icon}\" is not a game status: a GameBuffs constant");
            low.AfterCommit(() => BlockRuntime.AddIcon(ctx.Mod, game, icon, ctx.Block));
        }
        var fields = new JsonObject
        {
            ["defaultLifeTime"] = s.Seconds > 0 ? s.Seconds : PlayerTriggers.WhileSeconds,
            ["slot"] = s.Kind == StatusKind.Buff ? "Buff" : "Debuff",
            ["applyType"] = s.Refreshes ? "ResetTime" : "Replace",
            ["impact"] = program.ToString(),
            // a timed status shows its time in the buff bar; one held by a state has none to show
            ["hideDurationInUi"] = s.Seconds <= 0,
        };
        // No description: none, not the look's (the frost slow's "Reduced Movement Speed."). A loca tag no table has shows as nothing.
        if (string.IsNullOrEmpty(s.Description)) fields["description"] = BlockIds.Derive(ctx.Mod.Id, "text", $"{key}.description").ToString();
        // The health bar over a creature draws a status only when its colour is set, tinted by it (client 0xba64b0 skips a BuffType whose color
        // is 0). The game's own debuffs for players have none and its debuffs for enemies are white; the frost slow and the timer have none,
        // so without this a debuff was on the creature and not on its bar.
        if (s.Kind == StatusKind.Debuff) fields["color"] = DebuffColor;
        // its texts per language (since 0.2.0-dev.33.23): kiln.content shows each player's language, and Name / Description in the others
        low.Clone("buffs", guid, game, StatusLook.Of(s).Starter, fields, s.Name, s.Description, texts: BlockTexts.ForClone(s.Texts));
        if (s.While is { } state) PlayerTriggers.DefineWhile(ctx, low, key, guid, state);
        return new BlockHandle<StatusBlock>(ctx.Mod.Id, name, guid, game, s);
    }

    // ---- spells -------------------------------------------------------------------------------------------------

    /// <summary>The equipment impact a spell with a <see cref="SpellBlock.Bonus"/> names: the staff's (Base_Impact_Equipment, which every staff, wand and
    /// worn item runs). The game's <c>equipment_impacts</c> spawns an item's own impact for each of the player's 11 impact slots, the spell's (slot 10)
    /// while a staff is the weapon in use; a game spell item names none, so its configs reach no attribute (docs/re/combat.md "Equipment impact slots").</summary>
    private const string SpellEquipmentImpact = "item:Weapon_T1_2H_Staff_01";

    /// <summary>A spell's eternal twin is the item <c>&lt;name&gt;-eternal</c> (its GUID from that name): no other block of the mod may have that name, or the two
    /// would be one item. Checked both ways: a block named like a defined spell's twin, and (in <see cref="DefineEternal"/>) a twin named like a defined block.</summary>
    private static void TwinNameFree(ModBlocks mod, string name, IBlock block, string label)
    {
        foreach (var (other, held) in mod.Handles)
            if (held is SpellHandle { Eternal: { } twin } && !string.Equals(other, name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(twin.GameName, $"{mod.Id}.{name}", StringComparison.OrdinalIgnoreCase))
                throw new BlockError(label, "name", $"\"{name}\" is the eternal twin of this mod's spell \"{other}\" (its item {twin.RegistryId}): give this block another name");
    }

    private static BlockHandle DefineSpell(BlockContext ctx, Lowered low, string name, SpellBlock s)
    {
        if (string.IsNullOrWhiteSpace(s.Name)) throw new BlockError(ctx.Block, "name", "a spell needs a name players can read");
        BlockTexts.Check(ctx, s.Texts, s.Description, "a spell");
        if (s.Eternal is { } twinTexts) BlockTexts.Check(ctx, twinTexts.Texts, twinTexts.Description ?? s.Description, "an eternal spell", "eternal.texts");
        if (s.Like is { } likeName && string.IsNullOrWhiteSpace(likeName)) throw new BlockError(ctx.Block, "like", "name the game spell it starts from");
        if (s.Cast == null) throw new BlockError(ctx.Block, "cast", "a spell needs a cast");
        if (s.Delivery == null) throw new BlockError(ctx.Block, "delivery", "a spell needs a delivery (\"game\" keeps the delivery of the game spell it is like)");
        var keeps = s.Delivery is GameDelivery;
        if (keeps && s.Like == null) throw new BlockError(ctx.Block, "delivery", "the game's own delivery is the delivery of the game spell this one is like: give it like");
        if (!keeps && s.Damage != null) throw new BlockError(ctx.Block, "damage", "a spell with a delivery of Kiln's says its damage in the delivery's effects: damage is for a spell that keeps its game spell's delivery");
        MaxHealthShares.Refuse(ctx, s.Damage, "damage");
        var cast = s.Cast;
        if (cast.ManaCost < 0) throw new BlockError(ctx.Block, "cast.manaCost", $"{cast.ManaCost} is less than 0");
        if (cast.StaminaCost < 0) throw new BlockError(ctx.Block, "cast.staminaCost", $"{cast.StaminaCost} is less than 0");
        if (cast.Charges is < 0) throw new BlockError(ctx.Block, "cast.charges", $"{cast.Charges} is less than 0");
        if (cast.ChargeSeconds is { } cs && (!double.IsFinite(cs) || cs < 0)) throw new BlockError(ctx.Block, "cast.chargeSeconds", $"{cs} is no number of seconds (0 or more)");
        if (s.Level is < 1 or > 55) throw new BlockError(ctx.Block, "level", $"{s.Level} is outside the game's item levels 1..55");
        if (s.MaxCharges is < 1 or > 65535) throw new BlockError(ctx.Block, "maxCharges", $"{s.MaxCharges} is outside 1..65535");
        var key = s.Was ?? name;
        var mod = ctx.Mod.Id;

        var spellItem = $"{mod}.{name}";
        var channel = cast.Channel;
        if (channel != null)
        {
            CheckChannel(ctx, s);
            // a held cast is the game's channel spell with a beam of Kiln's (since 0.2.0-dev.32.37, lanes B and C)
            // why: the staff holds a cast only for an item the game's data calls channelled, and that is the channel spell's item, so a
            // held cast's item has to start from it, not from the game spell it would be like
            if (s.Like != null)
                throw new BlockError(ctx.Block, "like", "a held cast's item starts from the game's channel spell (the staff holds a cast only for a channelled item), so it can't be like another game spell: leave like out, or drop cast.channel to build on that spell");
            if (keeps)
                throw new BlockError(ctx.Block, "delivery", "a held cast delivers a beam of Kiln's while it is held, and a game spell's own delivery can't be held: give a beam delivery (\"type\": \"beam\"), or drop cast.channel to keep the game spell's delivery");
            if (cast.ChargeSeconds != null)
                throw new BlockError(ctx.Block, "cast.chargeSeconds", "a held cast's charge time is its channel motion's (the beam comes when that charge is done): leave cast.chargeSeconds out and set the motion's instead (C#: Animation = CastAnimation.Channel with { ChargeSeconds = 0.5 })");
            if (s.Eternal != null)
                throw new BlockError(ctx.Block, "eternal", "a held cast has no eternal twin yet: a twin starts from a game eternal, which the staff does not hold (only the channel spell's item is channelled); leave eternal out, or define a second spell without cast.channel as the eternal one");
        }
        else if (cast.Animation?.Sequence == CastAnimation.Channel.Sequence)
            throw new BlockError(ctx.Block, "cast.animation", "the channel motion is held: say so with cast.channel (its manaPerSecond), and deliver a beam");
        var fatigueOff = channel != null && !ShroudFatigue(ctx, low, channel);
        // like a game channel spell with a delivery of Kiln's: the channel spawns from its own sequence, so its copy launches this spell's projectile
        var channelLike = channel == null && !keeps && s.Like is { } likeSpell && IsGameChannel(likeSpell);
        if (channelLike) CheckChannelLike(ctx, s);
        // The game takes one charge; the rest a cast takes on its way out.
        var onCast = cast.Charges is > 1 ? [.. s.OnCast ?? [], new EffectBlock { On = EffectOn.Caster, TakesCharges = (spellItem, cast.Charges.Value - 1) }] : s.OnCast;
        var spellAim = new List<(float Range, bool Ground)>();
        var priorAim = ctx.SpellAimDemands;
        DeliveryLowered? delivery;
        ctx.SpellAimDemands = spellAim;
        try
        {
            delivery = keeps ? null : LowerDelivery(ctx, low, key, name, s.Delivery, "delivery", onCast, channel: channel != null, volley: (BlockIds.Derive(mod, "item", key), null), ownHits: true);
        }
        finally { ctx.SpellAimDemands = priorAim; }
        if (delivery == null && onCast is { Count: > 0 }) throw new BlockError(ctx.Block, "onCast", "onCast runs in Kiln's delivery: a spell that keeps its game spell's delivery has none");
        var em = delivery?.Emitter;
        var ring = RingOf(ctx, cast, keeps ? null : s.Delivery, s.OnCast, s.Like != null);

        // the item: the game spell it is like, else the look's own spell item, with the rows this spell has. A held cast's is the game's channel spell:
        // the staff's state machine holds a cast only for an item that says it is channelled (its config 0xd2a76272), and that config is the starter's.
        var starter = channel != null ? ChannelStarter : s.Like ?? delivery!.HandItem;
        var itemGuid = BlockIds.Derive(mod, "item", key);
        var game = $"{mod}.{name}";
        var main = em?.PrimaryDamage ?? s.Damage;
        var fields = new Dictionary<string, object>
        {
            ["maxStackSize"] = s.MaxCharges,
            ["itemLevelRange.minLevel"] = s.Level,
            ["itemLevelRange.maxLevel"] = s.Level,
        };
        if (delivery != null) fields["equipment.placedEntityLocalSpawnVelocity.z"] = LaunchSpeed(delivery, channel != null);
        // a Like spell keeps the game spell's damage unless it says its own
        if (delivery != null || s.Damage != null) AddDamageFields(fields, main, s.Level);
        if (s.Rarity is { } rarity) (fields["rarity"], fields["generateRarity"]) = (rarity.ToString(), (object)false);
        var refs = new Dictionary<string, string>();
        if (delivery != null)
        {
            refs["equipment.placedEntity"] = delivery.PlacedEntity.ToString();
            // a game spell it is like keeps its own look in the hand; else the look's
            if (s.Like == null)
                refs["equipment.visualEntity"] = "item:" + (channel != null && ReferenceEquals(s.Delivery is PlacedDelivery pd ? pd.Look : null, ProjectileLook.IceBolt) ? ChannelStarter : delivery.HandItem);
        }
        // a held cast's charge-up is its item's hand template, which the game shows while the staff charges: a VFX of the cast's is on a copy of it
        if (channel != null && cast.Vfx is { } chargeVfx) refs["equipment.visualEntity"] = ChargeUp(ctx, low, key, name, chargeVfx, delivery!.HandItem).ToString();
        // a bonus is read by the game's equipment program, which the spell slot runs only for an item that names it (a spell item names none);
        // a mod's own attribute (EquipBonus.Of) is the item's mod bonus (ModBonuses: applied while the spell is in its slot, as arrows are)
        if (GameConfigs(s.Bonus)) refs["equipment.impactEntity"] = SpellEquipmentImpact;
        if (ring != null) RingItem(ring, fields, refs);
        var perks = SpellPerks(ctx, s.Perks, s.Rarity ?? Rarity.Common, 0, "perks", "rarity", out var perkRules);
        low.Item(new ItemDefinition
        {
            // no description: none, not the starter's (the Fireball's): an empty one tells kiln.content to clear it
            Guid = itemGuid, Name = game, BaseOn = starter, DisplayName = s.Name, Description = s.Description ?? "",
            Fields = fields, Refs = refs, Perks = perks, Texts = BlockTexts.ForItem(s.Texts),
        });

        // what the game reads from configs, and the tooltip rows (uiValues show what these configs say; they are tooltip-only)
        var animation = cast.Animation ?? (channel != null ? CastAnimation.Channel : s.Like == null ? CastAnimation.FastBolt : null);
        var charge = cast.ChargeSeconds ?? animation?.ChargeSeconds;
        // a held cast pays at each of its channel's payments, half a second's mana each (the first half of an odd number is the larger)
        var (firstHalf, secondHalf) = channel != null ? ((channel.ManaPerSecond + 1) / 2, channel.ManaPerSecond / 2) : (0, 0);
        var rules = new JsonObject();
        rules["impactValues.ManaCost"] = channel != null ? firstHalf : cast.ManaCost;
        if (charge is { } chargeSeconds) rules["impactValues.0x579b2657"] = chargeSeconds;
        if (cast.StaminaCost > 0) rules["impactValues.StaminaCost"] = cast.StaminaCost;
        if (ring != null) RingRules(ring, rules);
        if (fatigueOff)
        {
            // the channel item's own: the buff it applies, and the Time in the Shroud the game's equipment program takes by it (before the
            // spell's bonus, so a bonus of its own on that config is what stands)
            rules["equipment.appliedBuff"] = "none";
            rules["impactValues.0xbc3567e0"] = 0;
        }
        var rows = new List<JsonObject>();
        var modBonus = new Dictionary<Stat, double>();
        if (s.Bonus != null) SpellBonus(ctx, s.Bonus, "bonus", rules, rows, modBonus);
        string? sequence = animation?.Sequence;
        // cast moves (docs/kiln/modding/item-blocks.md, "Moves"): the state the cast plays, and hitAt, the release, which retimes the whole motion when content is ready
        if (animation?.HitAt is { } hit && cast.ReleaseAt is { } release && Math.Abs(hit - release) > 1e-9)
            throw new BlockError(ctx.Block, "cast.animation.hitAt", $"{hit} s, while cast.releaseAt says {release} s: both are the moment the spell leaves the staff. Give one of them, or the same number");
        var moved = animation != null && (animation.Animation != null || animation.HitAt != null);
        var states = moved ? CheckMove(ctx, animation!.Animation, null, animation.HitAt, null, "cast.animation") : null;
        if (channel != null)
        {
            // the channel's sequence places the game's beam by name: its copy places this spell's (a rule: one clone names another once both are there)
            var seqGuid = BlockIds.Derive(mod, "sequence", key);
            var seqName = $"{mod}.{name}.cast";
            var times = new JsonObject();
            if (cast.Charges == 0)
                for (var k = 0; k < ChannelPayments; k++) times[$"events[PayUsageCost#{k}].consume"] = false;
            // the cast's own Shroud Fatigue: without it the event would apply what the item names, so both are cleared
            if (fatigueOff) times["events[ApplyBuffEvent#0].buffTypeOverride"] = "none";
            low.Clone("sequences", seqGuid, seqName, sequence!, times);
            var seqRules = new JsonObject { ["events[SpawnEntityEvent#0].templateReference"] = delivery!.PlacedEntity.ToString() };
            // an event's own cost replaces the item's: the payments of the loop's second half pay the second half of the second
            for (var k = 0; k < ChannelPayments; k++) seqRules[$"events[PayUsageCost#{k}].impactValues.0xaf236ece"] = k < ChannelPayments / 2 ? firstHalf : secondHalf;
            low.Rules("sequences", seqName, seqRules);
            rules["sequences[0].sequence"] = seqName;
            sequence = seqName;
        }
        else if (channelLike)
        {
            sequence = ChannelLikeSequence(ctx, low, key, name, s.Like!, delivery!, cast.Charges == 0);
            rules["sequences[0].sequence"] = sequence;
        }
        else if (cast.ReleaseAt != null || cast.Vfx != null || cast.Charges == 0 || moved)
        {
            // the cast it clones: the animation's (a game spell's own cast is played as it is, never cloned: its events are not the fast bolt's)
            if (sequence == null)
                throw new BlockError(ctx.Block, "cast.animation", "releaseAt, a cast VFX, charges 0 and moves retime a cast Kiln knows: give the spell a cast animation (fast-bolt, lob), or keep the game spell's cast as it is");
            var castSource = sequence;
            var seqGuid = BlockIds.Derive(mod, "sequence", key);
            var seqName = $"{mod}.{name}.cast";
            var times = new JsonObject();
            if (cast.ReleaseAt is { } at)
            {
                if (at <= 0) throw new BlockError(ctx.Block, "cast.releaseAt", $"{at} must be more than 0");
                if (animation?.HitAt == null)
                    foreach (var ev in new[] { "VfxNotifierEvent#0", "SfxNotifierEvent#0", "SpawnEntityEvent#0", "PayUsageCost#0", "PayUsageCost#1" })
                        times[$"events[{ev}].time"] = at;
            }
            // The cast's VFX takes the place of the motion's own VFX event, at its time: its hand and its moment are the motion's.
            if (cast.Vfx is { } vfx) Merge(times, VfxData.Notifier(ctx, VfxData.Lower(ctx, vfx, "cast.vfx", Slot.HandR), seqName));
            if (cast.Charges == 0) times["events[PayUsageCost#1].consume"] = false;
            low.Clone("sequences", seqGuid, seqName, castSource, times);
            rules["sequences[0].sequence"] = seqName;
            sequence = seqName;
            if (moved) CastMoves(ctx, low, "cast.animation", seqName, animation!.Key, animation.Sequence, states, animation.HitAt, e => e.Type == "SpawnEntityEvent");
        }
        else if (sequence != null) rules["sequences[0].sequence"] = sequence;
        // a spell of Kiln's says all its rows; a Like spell keeps the game spell's, each following its config, and adds a bonus's
        if (s.Like == null) rules["uiValues"] = TooltipRows(channel != null ? cast with { ManaCost = firstHalf, Animation = animation } : cast, em!, rows);
        low.ItemRules(game, rules);
        if (s.Like != null && rows.Count > 0) low.AfterCommit(() => GearRuntime.AddRowMerge(ctx.Mod, game, RowArray(rows)));
        if (perkRules.Count > 0) ItemDataRules(ctx, low, game, perkRules, "itemDataRules");
        ModBonuses(ctx, low, itemGuid, modBonus);
        if (s.Recipe != null) DefineRecipe(ctx, low, key, game, s.Recipe);
        var eternalOwnDelivery = false;
        var eternal = s.Eternal == null ? null : DefineEternal(ctx, low, key, name, s, cast, delivery, main, sequence, charge, out eternalOwnDelivery, channelLike);
        var baseId = BlockIds.Fnv(itemGuid);
        if (spellAim.Count > 0)
        {
            uint[] aimIds = eternal != null && !eternalOwnDelivery ? [baseId, eternal.Id] : [baseId];
            var demands = spellAim.ToArray();
            low.AfterCommit(() => AimCache.WantForSpells(aimIds, demands, ctx.Mod.Authored.AimOwner));
        }
        // while a player holds it, Kiln's aim is the ring's point (Kiln.Abilities' aim cache, Players.AimPoint)
        if (ring != null)
        {
            uint[] ids = eternal == null ? [baseId] : [baseId, eternal.Id];
            low.Json["groundRing"] = new JsonObject { ["range"] = ring.Range, ["radius"] = ring.Radius };
            low.AfterCommit(() => { foreach (var id in ids) AimCache.FollowRing(id, ctx.Mod.Authored.AimOwner); });
        }
        return new SpellHandle(mod, name, itemGuid, game, s, eternal);
    }

    /// <summary>The perk slots of a spell or its eternal twin (<see cref="PerkSlots"/>): the item's enhancement list, and the slots named by name when content is ready.</summary>
    private static string?[]? SpellPerks(BlockContext ctx, IReadOnlyList<PerkRef>? perks, Rarity rarity, int starterSlots, string path, string rarityPath, out JsonObject dataRules)
    {
        dataRules = new JsonObject();
        // no perks named: the starter's slots, which hold its rarity's (a game spell has none and is common; a game eternal has five);
        // a higher rarity than they hold is refused as a named list short of it is (it would come out a rank lower)
        if (perks == null && (rarity == Rarity.Common || (int)rarity < starterSlots)) return null;
        var d = new Draft(ctx, new Lowered(ctx.Mod), "perks", "perks", "");
        PerkSlots(d, perks, rarity, starterSlots, null, path, rarityPath);
        foreach (var (k, v) in d.DataRules) dataRules[k] = v?.DeepClone();
        return d.Perks;
    }

    private static void ItemDataRules(BlockContext ctx, Lowered low, string game, JsonObject rules, string key)
    {
        low.AfterCommit(() => BlockRuntime.AddRules(ctx.Mod, "itemdata", game, rules));
        low.Json[key] = rules.DeepClone();
    }

    /// <summary>A spell's bonuses (<see cref="SpellBlock.Bonus"/>): each game config, added where the starter lacks it, with its tooltip row; a mod's own
    /// attribute into <paramref name="modBonus"/> (the item's mod bonus, as on a weapon: <c>ModBonuses</c>).</summary>
    private static void SpellBonus(BlockContext ctx, IDictionary<EquipBonus, double> bonus, string path, JsonObject rules, List<JsonObject> rows, Dictionary<Stat, double> modBonus)
    {
        var d = new Draft(ctx, new Lowered(ctx.Mod), "bonus", "bonus", "");
        Bonuses(d, bonus, path, rows, modBonus);
        foreach (var (k, v) in d.Rules) rules[k] = v?.DeepClone();
    }

    /// <summary>Whether a bonus holds a config of the game's equipment program (not only mods' own attributes).</summary>
    private static bool GameConfigs(IDictionary<EquipBonus, double>? bonus) => bonus != null && bonus.Keys.Any(b => b != null && b.Attribute == Guid.Empty);

    private static JsonArray RowArray(List<JsonObject> rows) => new(rows.Select(r => (JsonNode)r.DeepClone()).ToArray());

    /// <summary>The eternal twin (<see cref="SpellBlock.Eternal"/>): its own item, from a game eternal (an item of its own, never used up), casting what the spell
    /// casts (its sequence, what it launches, its look) with the twin's numbers, perks and rarity, and by default the game's recipe for eternals. A twin of a spell
    /// that keeps a game spell's cast or delivery starts from the game's eternal of that kind (<see cref="EternalSpell.Like"/>), which has that cast and delivery.
    /// A twin that changes its delivery (<see cref="EternalSpell.Delivery"/>, extra effects, a damage factor that reaches hits other than the main one) gets a
    /// delivery of its own: the spell's lowered again under the twin's name, with its changes; one that changes none shares the spell's.</summary>
    private static SpellItem DefineEternal(BlockContext ctx, Lowered low, string key, string name, SpellBlock s, CastBlock cast, DeliveryLowered? delivery, DamageBlock? main,
                                           string? sequence, double? charge, out bool ownDelivery, bool channelLike = false)
    {
        ownDelivery = false;
        var e = s.Eternal!;
        var level = e.Level ?? s.Level;
        if (level is < 1 or > 55) throw new BlockError(ctx.Block, "eternal.level", $"{level} is outside the game's item levels 1..55");
        if (e.ManaCost is < 0) throw new BlockError(ctx.Block, "eternal.manaCost", $"{e.ManaCost} is less than 0");
        if (e.ManaCost != null && e.Cast?.ManaCost != null) throw new BlockError(ctx.Block, "eternal.cast.manaCost", "the mana cost is said twice: give manaCost or cast.manaCost");
        if (e.Like is { } el && string.IsNullOrWhiteSpace(el)) throw new BlockError(ctx.Block, "eternal.like", "name the game's eternal spell it starts from");
        // a spell that keeps its game spell's cast or delivery: the twin takes them from the game's eternal of that kind
        if (e.Like == null && (sequence == null || delivery == null))
            throw new BlockError(ctx.Block, "eternal.like", $"this spell keeps {(delivery == null ? "its game spell's delivery" : "its game spell's cast")}: name the game's eternal of that kind (an Ammo_..._Eternal item), whose cast and delivery the twin keeps");
        if (e.Damage is { } ed)
        {
            CheckEternalDamage(ctx, ed);
            MaxHealthShares.Refuse(ctx, ed.Kinds, "eternal.damage");
        }
        var mod = ctx.Mod.Id;
        var eKey = key + "-eternal";
        var eName = name + "-eternal";
        if (ctx.Mod.TryHandle(eName, out _))
            throw new BlockError(ctx.Block, "eternal", $"the twin is the item \"{eName}\", and this mod has a block of that name: rename one (the twin's id and item come from the spell's name)");
        var game = $"{mod}.{eName}";
        var guid = BlockIds.Derive(mod, "item", eKey);

        // its delivery: the spell's, or one of its own when it changes it (a game delivery is the starter's: Kiln builds none to change).
        // A spell that takes more than one charge takes the rest in its delivery's onCast (of the spell's item): a twin takes none, so it
        // needs a delivery without that.
        var mul = e.Damage?.Mul;
        var own = delivery != null && (ChangesDelivery(e) || cast.Charges is > 1 || (mul is { } m && m != 1 && delivery.Emitter.Unbound > 0));
        ownDelivery = own;
        if (delivery == null && ChangesDelivery(e))
        {
            var field = e.Delivery is { Count: > 0 } ? "eternal.delivery" : e.OnCast is { Count: > 0 } ? "eternal.onCast" : e.OnHit is { Count: > 0 } ? "eternal.onHit" : e.OnImpact is { Count: > 0 } ? "eternal.onImpact" : "eternal.onStart";
            throw new BlockError(ctx.Block, field, "this spell keeps its game spell's delivery, which Kiln does not build: its twin's can't be changed. Give the spell a delivery of Kiln's to change it");
        }
        var eDelivery = delivery;
        IDeliveryBlock? eBlock = delivery == null ? null : s.Delivery;
        IReadOnlyList<EffectRef>? eOnCast = s.OnCast;
        // the spell's volley (ProjectileBlock.Count) is the spell item's: the twin's shot is its own item's, so it gets the same (or its own count)
        var volley = low.Json["volley"]?.DeepClone();
        low.Json.Remove("volley");
        List<(float Range, bool Ground)>? eternalAim = null;
        if (own)
        {
            var block = EternalDelivery(ctx, s.Delivery, e);
            IReadOnlyList<EffectRef>? onCast = [.. s.OnCast ?? [], .. e.OnCast ?? []];
            (eBlock, eOnCast) = (block, onCast);
            // the spell's main hit stays the main hit (an extra onStart or onImpact damage runs before it, and would take the item's power)
            var mainAt = delivery!.Emitter.PrimaryPath is { } at ? "eternal." + at : null;
            eternalAim = new List<(float Range, bool Ground)>();
            var priorAim = ctx.SpellAimDemands;
            ctx.SpellAimDemands = eternalAim;
            try
            {
                eDelivery = LowerDelivery(ctx, low, eKey, eName, block, "eternal.delivery", onCast.Count > 0 ? onCast : null, "eternal.onCast",
                    hits: mul is { } f ? new HitScale((float)f, false, SparesMain: true) : null, volley: (guid, null), mainAt: mainAt, ownHits: true);
            }
            catch (BlockError err) { throw EternalError(err, s, e); }
            finally { ctx.SpellAimDemands = priorAim; }
            if (eternalAim.Count > 0)
            {
                var eternalId = BlockIds.Fnv(guid);
                var demands = eternalAim.ToArray();
                low.AfterCommit(() => AimCache.WantForSpells([eternalId], demands, ctx.Mod.Authored.AimOwner));
            }
            // a channel's copy launches one projectile: the twin's own needs a copy of its own
            if (channelLike)
            {
                if (block is not ProjectileBlock { Count: 1 })
                    throw new BlockError(ctx.Block, "eternal.delivery", "a spell like a game channel spell fires one projectile at each of the channel's spawns: the twin's delivery stays a projectile with count 1");
                sequence = ChannelLikeSequence(ctx, low, eKey, eName, s.Like!, eDelivery!, false);
            }
        }
        else if (delivery != null && s.Delivery is ProjectileBlock { Count: not 1 } shot) Volley(ctx, low, shot, "delivery", (guid, null));
        if (low.Json["volley"] is { } twinVolley) low.Json["eternalVolley"] = twinVolley.DeepClone();
        low.Json.Remove("volley");
        if (volley != null) low.Json["volley"] = volley;

        var fields = new Dictionary<string, object>
        {
            ["maxStackSize"] = 1,
            ["itemLevelRange.minLevel"] = level,
            ["itemLevelRange.maxLevel"] = level,
            ["rarity"] = e.Rarity.ToString(),
            ["generateRarity"] = false,
        };
        if (eDelivery != null) fields["equipment.placedEntityLocalSpawnVelocity.z"] = LaunchSpeed(eDelivery, channel: false);  // a held cast has no twin
        // its main damage: its own, the spell's at another amount, or times the factor (the other hits take the factor in its own delivery)
        var eMain = own ? eDelivery!.Emitter.PrimaryDamage : main;
        var damage = e.Damage switch
        {
            null => eMain,
            { Kinds: { } kinds } => kinds,
            { Amount: { } amount } => eMain is { Total: > 0 } d ? Scaled(d, amount / d.Total, structure: false)
                : throw new BlockError(ctx.Block, "eternal.damage", $"{NoMain()}: give the twin's kinds ({{ \"fire\": 60 }})"),
            { Mul: { } factor } => eMain is { } d ? Scaled(d, factor, structure: true)
                : throw new BlockError(ctx.Block, "eternal.damage.mul", $"{NoMain()}: give the twin's kinds ({{ \"fire\": 60 }})"),
            _ => throw new System.Diagnostics.UnreachableException("CheckEternalDamage requires kinds, an amount or a factor"),
        };
        string NoMain() => eDelivery != null ? "the spell's delivery deals no damage" : "the spell has no main damage Kiln knows (its game spell's; give the spell's damage)";
        if (damage != null) AddDamageFields(fields, damage, level);
        // what it launches and shows in the hand: the spell's own delivery and look, or its own; a game delivery stays the eternal starter's
        var refs = new Dictionary<string, string>();
        if (eDelivery != null)
        {
            refs["equipment.placedEntity"] = eDelivery.PlacedEntity.ToString();
            if (s.Like == null) refs["equipment.visualEntity"] = "item:" + eDelivery.HandItem;
        }
        if (GameConfigs(e.Bonus ?? s.Bonus)) refs["equipment.impactEntity"] = SpellEquipmentImpact;
        // the spell's ring, sized by the twin's own delivery when it has one (a game eternal shows none of its own)
        var ring = RingOf(ctx, cast, eBlock, eOnCast, s.Like != null);
        if (ring != null) RingItem(ring, fields, refs);
        // a game eternal starts with five enhancements (its legendary's); the twin's own replace them
        var perks = SpellPerks(ctx, e.Perks, e.Rarity, 5, "eternal.perks", "eternal.rarity", out var perkRules);
        // its cast's numbers: the spell's, or its own (a game spell's own charge time is the game's: a factor of it has nothing to multiply)
        var manaCost = e.ManaCost ?? (e.Cast?.ManaCost is { } mc ? Whole(ctx, mc, EternalNumber(ctx, mc, cast.ManaCost, "eternal.cast.manaCost", "no mana cost"), "eternal.cast.manaCost") : cast.ManaCost);
        if (manaCost < 0) throw new BlockError(ctx.Block, "eternal.cast.manaCost", $"{manaCost} is less than 0");
        var stamina = e.Cast?.StaminaCost is { } sc ? Whole(ctx, sc, EternalNumber(ctx, sc, cast.StaminaCost, "eternal.cast.staminaCost", "no stamina cost"), "eternal.cast.staminaCost") : cast.StaminaCost;
        if (stamina < 0) throw new BlockError(ctx.Block, "eternal.cast.staminaCost", $"{stamina} is less than 0");
        var eCharge = e.Cast?.ChargeSeconds is { } cs ? EternalNumber(ctx, cs, charge, "eternal.cast.chargeSeconds", "the spell keeps its game spell's charge time, which Kiln does not know") : charge;
        if (eCharge is { } ec && (!double.IsFinite(ec) || ec < 0)) throw new BlockError(ctx.Block, "eternal.cast.chargeSeconds", $"{ec} is no number of seconds (0 or more)");
        var rules = new JsonObject();
        rules["impactValues.ManaCost"] = manaCost;
        if (eCharge is { } c) rules["impactValues.0x579b2657"] = c;
        if (stamina > 0) rules["impactValues.StaminaCost"] = stamina;
        if (ring != null) RingRules(ring, rules);
        var rows = new List<JsonObject>();
        var modBonus = new Dictionary<Stat, double>();
        if ((e.Bonus ?? s.Bonus) is { } bonus) SpellBonus(ctx, bonus, e.Bonus != null ? "eternal.bonus" : "bonus", rules, rows, modBonus);
        // it casts what the spell casts (a game spell's own cast: the eternal starter's, of the same kind)
        if (sequence != null) rules["sequences[0].sequence"] = sequence;
        if (s.Like == null)
            rules["uiValues"] = TooltipRows(cast with { ManaCost = manaCost, StaminaCost = stamina, ChargeSeconds = e.Cast?.ChargeSeconds != null ? eCharge : cast.ChargeSeconds }, eDelivery!.Emitter, rows);
        low.Item(new ItemDefinition
        {
            Guid = guid, Name = game, BaseOn = e.Like ?? EternalSpell.DefaultStarter, DisplayName = e.Name ?? "Eternal " + s.Name,
            Description = e.Description ?? s.Description ?? "", Fields = fields, Refs = refs, Perks = perks, Texts = EternalTexts(e, s),
        });
        var plainRules = low.Json["itemRules"]?.DeepClone();
        low.ItemRules(game, rules);
        low.Json["eternalItemRules"] = rules.DeepClone();
        if (plainRules != null) low.Json["itemRules"] = plainRules;
        low.Json["eternalDelivery"] = own ? "own" : delivery != null ? "shared" : "game";
        if (s.Like != null && rows.Count > 0) low.AfterCommit(() => GearRuntime.AddRowMerge(ctx.Mod, game, RowArray(rows)));
        if (perkRules.Count > 0) ItemDataRules(ctx, low, game, perkRules, "eternalItemDataRules");
        ModBonuses(ctx, low, guid, modBonus);
        if (EternalRecipeOf(ctx, s, e, mod, name) is { } recipe) LowerRecipe(ctx, low, eKey, game + ".recipe", game, recipe, "eternal.recipe", null, false, recipe.Sheltered);
        return new SpellItem(guid, game, $"{mod}:{eName}".ToLowerInvariant(), e.Name ?? "Eternal " + s.Name);
    }

    /// <summary>An eternal twin's texts per language (<see cref="EternalSpell.Texts"/>): its own; with no <see cref="EternalSpell.Description"/> of its own (it
    /// shows the spell's), a language without its own description shows the spell's in that language. A name is never taken from the spell's texts:
    /// "Eternal " and a name is English, so a language without its own eternal name shows the English one.</summary>
    internal static IReadOnlyDictionary<string, ItemTexts>? EternalTexts(EternalSpell e, SpellBlock s)
    {
        var own = BlockTexts.ForItem(e.Texts);
        if (e.Description != null || BlockTexts.ForItem(s.Texts) is not { } spell) return own;
        var texts = new Dictionary<string, ItemTexts>(own ?? new Dictionary<string, ItemTexts>(), StringComparer.OrdinalIgnoreCase);
        foreach (var (language, t) in spell)
            if (t.Description is { } description)
                texts[language] = texts.TryGetValue(language, out var mine) ? mine with { Description = mine.Description ?? description } : new ItemTexts { Description = description };
        return texts.Count > 0 ? texts.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal) : null;
    }

    /// <summary>The game's channel spell a held cast's item starts from: channelled (config 0xd2a76272), with the channel's sequence and its tags.</summary>
    internal const string ChannelStarter = "Ammo_T5_Spell_Fog_Beam_Channel_lvl30";
    /// <summary>The channel's payments (Attack_Player_Staff_Overlay_Channel_ShroudBeam, decoded with tools/kfc): four PayUsageCost events in its
    /// one-second loop, in time order two at 0.767 s and two at 1.267 s, one of each pair for a spell that is used up and one for an eternal one (their
    /// requiredEntityTag). So it pays twice a second.</summary>
    internal const int ChannelPayments = 4;

    /// <summary>Whether a game spell is one of the game's channel spells (held while the button is): its name says so, as every one of them
    /// does (Ammo_T2_Spell_Bone_Channel_lvl15, Ammo_T4_Spell_Lightning_Channel_lvl22, ...).</summary>
    internal static bool IsGameChannel(string like) => like.Contains("_Channel", StringComparison.OrdinalIgnoreCase);

    /// <summary>A game channel spell whose spawn comes once a hold (a beam that lives while it is held), not once a tick.</summary>
    private static bool IsGameBeamChannel(string like) => like.Contains("_Beam_Channel", StringComparison.OrdinalIgnoreCase);

    /// <summary>A spell like a game channel spell with a delivery of Kiln's (since 0.2.0-dev.32.37): a held stream of its projectile.</summary>
    private static void CheckChannelLike(BlockContext ctx, SpellBlock s)
    {
        var like = s.Like!;
        if (IsGameBeamChannel(like))
            throw new BlockError(ctx.Block, "like", $"{like} is a beam: it spawns once while it is held, not once a tick, so it can't fire a stream of Kiln's projectiles. For a held beam of Kiln's give cast.channel and a beam delivery (leave like out); for a stream like a channel that fires (Ammo_T2_Spell_Bone_Channel_lvl15, Ammo_T4_Spell_Lightning_Channel_lvl22)");
        if (s.Delivery is not ProjectileBlock shot)
            throw new BlockError(ctx.Block, "delivery", $"a spell like the game's channel spell {like} fires one Kiln projectile at each of the channel's spawns: give a projectile delivery, or cast.channel with a beam (leave like out), or like a spell that is not a channel");
        if (shot.Count != 1)
            throw new BlockError(ctx.Block, "delivery.count", $"{shot.Count}: a spell like a game channel spell fires one projectile at each of the channel's spawns; leave count out (the channel's rhythm is its stream)");
        if (s.Cast.Animation != null)
            throw new BlockError(ctx.Block, "cast.animation", $"a spell like the game's channel spell {like} plays that channel's own motion: leave the animation out");
        if (s.Cast.ReleaseAt != null)
            throw new BlockError(ctx.Block, "cast.releaseAt", $"a spell like the game's channel spell {like} fires at that channel's own moments while it is held: leave releaseAt out");
        if (s.Cast.Vfx != null)
            throw new BlockError(ctx.Block, "cast.vfx", $"a spell like the game's channel spell {like} keeps that channel's own cast: give the projectile a vfx instead");
    }

    /// <summary>What a placed delivery's entity gets as its launch speed, in m/s: 6 cm in a minute.</summary>
    internal const double PlacedLaunchSpeed = 0.001;

    // The game takes a spell item's launch speed only when it is not zero, else the staff's own (20 m/s): with a zero, a zone's entity flew off along
    // the aim and took what follows it (a mod's sound or VFX) with it (docs/re/abilities.md section 2). A held beam's template follows the staff itself.
    private static double LaunchSpeed(DeliveryLowered delivery, bool channel) => delivery.Speed == 0 && !channel ? PlacedLaunchSpeed : delivery.Speed;

    /// <summary>The cast of a spell like a game channel spell, with a projectile of Kiln's (since 0.2.0-dev.32.37). The game's channel spawns from its own
    /// sequence, never from the item's placedEntity: each tick a SpawnImpact running its own program (the Bonestorm's bones, the lightning's bolts) or a
    /// SpawnEntityEvent naming its template. The copy of that sequence (kiln.gamedata's "item:" base: the sequence the item casts) runs, at each SpawnImpact,
    /// a launcher that sends this projectile from the staff along the aim, and spawns it at each SpawnEntityEvent; its loop, keep-alives and payments stay
    /// the game's, so the stream keeps the channel's rhythm and pays the item's mana cost at each of its payments.</summary>
    private static string ChannelLikeSequence(BlockContext ctx, Lowered low, string key, string name, string like, DeliveryLowered delivery, bool free)
    {
        var mod = ctx.Mod.Id;
        var seqGuid = BlockIds.Derive(mod, "sequence", key);
        var seqName = $"{mod}.{name}.cast";
        var fields = new JsonObject();
        if (free) fields["events[PayUsageCost#*].consume"] = false;
        low.Clone("sequences", seqGuid, seqName, "item:" + like, fields);
        var (program, blob, listing) = EffectEmitter.LauncherProgram(ctx, $"{key}.stream", delivery.PlacedEntity, delivery.Speed, atHand: true);
        low.Program(program, $"{key}.stream", blob, listing);
        // a rule: one clone names another once both are there. Every spawn event of its kind ([Type#*]), however many the channel has.
        var rules = new JsonObject
        {
            ["events[SpawnImpact#*].impact"] = program.ToString(),
            // from the staff, toward the crosshair or the combat target (the Bonestorm's; a Lightning or Heal channel's spawn is at the crosshair)
            ["events[SpawnImpact#*].spawnTransform"] = "RangedCrosshairOrTowardsCombatTarget",
            ["events[SpawnImpact#*].useTargetingPosition"] = true,
            ["events[SpawnEntityEvent#*].templateReference"] = delivery.PlacedEntity.ToString(),
        };
        low.Rules("sequences", seqName, rules);
        return seqName;
    }

    private static void CheckChannel(BlockContext ctx, SpellBlock s)
    {
        var c = s.Cast.Channel!;
        if (c.ManaPerSecond < 0) throw new BlockError(ctx.Block, "cast.channel.manaPerSecond", $"{c.ManaPerSecond} is less than 0");
        if (s.Cast.ManaCost != 0) throw new BlockError(ctx.Block, "cast.manaCost", "a held cast pays cast.channel.manaPerSecond while it is held: leave manaCost out");
        if (s.Cast.Charges is > 1) throw new BlockError(ctx.Block, "cast.charges", $"{s.Cast.Charges}: a held cast takes one charge at each payment (twice a second), or none with 0");
        if (s.Cast.ReleaseAt != null) throw new BlockError(ctx.Block, "cast.releaseAt", "a held cast's beam comes when its charge is done and lasts while it is held: leave releaseAt out");
        if (s.Cast.Animation is { } a && (a.Sequence != CastAnimation.Channel.Sequence || a.Animation != null || a.HitAt != null))
            throw new BlockError(ctx.Block, "cast.animation", "a held cast plays the game's channel motion: leave the animation out, or give \"channel\" (C#: CastAnimation.Channel, its ChargeSeconds may change)");
    }

    private static readonly Version OwnShroudFatigueSince = new(1, 0, 0);

    /// <summary>Whether a held cast brings Shroud Fatigue: what <see cref="ChannelBlock.ShroudFatigue"/> says, else only in a mod made before mod API
    /// <see cref="OwnShroudFatigueSince"/> (<c>ModContext.BuiltForApi</c>; not known counts as before), which casts as it did and is told once.</summary>
    private static bool ShroudFatigue(BlockContext ctx, Lowered low, ChannelBlock channel)
    {
        if (channel.ShroudFatigue is { } said) return said;
        var blocks = ctx.Mod;
        // OnBoot's definitions lower before any loaded mod lists the mod (BootLowering): the boot request says it
        var made = blocks.BootBuiltFor ?? NpcCompiler.ContextOf(blocks.Id)?.BuiltForApi;
        if (made is { } v && v >= OwnShroudFatigueSince) return false;
        var text = $"block {ctx.Block}: cast.channel.shroudFatigue: the mod is made for mod API {(made is null ? "(not known)" : made.ToString())}, before 1.0, so holding this cast brings Shroud Fatigue as the game's Shroud Beam does, as before 1.0. " +
                   $"cast.channel.shroudFatigue false leaves it off, and so does a build for mod API {OwnShroudFatigueSince}";
        low.AfterCommit(() => BlocksBridge.Log(LogLevel.Info, $"blocks: {blocks.Id}: {text}"));
        return true;
    }

    // The hand templates of the looks a held cast starts from (their items' equipment.visualEntity): the Shroud Beam's, and the Fireball's for its
    // look. A template is cloned by its name: "item:<name>" names what an item places, not what it shows in the hand.
    private const string BeamHandTemplate = "VFX_Ability_Casting_Fog", FireballHandTemplate = "VFX_Ability_Casting_Fire";

    /// <summary>A held cast's charge-up of its own (<see cref="CastBlock.Vfx"/>): a copy of the hand template the cast would show, with this VFX in
    /// its place. The server spawns it while the cast is charged, so others see it too, and the game writes the charge's time into its VFX's
    /// <c>spell_charge_duration</c>, when the VFX has one.</summary>
    private static Guid ChargeUp(BlockContext ctx, Lowered low, string key, string name, VfxRef vfx, string handItem)
    {
        var mod = ctx.Mod.Id;
        var template = $"{mod}.{name}.charge";
        var guid = BlockIds.Derive(mod, "template", $"{key}.charge");
        var add = new List<string>();
        var fields = VfxData.Component(ctx, VfxData.Lower(ctx, vfx, "cast.vfx"), template, add);
        low.Clone("templates", guid, template, handItem == ProjectileLook.Fireball.HandItem ? FireballHandTemplate : BeamHandTemplate, fields,
            addComponents: add.Count > 0 ? add : null);
        low.Json["chargeLook"] = new JsonObject { ["template"] = template, ["vfx"] = vfx.Name };
        return guid;
    }

    // The rows a spell's tooltip shows, each only if the spell has it. Loca ids are the game's: Mana Cost, Charge Time, Debuff Duration, Radius.
    private const string RowStamina = "0xaa06e3ec", RowMana = "0xbe5b2600", RowChargeTime = "0x5c76837c", RowDebuffDuration = "0xa63d29bf", RowRadius = "0xc9d82dea";

    internal static JsonObject Row(string locaId, string format, int value) => new() { ["locaId"] = locaId, ["valueFormat"] = format, ["value"] = value };

    internal static JsonArray TooltipRows(CastBlock cast, EffectEmitter em, IReadOnlyList<JsonObject>? more = null)
    {
        // The starter's rows first, in its order (mana, charge time), then what this spell adds. A row follows its config by its locaId, wherever it is.
        var rows = new JsonArray
        {
            Row(RowMana, "Normal", cast.ManaCost),
            Row(RowChargeTime, "Duration", (int)Math.Round((cast.ChargeSeconds ?? (cast.Animation ?? CastAnimation.FastBolt).ChargeSeconds) * 1000)),
        };
        if (cast.StaminaCost > 0) rows.Add(Row(RowStamina, "Normal", cast.StaminaCost));
        if (em.FirstStatusSeconds is { } seconds) rows.Add(Row(RowDebuffDuration, "Duration", (int)Math.Round(seconds * 1000)));
        if (em.FirstRadius is { } radius) rows.Add(Row(RowRadius, "Float", (int)Math.Round(radius * 100)));
        foreach (var row in more ?? []) rows.Add(row.DeepClone());
        return rows;
    }

    /// <summary>Adds fields to fields, a helper's to a clone's.</summary>
    internal static void Merge(JsonObject into, JsonObject add)
    {
        foreach (var (k, v) in add) into[k] = v?.DeepClone();
    }

    private static readonly Version OwnPlayerStunSince = new(1, 0, 0);

    /// <summary>Whether a stun status also holds a player's actions: what <see cref="StatusBlock.StunPlayers"/> says, else
    /// true in a mod made for mod API <see cref="OwnPlayerStunSince"/> or later (<c>ModContext.BuiltForApi</c>; not known
    /// counts as before, which keeps the 0.x root-only behaviour and logs once).</summary>
    private static bool StunPlayers(BlockContext ctx, Lowered low, StatusBlock s)
    {
        if (s.Controls != StatusControl.Stun) return false;
        if (s.StunPlayers is { } said) return said;
        var blocks = ctx.Mod;
        var made = blocks.BootBuiltFor ?? NpcCompiler.ContextOf(blocks.Id)?.BuiltForApi;
        if (made is { } v && v >= OwnPlayerStunSince) return true;
        var text = $"block {ctx.Block}: stunPlayers: the mod is made for mod API {(made is null ? "(not known)" : made.ToString())}, before 1.0, so this stun only roots players as before 1.0. " +
                   $"stunPlayers true enables full player stun, and so does a build for mod API {OwnPlayerStunSince}";
        low.AfterCommit(() => BlocksBridge.Log(LogLevel.Info, $"blocks: {blocks.Id}: {text}"));
        return false;
    }

    /// <summary>A status's shield and controls (since 0.2.0-dev.32.37): a root is <c>move-speed: -1</c> in what it modifies (a stun roots too, and since 1.0.0
    /// also holds a player's actions when <see cref="StatusBlock.StunPlayers"/> applies); a looping custom VFX, a shield, a stun, <c>invisible</c>, <c>shelter</c>
    /// or <c>breakOnAction</c> has its program signal Kiln when it starts and ends (<see cref="StatusControls"/>), and a shield's OnAbsorb is a program of its own.</summary>
    private static (StatusBlock Status, uint? Signal) StatusControlsOf(BlockContext ctx, Lowered low, string key, string name, StatusBlock s, Guid buff, StatusControls.Aura? aura)
    {
        if (!Enum.IsDefined(s.Controls)) throw new BlockError(ctx.Block, "controls", $"{s.Controls} is not a control: none, root or stun");
        var status = s;
        if (s.Controls != StatusControl.None)
        {
            if (s.Modifies.ContainsKey(Stat.MoveSpeed))
                throw new BlockError(ctx.Block, "controls", $"{s.Controls.ToString().ToLowerInvariant()} sets move-speed to -1 itself: leave move-speed out of modifies");
            status = s with { Modifies = new Dictionary<Stat, double>(s.Modifies) { [Stat.MoveSpeed] = -1 } };
        }
        if (!Enum.IsDefined(s.StunImmune)) throw new BlockError(ctx.Block, "stunImmune", $"{s.StunImmune} is not one: none, boss or elite");
        if (s.Controls != StatusControl.Stun && (s.StunImmune != StunImmunity.None || s.StunDiminish != null || s.StunPlayers != null))
            throw new BlockError(ctx.Block, s.StunPlayers != null ? "stunPlayers" : s.StunDiminish != null ? "stunDiminish" : "stunImmune",
                "only a stun (controls: stun) has diminishing returns, immunity and stunPlayers");
        if (s.StunDiminish is { } dr)
        {
            if (!(double.IsFinite(dr.Window) && dr.Window > 0)) throw new BlockError(ctx.Block, "stunDiminish.window", $"{dr.Window} must be more than 0 seconds");
            if (!(dr.Factor >= 0 && dr.Factor < 1)) throw new BlockError(ctx.Block, "stunDiminish.factor", $"{dr.Factor} must be from 0 to less than 1: how long each stun lasts against the one before");
            if (!(s.Seconds > 0)) throw new BlockError(ctx.Block, "stunDiminish", "diminishing returns shorten the status's Seconds: give it some");
        }
        Color? outline = null;
        if (s.InvisibleOutline is { } text)
        {
            if (!s.Invisible) throw new BlockError(ctx.Block, "invisibleOutline", "set invisible to true to outline the hidden player");
            if (!UiColors.TryParse(text, out var tint) || tint.A == 0)
                throw new BlockError(ctx.Block, "invisibleOutline", $"choose a colour with nonzero alpha ({UiColors.Known})");
            outline = tint;
        }
        if (s.Absorbs == null && s.Controls != StatusControl.Stun && !s.Invisible && !s.Shelter && !s.BreakOnAction && aura == null) return (status, null);
        Guid? onAbsorb = null;
        DamageType[]? types = null;
        uint? shieldColor = null;
        if (s.Absorbs is { } a)
        {
            if (a.Amount < 1) throw new BlockError(ctx.Block, "absorbs.amount", $"{a.Amount} must be 1 or more: the health points it takes");
            if (a.Types is { Count: 0 }) throw new BlockError(ctx.Block, "absorbs.types", "an empty list takes nothing: leave types out for every type, or name them");
            foreach (var t in a.Types ?? [])
                if (!Enum.IsDefined(t)) throw new BlockError(ctx.Block, "absorbs.types", $"{t} is not a damage type");
            types = a.Types?.Distinct().ToArray();
            if (a.Color is { } colorText)
            {
                if (!UiColors.TryParse(colorText, out var c))
                    throw new BlockError(ctx.Block, "absorbs.color", $"'{colorText}' is not a colour: {UiColors.Known}");
                shieldColor = c.Rgba;
            }
            if (a.OnAbsorb is { Count: > 0 } effects)
            {
                var (g, blob, listing) = EffectEmitter.TargetProgram(ctx, $"{key}.absorb", effects, "absorbs.onAbsorb");
                low.Program(g, $"{key}.absorb", blob, listing);
                onAbsorb = g;
            }
        }
        var tag = StatusControls.TagOf(ctx.Mod.Id, key);
        var stunPlayers = StunPlayers(ctx, low, s);
        // invisible, shelter, breakOnAction (0.2.0-dev.32.37): the same start and end signals; breakOnAction takes the buff off
        var spec = new StatusControls.Spec(ctx.Mod.Id, name, s.Absorbs?.Amount, types, onAbsorb, s.Controls == StatusControl.Stun, shieldColor)
        {
            Aura = aura, Invisible = s.Invisible, InvisibleOutline = outline, Shelter = s.Shelter, BreakOnAction = s.BreakOnAction, Buff = buff, Seconds = s.Seconds, Immune = s.StunImmune, Diminish = s.StunDiminish, StunPlayers = stunPlayers,
        };
        low.AfterCommit(() => StatusControls.Add(tag, spec));
        return (status, tag);
    }

    // The game's effects and one-shots play from the buff's lists. A looping Kiln VFX can be registered yet invisible there
    // (More Spells' wards on 27234833). Give it one PlayOn handle per holder, driven by the buff program on the server.
    private static StatusControls.Aura? StatusVfx(BlockContext ctx, Lowered low, string game, StatusBlock s)
    {
        var rules = new JsonObject();
        StatusControls.Aura? aura = null;
        if ((s.Vfx ?? StatusLook.Of(s).Body) is { } body)
        {
            var path = s.Vfx == null ? "look" : "vfx";
            var v = VfxData.Lower(ctx, body, path);
            var row = VfxData.BuffEntry(ctx, v, game);
            if (v.Block is { } block && VfxTiming.Of(block).Loops)
            {
                var parameters = v.Play == null ? null : VfxData.Parameters(ctx, body with { Parameters = VfxData.BlockValues(body) }, path);
                var colon = v.Text.IndexOf(':');
                var owner = colon >= 0 ? v.Text[..colon] : ctx.Mod.Id;
                aura = new StatusControls.Aura(VfxId.Of(v.Known!.Value), v.Slot, new Offset(v.Offset), parameters, ctx.Mod.Id, owner);
                low.Json["statusVfx"] = row;
                rules["whileApplied"] = new JsonArray(); // clear any inherited effect and never play the loop twice
            }
            else rules["whileApplied"] = new JsonArray(row);
        }
        var rows = new JsonArray();
        var onApply = s.OnApply ?? [];
        for (var i = 0; i < onApply.Count; i++)
            if (OnCreateVfx(ctx.Effect(onApply[i], $"onApply[{i}]")) is { } first)
                rows.Add(VfxData.BuffEntry(ctx, VfxData.Lower(ctx, first, $"onApply[{i}].vfx"), game, onCreate: true));
        if (rows.Count > 0) rules["onCreate"] = rows;
        if (rules.Count == 0) return null;
        low.Json["buffRules"] = rules.DeepClone();
        low.AfterCommit(() => BlockRuntime.AddRules(ctx.Mod, "buffs", game, rules));
        return aura;
    }

    /// <summary>The VFX of an OnApply effect that the buff itself plays when it starts: one that happens each time, on who has the status. Any other runs in the program, with a carrier.</summary>
    internal static VfxRef? OnCreateVfx(EffectBlock e) => e.Vfx is { Parameters: null or { Count: 0 } } && e.Chance == null && e.On == EffectOn.Target ? e.Vfx : null;

    private static void AddDamageFields(Dictionary<string, object> fields, DamageBlock? d, int level)
    {
        var total = d?.Total ?? 0;
        fields["damageSetup.speedMod"] = 1.0;
        fields["damageSetup.dmgMod"] = GearMath.DmgModFor((int)Math.Round(total), level);
        double Share(float x) => total > 0 ? x / total : 0;
        fields["damageSetup.distribution.physicalCutDamage"] = Share(d?.Cut ?? 0);
        fields["damageSetup.distribution.physicalPierceDamage"] = Share(d?.Pierce ?? 0);
        fields["damageSetup.distribution.physicalBluntDamage"] = Share(d?.Blunt ?? 0);
        fields["damageSetup.distribution.magicalFireDamage"] = Share(d?.Fire ?? 0);
        fields["damageSetup.distribution.magicalIceDamage"] = Share(d?.Ice ?? 0);
        fields["damageSetup.distribution.magicalFogDamage"] = Share(d?.Shroud ?? 0);
        fields["damageSetup.distribution.magicalLightningDamage"] = Share(d?.Lightning ?? 0);
        fields["damageSetup.distribution.poisonDamage"] = Share(d?.Poison ?? 0);
        fields["damageSetup.distribution.woodDamage"] = d?.Wood ?? 0;
        fields["damageSetup.distribution.stoneDamage"] = d?.Stone ?? 0;
        fields["damageSetup.distribution.metalDamage"] = d?.Metal ?? 0;
        fields["damageSetup.distribution.explosionDamage"] = d?.Explosion ?? 0;
    }
}

/// <summary>What one block lowers to: collected first, so that a block that is wrong registers nothing.</summary>
internal sealed class Lowered(ModBlocks mod)
{
    private readonly List<(Guid Guid, byte[] Blob)> _programs = new();
    private readonly List<(string Section, JsonObject Def)> _clones = new();
    private readonly List<ItemDefinition> _items = new();
    private readonly List<RecipeDefinition> _recipes = new();
    private readonly List<(string Section, string Entry, JsonObject Rules)> _rules = new();
    private readonly List<Action> _after = new();
    private readonly List<(string Section, string Entry, string Path, Guid Program)> _lateRules = new();
    private readonly List<(string Section, string Entry, JsonObject Rules, VfxLate Late)> _vfxLates = new();
    private readonly HashSet<Guid> _carriers = new();

    public JsonObject Json { get; } = new();

    /// <summary>The block makes a cloak: an item without one of the game's equipment types.</summary>
    public bool CloakItem { get; set; }

    /// <summary>The block's fields that loaded in 0.2.0-dev.30.6 and still load with a warning (<see cref="BlockContext.Tolerated"/>).</summary>
    public List<(string Field, string Problem)> Tolerated { get; } = new();

    private JsonArray Arr(string key) => (Json[key] ??= new JsonArray()).AsArray();

    public void Program(Guid guid, string key, byte[] blob, string listing)
    {
        _programs.Add((guid, blob));
        mod.Programs[guid] = (key, blob, listing);
        Arr("programs").Add(new JsonObject { ["key"] = key, ["guid"] = guid.ToString(), ["size"] = blob.Length });
    }

    public void Clone(string section, Guid guid, string name, string baseName, JsonObject fields, string? displayName = null, string? description = null, IReadOnlyList<string>? addComponents = null,
        IReadOnlyList<string>? removeComponents = null, JsonObject? texts = null, IReadOnlyDictionary<string, int>? growArrays = null,
        IReadOnlyDictionary<string, string>? copyComponents = null, bool startsOnGround = false,
        IReadOnlyDictionary<string, JsonNode>? growArraysRaw = null, bool stripCombatColliders = false)
    {
        var def = new JsonObject { ["guid"] = guid.ToString(), ["name"] = name, ["base"] = baseName, ["fields"] = fields };
        if (growArrays is { Count: > 0 } || growArraysRaw is { Count: > 0 })
        {
            var ga = new JsonObject();
            if (growArrays != null)
                foreach (var g in growArrays) ga[g.Key] = JsonValue.Create(g.Value);
            if (growArraysRaw != null)
                foreach (var g in growArraysRaw) ga[g.Key] = g.Value.DeepClone();
            def["growArrays"] = ga;
        }
        if (texts is { Count: > 0 }) def["texts"] = texts.DeepClone();
        if (addComponents != null) def["addComponents"] = new JsonArray(addComponents.Select(c => (JsonNode)JsonValue.Create(c)).ToArray());
        if (removeComponents != null) def["removeComponents"] = new JsonArray(removeComponents.Select(c => (JsonNode)JsonValue.Create(c)).ToArray());
        if (startsOnGround) def["startsOnGround"] = true;
        if (stripCombatColliders) def["stripCombatColliders"] = true;
        if (copyComponents is { Count: > 0 }) def["copyComponents"] = new JsonObject(copyComponents.Select(c => KeyValuePair.Create(c.Key, (JsonNode?)JsonValue.Create(c.Value))));
        if (displayName != null) def["displayName"] = displayName;
        if (description != null) def["description"] = description;
        Arr(section).Add(def.DeepClone());
        // a program that waits for the running game is not there yet for the clone's reference check: named when it is
        foreach (var (path, value) in fields.ToList())
            if (value is JsonValue v && v.TryGetValue<string>(out var text) && Guid.TryParse(text, out var program) && mod.LateBuilders.ContainsKey(program))
            {
                fields.Remove(path);
                _lateRules.Add((section, name, path, program));
            }
        _clones.Add((section, def));
    }

    /// <summary>A template a VFX rides on, shared by every block of the mod that plays it: it is listed for each, and defined once.</summary>
    public void Carrier(Guid guid, string name, string baseName, JsonObject fields, IReadOnlyList<string>? addComponents = null)
    {
        if (!mod.Carriers.Contains(guid) && _carriers.Add(guid))
        {
            Clone("templates", guid, name, baseName, fields, addComponents: addComponents);
            AfterCommit(() => mod.Carriers.Add(guid));
            return;
        }
        var again = new JsonObject { ["guid"] = guid.ToString(), ["name"] = name, ["base"] = baseName, ["fields"] = fields.DeepClone() };
        if (addComponents is { Count: > 0 }) again["addComponents"] = new JsonArray(addComponents.Select(c => (JsonNode)JsonValue.Create(c)).ToArray());
        Arr("templates").Add(again);
    }

    /// <summary>The game VFX names waiting for their GUID, with the rules each fills (for tests).</summary>
    internal IReadOnlyList<(VfxLate Late, JsonObject Rules)> VfxLates => _vfxLates.Select(x => (x.Late, x.Rules)).ToList();

    /// <summary>A game VFX's name: <paramref name="fill"/> writes what it stands for into this entry's rules once the running game can answer.</summary>
    public void Late(VfxTarget v, string section, string entry, Action<JsonObject, VfxResolved> fill)
    {
        var rules = new JsonObject();
        _vfxLates.Add((section, entry, rules, new VfxLate(v, r => fill(rules, r))));
    }

    public void Item(ItemDefinition d)
    {
        _items.Add(d);
        var fields = new JsonObject();
        foreach (var (k, v) in d.Fields ?? new Dictionary<string, object>()) fields[k] = v switch { double x => JsonValue.Create(x), int i => JsonValue.Create(i), _ => JsonValue.Create(v.ToString()) };
        var refs = new JsonObject();
        foreach (var (k, v) in d.Refs ?? new Dictionary<string, string>()) refs[k] = v;
        var item = new JsonObject { ["guid"] = d.Guid.ToString(), ["name"] = d.Name, ["base"] = d.BaseOn, ["displayName"] = d.DisplayName, ["description"] = d.Description, ["fields"] = fields, ["refs"] = refs };
        if (d.Texts is { Count: > 0 } texts) item["texts"] = BlockTexts.Languages(texts);
        Arr("items").Add(item);
    }

    public void Recipe(RecipeDefinition d)
    {
        _recipes.Add(d);
        var json = new JsonObject { ["guid"] = d.Guid.ToString(), ["name"] = d.Name, ["station"] = d.Station, ["menu"] = d.Menu, ["seconds"] = d.Duration?.TotalSeconds,
            ["fields"] = d.Fields is { Count: > 0 } f ? new JsonObject(f.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => KeyValuePair.Create(x.Key, (JsonNode?)JsonValue.Create(x.Value.ToString())))) : null,
            ["inputs"] = new JsonArray(d.Inputs.Select(x => (JsonNode)new JsonObject { ["item"] = x.Item, ["count"] = x.Count }).ToArray()),
            ["outputs"] = new JsonArray(d.Outputs.Select(x => (JsonNode)new JsonObject { ["item"] = x.Item, ["count"] = x.Count }).ToArray()) };
        if (d.Props is { Count: > 0 }) json["props"] = new JsonArray(d.Props.Select(x => (JsonNode)new JsonObject { ["id"] = $"0x{x.Id:x8}", ["index"] = x.Index }).ToArray());
        if (d.MenuGroup is { } group) json["menuGroup"] = group.ToString();
        if (d.TrackCrafted) json["trackCrafted"] = true;
        if (d.NpcWorkshop) json["npcWorkshop"] = true;
        if (d.WorkshopNameTag is { } wtag) json["workshopNameTag"] = $"0x{wtag:x8}";
        Arr("recipes").Add(json);
    }

    public void ItemRules(string item, JsonObject rules)
    {
        _rules.Add(("items", item, rules));
        Json["itemRules"] = rules.DeepClone();
    }

    /// <summary>What the author set below the block: applied with the block's other rules, after them.</summary>
    public void Tweak(string block, string section, string entry, FieldValues values, (BlockContext Ctx, string What)? noSlot = null)
    {
        try { values.Require(section, "tweak"); }
        catch (ArgumentException e) { throw new BlockError(block, "tweak", e.Message); }
        var rules = new JsonObject();
        foreach (var (path, value) in values.Json)
        {
            // This runs after the starter's equipment type was cleared. Restoring it would give the
            // cosmetic glider the starter's real flight stats, and a cloak would go on as a ring. Other tweaks still apply.
            if (noSlot is { } own && (path.Equals("equipment.slot", StringComparison.OrdinalIgnoreCase) ||
                                          path.Equals("equipment", StringComparison.OrdinalIgnoreCase)))
            {
                own.Ctx.Warn("tweak." + path, $"{own.What} cannot be equipped in the game's own slot. Kiln ignores this field.");
                continue;
            }
            rules[path] = value.DeepClone();
        }
        if (rules.Count == 0) return;
        _rules.Add((section, entry, rules));
        Json[section == "templates" ? "templateTweak" : "tweak"] = rules.DeepClone();
    }

    public void TemplateRules(string template, JsonObject rules)
    {
        _rules.Add(("templates", template, rules));
        Json["templateRules"] = rules.DeepClone();
    }

    /// <summary>Rules on an entry of any section, applied when content is ready: one clone naming another.</summary>
    public void Rules(string section, string entry, JsonObject rules)
    {
        _rules.Add((section, entry, rules));
        Json[section == "sequences" ? "sequenceRules" : $"{section}Rules"] = rules.DeepClone();
    }

    public void AfterCommit(Action a) => _after.Add(a);

    /// <summary>Tests: runs what <see cref="AfterCommit"/> queued (and nothing else of the commit).</summary>
    internal void RunAfterCommitForTests()
    {
        foreach (var a in _after) a();
    }

    /// <summary>Where a commit's registrations go: the services. Tests count them and make one fail (Kinds: a plan that is
    /// refused part way is revoked whole).</summary>
    internal static ILoweredSink Sink => _sinkOverride ?? Services;

    private static readonly ILoweredSink Services = new ServiceSink();
    /// <summary>Another sink for this thread's commits (tests, and a plan's commit that may be refused part way).</summary>
    [ThreadStatic] internal static ILoweredSink? _sinkOverride;

    internal interface ILoweredSink
    {
        void Program(ulong owner, Guid guid, byte[] blob);
        void Clone(ulong owner, string section, JsonObject def);
        void Item(ulong owner, ItemDefinition d);
        void Recipe(ulong owner, RecipeDefinition d);
    }

    private sealed class ServiceSink : ILoweredSink
    {
        public void Program(ulong owner, Guid guid, byte[] blob)
        {
            Assets.RegisterAs(owner, new AssetKey(guid, 0xd4922d88u), blob);
            if (Abilities.Available) Abilities.Programs.Refresh();
        }

        public void Clone(ulong owner, string section, JsonObject def)
        {
            var registry = section switch { "buffs" => Content.Buffs, "sequences" => Content.Sequences, "perks" => Content.Perks, _ => Content.Templates };
            BlocksBridge.DefineClone(registry, def, owner);
        }

        public void Item(ulong owner, ItemDefinition d) => BlocksBridge.Register(d, owner);
        public void Recipe(ulong owner, RecipeDefinition d) => BlocksBridge.Register(d, owner);
    }

    /// <summary>Set while a boot generation is lowered (BootLowering.cs, chapter 08): a commit hands its registrations to the sink (the IR
    /// envelope) and leaves the runtime parts (rules, late programs, after-commit actions) to the mod's runtime activation.</summary>
    [ThreadStatic] internal static bool _bootLowering;

    public void Commit()
    {
        CommitRegistrations();
        CommitAfter();
    }

    /// <summary>The first half of a commit: what the services register, and the ledger rows of the block's own mod. A kind's
    /// plan runs this half for every block of the plan before the second half of any: a refusal here leaves nothing running.</summary>
    internal void CommitRegistrations()
    {
        if (mod.StagesFor != null && !mod.CommitOpen) throw new InvalidOperationException("a block staged for a kind's plan was committed before the plan: nothing of a plan registers until all of it is checked");
        if (_bootLowering)
        {
            foreach (var (guid, blob) in _programs)
                if (!mod.LateBuilders.ContainsKey(guid)) Sink.Program(mod.Owner, guid, blob);
            foreach (var (section, def) in _clones) Sink.Clone(mod.Owner, section, def);
            foreach (var d in _items) Sink.Item(mod.Owner, d);
            foreach (var d in _recipes) Sink.Recipe(mod.Owner, d);
            return;
        }
        foreach (var (guid, blob) in _programs)
        {
            if (mod.LateBuilders.ContainsKey(guid)) continue;     // BlockRuntime finishes it when content is ready
            // kiln.assets serves it: kiln.abilities registers what it serves, and kiln.gamedata's reference checks find it
            Sink.Program(mod.Owner, guid, blob);
        }
        foreach (var (guid, _) in _programs)
            if (mod.LateBuilders.ContainsKey(guid)) BlockRuntime.AddLate(mod, guid);
        foreach (var rule in _lateRules) BlockRuntime.AddLateRule(mod, rule.Section, rule.Entry, rule.Path, rule.Program);
        foreach (var (section, def) in _clones) Sink.Clone(mod.Owner, section, def);
        foreach (var d in _items) Sink.Item(mod.Owner, d);
        foreach (var d in _recipes) Sink.Recipe(mod.Owner, d);
        foreach (var (section, entry, rules) in _rules) BlockRuntime.AddRules(mod, section, entry, rules);
    }

    /// <summary>The second half: what runs in Kiln because the block exists (triggers, icons, checks at content ready).</summary>
    internal void CommitAfter()
    {
        if (mod.StagesFor != null && !mod.CommitOpen) throw new InvalidOperationException("a block staged for a kind's plan was committed before the plan");
        if (_bootLowering) return;  // a boot generation lowers registrations only; the runtime parts wait for the mod's runtime activation
        foreach (var a in _after) a();
        foreach (var (section, entry, rules, late) in _vfxLates)
        {
            BlockRuntime.AddRules(mod, section, entry, rules);
            BlockRuntime.AddVfxLate(mod, late);
        }
    }

    /// <summary>What this block registers and runs, into a hash: two lowerings that add the same register the same (a kind's plan in a
    /// later content generation, Kinds/KindApply.cs). Items and recipes are in <see cref="Json"/>, which the caller adds.</summary>
    internal void Digest(System.Security.Cryptography.IncrementalHash h)
    {
        void Text(string s)
        {
            h.AppendData(System.Text.Encoding.UTF8.GetBytes(s));
            h.AppendData([0]);
        }
        foreach (var (guid, blob) in _programs)
        {
            Text(guid.ToString());
            h.AppendData(blob);
            h.AppendData([0]);
        }
        foreach (var (section, def) in _clones) Text($"{section}|{KindJson.Canonical(def)}");
        foreach (var (section, entry, rules) in _rules) Text($"{section}|{entry}|{KindJson.Canonical(rules)}");
        foreach (var (section, entry, path, program) in _lateRules) Text($"{section}|{entry}|{path}|{program}");
        foreach (var (section, entry, _, late) in _vfxLates) Text($"{section}|{entry}|{late.Vfx.GameName}");
        Text(_after.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>The names of the game-data clones and new items this block registers (a kind's plan checks them at content ready).</summary>
    internal IEnumerable<string> DefinitionNames =>
        _clones.Select(c => c.Def["name"]?.GetValue<string>() ?? "").Concat(_items.Select(d => d.Name)).Where(n => n.Length > 0);

    /// <summary>How many bytes of programs this block made (a plan's bound).</summary>
    internal long GeneratedBytes => _programs.Sum(p => (long)p.Blob.Length) + Json.ToJsonString().Length;

    public string Summary()
    {
        var parts = new List<string>();
        void Count(string key, string what)
        {
            if (Json[key] is JsonArray a && a.Count > 0) parts.Add($"{a.Count} {what}");
        }
        Count("items", "item(s)"); Count("recipes", "recipe(s)"); Count("templates", "template(s)"); Count("buffs", "buff(s)"); Count("perks", "perk(s)"); Count("sequences", "sequence(s)"); Count("programs", "program(s)");
        if (Json["lootTable"] is JsonObject loot && loot["entries"] is JsonArray entries) parts.Add($"loot table of {entries.Count} entr{(entries.Count == 1 ? "y" : "ies")}");
        if (Json["vfx"] is { } vfx) parts.Add($"VFX {vfx} ({Json["status"] ?? "not built here"})");
        if (Json["material"] is { } material) parts.Add($"material {material} ({Json["status"] ?? "not built here"})");
        if (Json["quest"] is JsonObject quest) parts.Add($"quest {quest["id"]}: {quest["steps"]!.AsArray().Count} step(s), {quest["rewards"]!.AsArray().Count} reward(s)");
        if (Json["dialogue"] is JsonObject dialogue) parts.Add($"dialogue {dialogue["id"]}: {dialogue["nodes"]!.AsArray().Count} node(s)");
        if (Json["window"] is JsonObject window) parts.Add($"{window["kind"]} with {(window["rows"] as JsonArray)?.Count ?? 0} row(s), drawn by players' games");
        if (Json["hudLine"] is JsonObject hud) parts.Add($"HUD line {hud["id"]}, drawn by players' games");
        if (Json["keyBinding"] is JsonObject key) parts.Add($"key {key["id"]} ({key["key"]}), bound on players' games");
        if (Json["affix"] is JsonObject affix) parts.Add($"affix {affix["id"]} ({affix["stat"]}, {affix["tiers"]} tier(s))");
        if (Json["affixPool"] is JsonObject affixPool) parts.Add($"affix pool {affixPool["id"]} of {(affixPool["affixes"] as JsonArray)?.Count ?? 0} affix(es)");
        return parts.Count == 0 ? "effect (compiled where it is used)" : string.Join(", ", parts);
    }
}

/// <summary>What a mod asks of players' games, lowest first: nothing, Kiln (definitions by the content sync), the mod itself (its own assets).</summary>
public enum ClientsLevel
{
    /// <summary>Nothing is asked of players' games: the server does it all.</summary>
    None,
    /// <summary>Kiln: Kiln clients get the mod's definitions from the server by the content sync. Vanilla clients cannot join.</summary>
    Kiln,
    /// <summary>The mod itself: every player needs the mod, for its own assets (a cue, a PNG icon, a model, a key, talents).</summary>
    Mod,
}
