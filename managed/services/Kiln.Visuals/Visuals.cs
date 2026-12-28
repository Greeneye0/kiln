// SPDX-License-Identifier: MIT
// Public static entry point for Kiln.Visuals: entity equipment and glider visual overrides, tint colours (per slot and per
// item), local client try-on preview, and automatic server-to-client synchronization over kiln:visuals / kiln:visuals2.
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>
/// Entity equipment and glider visual overrides (armour, shields, main-hand weapons, and gliders) with priority
/// layering across mods, client-only local try-on preview, and automatic replication to Kiln clients over
/// <c>kiln:visuals</c> v1. Since 0.2.0-dev.32.30.
/// </summary>
/// <remarks>
/// <para><b>Stats isolation.</b> Visual overrides alter only the resolved visual models, spawned visual entities,
/// dyes, and hide/blend masks. Real equipped items, armour stats, weapon perks, gems, damage, hitboxes, durability,
/// and glider flight physics remain untouched.</para>
/// <para><b>Replication and villagers.</b> Server-authoritative calls (<see cref="Set(EntityId, VisualOverride)"/>,
/// <see cref="Clear"/>, <see cref="ClearAll"/>) apply immediately to the local server and sync automatically to all
/// ready Kiln clients over <c>kiln:visuals</c> v1 (<c>required: false</c>). Weapons, shields, and gliders spawn
/// server-replicated entities and are visible to vanilla clients as well, including on villagers and other NPCs with
/// animation-graph attachment slots (pass <see cref="VisualOverrideFlags.ApplyWhenEmpty"/> for empty villager slots);
/// armour overrides render on Kiln clients and leave vanilla clients on the underlying equipped or vanity piece.</para>
/// <para><b>Priority and lifecycle.</b> Multiple mods may override the same entity and slot; higher
/// <see cref="VisualOverride.Priority"/> wins (ties break deterministically by owner). Client-only
/// <see cref="SetLocalPreview(VisualOverride)"/> entries always win locally on this client and are never sent to the
/// server. Unloading a mod automatically removes its overrides, recomputes fallback winners, and syncs deltas.</para>
/// <para><b>Colours</b> (since 0.2.0-dev.32.35, <see cref="ColorsCapability"/>). <see cref="VisualOverride.Colors"/> draws
/// a slot with three tint colours of your choice instead of its dye's (<see cref="VisualOverride.Recolor"/> keeps the worn
/// piece); <see cref="SetItemColors"/> keeps colours on one item, and Kiln applies them to whoever wears or holds it, in
/// its slot. Any mod's override of a slot wins over the colours of the item in it; a local try-on wins over both. Colours
/// reach Kiln clients over <c>kiln:visuals2</c>; players without Kiln (or with an older Kiln) see the dye.</para>
/// <para><b>Body</b> (since 0.2.0-dev.33.17, experimental). <see cref="VisualSlot.Skin"/>, <see cref="VisualSlot.EyeBrows"/>
/// and <see cref="VisualSlot.Eyes"/> take a colour (<see cref="VisualOverride.Recolor"/>, <see cref="VisualColors.Color0"/>);
/// <see cref="VisualSlot.Hair"/> and <see cref="VisualSlot.Beard"/> take a style item, hiding or a colour;
/// <see cref="VisualSlot.BodyHead"/> through <see cref="VisualSlot.BodyFeet"/> replace, add (with
/// <see cref="VisualOverrideFlags.ApplyWhenEmpty"/>) or hide humanoid body parts on the existing player rig. Same layers,
/// try-on and replication as the other slots, over <c>kiln:visuals3</c> (colours, hair, beard) and <c>kiln:visuals4</c>
/// (body parts); the character's saved look (its <c>CharacterSetup</c>) stays vanilla-valid for players without Kiln.
/// <c>Appearance</c> builds on these slots.</para>
/// </remarks>
public static partial class Visuals
{
    /// <summary>Reads the local bounding box of a prop template's model or an item's icon model before placement.
    /// Since 0.2.0-dev.33.7.</summary>
    /// <param name="model">A portable <see cref="GameModelRef"/> identifying the prop or item.</param>
    /// <param name="min">Minimum corner in metres relative to the model pivot, or zero on failure.</param>
    /// <param name="max">Maximum corner in metres relative to the model pivot, or zero on failure.</param>
    /// <returns>True if a nonempty model has readable bounds. Returns false for live handles, missing models,
    /// older runtimes and processes without render data, including dedicated servers.</returns>
    /// <remarks>Call on the tick thread. Scale and rotate the local corners before adding the preview's
    /// position. The centre can be offset from the pivot. This box excludes child models and collision shapes.</remarks>
    [TickThreadOnly, RequiresCapability("visuals.model_ref")]
    public static bool TryGetModelBounds(GameModelRef model, out Vector3 min, out Vector3 max)
    {
        Services.RequireTickThread(nameof(TryGetModelBounds));
        return VisualsNative.TryGetModelBounds(model, out min, out max);
    }

    /// <summary>Capability row for equipment visual overrides (<see cref="VisualSlot.Head"/> through
    /// <see cref="VisualSlot.MainHand"/>).</summary>
    public const string EquipmentCapability = "visuals.equipment";

    /// <summary>Capability row for glider visual overrides (<see cref="VisualSlot.Glider"/>).</summary>
    public const string GliderCapability = "visuals.glider";

    /// <summary>Capability row for server-to-client visual synchronization (<c>kiln:visuals</c> v1).</summary>
    public const string SyncCapability = "visuals.sync";

    /// <summary>Capability row for tint colours (<see cref="VisualOverride.Colors"/>, <see cref="SetItemColors"/>):
    /// kiln.visuals v2 with its equipment hook in and <c>keen::ItemInfo</c>'s colour fields found in the game's type
    /// data. Since 0.2.0-dev.32.35.</summary>
    public const string ColorsCapability = "visuals.colors";

    /// <summary>Capability row for held-weapon mesh glows (<see cref="SetHeldGlow"/>, <see cref="SetLocalHeldGlowPreview"/>):
    /// active on servers (including dedicated servers, which track unequip state and replicate glows over
    /// <c>kiln:visuals_glow</c> v1) and on Kiln clients whose G-buffer shader patch and instance upload tap are active.
    /// Since 0.2.0-dev.33.10.</summary>
    public const string HeldGlowCapability = "visuals.held_glow";

    /// <summary>Capability row for whole-character overlays (<see cref="SetOverlay"/>): on a server (a dedicated server
    /// too) they are kept and sent to Kiln clients; on a client they are also drawn, which needs Kiln's block in the
    /// game's model shaders. Kiln puts it there when an installed mod uses overlays, so a mod enabled while the game runs
    /// may need a restart (the row says so). Since 1.0.</summary>
    public const string OverlayCapability = "visuals.overlay";

    /// <summary>Capability row for hairstyle and beard items and hiding (<see cref="VisualSlot.Hair"/>,
    /// <see cref="VisualSlot.Beard"/>): the equipment hook is in and the game's type data names the hair and beard parts.
    /// On servers and clients. Since 0.2.0-dev.33.17 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    public const string BodyCapability = "visuals.body";

    /// <summary>Capability row for humanoid body-part overrides on the existing player rig (<see cref="VisualSlot.BodyHead"/>
    /// through <see cref="VisualSlot.BodyFeet"/>): the equipment hook is in and the game's type data resolves all 13
    /// remaining <c>BodyPart_*</c> indices. On servers and clients. Since 0.2.0-dev.33.18 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    public const string BodyPartsCapability = "visuals.body_parts";

    /// <summary>Capability row for drawing skin, eyebrow and eye colours (<see cref="VisualSlot.Skin"/>,
    /// <see cref="VisualSlot.EyeBrows"/>, <see cref="VisualSlot.Eyes"/>) on this client. A server never draws: there it is
    /// off (wrong side) and the colours are kept and sent to Kiln clients (<see cref="ColorsCapability"/>). Since
    /// 0.2.0-dev.33.17 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    public const string BodyColorsCapability = "visuals.body_colors";

    /// <summary>Capability row for drawing hair and beard colours (<see cref="VisualSlot.Hair"/>,
    /// <see cref="VisualSlot.Beard"/> with <see cref="VisualOverride.Colors"/>) on this client, as
    /// <see cref="BodyColorsCapability"/>. Since 0.2.0-dev.33.17 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    public const string HairColorsCapability = "visuals.hair_colors";

    /// <summary>Capability row for the breeze on swinging lines (<c>wind</c> of a model's chains and of a bone set's lines). Client. Off, the
    /// lines hang as if they had none. Since 0.2.0-dev.33.42 (mod API 0.2.82).</summary>
    public const string LineWindCapability = "visuals.line_wind";

    /// <summary>True when equipment visual overrides (<see cref="EquipmentCapability"/>) are active in this process. Any thread.</summary>
    [AnyThread, CapabilityGuard(EquipmentCapability)]
    public static bool Available => VisualsCaps.EquipmentOn;

    /// <summary>True when glider visual overrides (<see cref="GliderCapability"/>) are active in this process. Any thread.</summary>
    [AnyThread, CapabilityGuard(GliderCapability)]
    public static bool GliderAvailable => VisualsCaps.GliderOn;

    /// <summary>True when tint colours (<see cref="ColorsCapability"/>) are available in this process. Any thread. Since
    /// 0.2.0-dev.32.35.</summary>
    [AnyThread, CapabilityGuard(ColorsCapability)]
    public static bool ColorsAvailable => VisualsRuntime.IsColorsAvailable();

    /// <summary>True when hairstyle and beard items and hiding (<see cref="BodyCapability"/>) are available in this process.
    /// Body colours need only <see cref="ColorsAvailable"/>. Any thread. Since 0.2.0-dev.33.17 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    [AnyThread, CapabilityGuard(BodyCapability)]
    public static bool BodyAvailable => VisualsRuntime.IsBodyAvailable();

    /// <summary>True when humanoid body-part overrides (<see cref="BodyPartsCapability"/>, <see cref="VisualSlot.BodyHead"/>
    /// through <see cref="VisualSlot.BodyFeet"/>) are available in this process. Any thread. Since 0.2.0-dev.33.18
    /// (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    [AnyThread, CapabilityGuard(BodyPartsCapability)]
    public static bool BodyPartsAvailable => VisualsRuntime.IsBodyPartsAvailable();

    /// <summary>True when held-weapon mesh glows (<see cref="HeldGlowCapability"/>) are available in this process.
    /// On a dedicated server this is true whenever <see cref="Visuals"/> can store and replicate glows to Kiln clients;
    /// on a client (including hosted play) it requires the native G-buffer shader patch and instance upload hooks.
    /// Any thread. Since 0.2.0-dev.33.10.</summary>
    [AnyThread, CapabilityGuard(HeldGlowCapability)]
    public static bool HeldGlowAvailable => VisualsCaps.HeldGlowOn;

    /// <summary>True when whole-character overlays (<see cref="OverlayCapability"/>) are available in this process. Any
    /// thread. Since 1.0.</summary>
    [AnyThread, CapabilityGuard(OverlayCapability)]
    public static bool OverlayAvailable => VisualsOverlayRuntime.IsAvailable();

    /// <summary>Keeps the three dye colours on one item until <see cref="ClearItemColors"/>. Clients use them
    /// on parts with dye masks. For weapons without masks use <see cref="SetItemTint"/> instead.
    /// The colours stay with the item through moves
    /// between players and chests, saves and restarts (kept with InstanceData under Kiln's owner <c>kiln:visuals</c>), and
    /// go when the item is destroyed. An armour piece shows them only while it is the piece the slot draws (a vanity piece
    /// over it hides it). Any mod's override of the slot (<see cref="Set(EntityId, VisualOverride)"/>) wins over them;
    /// a local try-on wins over both on that client. Applied within a server step. Since 0.2.0-dev.32.35.</summary>
    /// <param name="item">The item (from an inventory read, <c>Items.Equipped</c>, <c>Items.Held</c>, a give or a move).</param>
    /// <param name="colors">The three tint colours.</param>
    /// <exception cref="ArgumentException"><paramref name="item"/> is none, stamp-less or stale.</exception>
    /// <exception cref="InvalidOperationException">Not on the server tick thread.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="ColorsCapability"/> or <c>saves.instance_data</c> is unavailable.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability(ColorsCapability), RequiresCapability("saves.instance_data")]
    public static void SetItemColors(ItemInstanceRef item, VisualColors colors) =>
        VisualsItemColors.Set(item, colors);

    /// <summary>Removes the tint colours <see cref="SetItemColors"/> kept on <paramref name="item"/>; its wearer goes back to
    /// the item's dye within a server step. Since 0.2.0-dev.32.35.</summary>
    /// <param name="item">The item.</param>
    /// <returns>True when the item had colours; false when it had none or the reference is stale.</returns>
    /// <exception cref="ArgumentException"><paramref name="item"/> is none or stamp-less.</exception>
    /// <exception cref="InvalidOperationException">Not on the server tick thread.</exception>
    /// <exception cref="KilnUnavailableException"><c>saves.instance_data</c> is unavailable.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("saves.instance_data")]
    public static bool ClearItemColors(ItemInstanceRef item) =>
        VisualsItemColors.Clear(item);

    /// <summary>The tint colours kept on <paramref name="item"/> (<see cref="SetItemColors"/>), or null when it has none.
    /// Since 0.2.0-dev.32.35.</summary>
    /// <param name="item">The item.</param>
    /// <returns>The item's colours, or null (also for a stale reference).</returns>
    /// <exception cref="ArgumentException"><paramref name="item"/> is none or stamp-less.</exception>
    /// <exception cref="InvalidOperationException">Not on the server tick thread.</exception>
    /// <exception cref="KilnUnavailableException"><c>saves.instance_data</c> is unavailable.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("saves.instance_data")]
    public static VisualColors? ItemColors(ItemInstanceRef item) =>
        VisualsItemColors.Get(item);

    /// <summary>Sets or clears the calling mod's server-authoritative visual override for one slot on
    /// <paramref name="entity"/> and syncs any change in the winning override to ready Kiln clients.</summary>
    /// <param name="entity">Target entity (player, villager, or other animated NPC); must not be <see cref="EntityId.None"/>.</param>
    /// <param name="entry">The override to apply (<see cref="VisualOverride.Show"/>, <see cref="VisualOverride.Hide"/>,
    /// <see cref="VisualOverride.Recolor"/>, or <see cref="VisualOverride.Clear"/>).</param>
    /// <exception cref="ArgumentException"><paramref name="entity"/> is <see cref="EntityId.None"/>, or
    /// <paramref name="entry"/> has an invalid slot, flags, or item id.</exception>
    /// <exception cref="InvalidOperationException">Not called on the server tick thread, called on a joined client, or called outside mod code.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="EquipmentCapability"/> (for armour, shield, or main-hand
    /// slots), <see cref="GliderCapability"/> (for <see cref="VisualSlot.Glider"/>), or <see cref="ColorsCapability"/>
    /// (for an entry with <see cref="VisualOverride.Colors"/>) is unavailable.</exception>
    /// <example><code>
    /// // Server or client: hide the helmet this entity wears. It keeps the item and its stats.
    /// Visuals.Set(player.Entity, VisualOverride.Hide(VisualSlot.Head));
    /// // later
    /// Visuals.Set(player.Entity, VisualOverride.Clear(VisualSlot.Head));
    /// </code></example>
    [ServerOnly, TickThreadOnly, RequiresCapability(EquipmentCapability)]
    public static void Set(EntityId entity, VisualOverride entry) =>
        VisualsRuntime.Set(entity, entry);

    /// <summary>Atomically sets or clears a batch of the calling mod's server-authoritative visual overrides on
    /// <paramref name="entity"/> and syncs any winning changes to ready Kiln clients.</summary>
    /// <param name="entity">Target entity (player, villager, or other animated NPC); must not be <see cref="EntityId.None"/>.</param>
    /// <param name="entries">Overrides to apply in order; later entries for the same slot overwrite earlier ones for the calling mod.</param>
    /// <exception cref="ArgumentException"><paramref name="entity"/> is <see cref="EntityId.None"/>, or any entry has
    /// an invalid slot, flags, or item id.</exception>
    /// <exception cref="InvalidOperationException">Not called on the server tick thread, called on a joined client, or called outside mod code.</exception>
    /// <exception cref="KilnUnavailableException">A required slot capability (<see cref="EquipmentCapability"/> or
    /// <see cref="GliderCapability"/>), or <see cref="ColorsCapability"/> for an entry with colours, is unavailable.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability(EquipmentCapability)]
    public static void Set(EntityId entity, ReadOnlySpan<VisualOverride> entries) =>
        VisualsRuntime.SetBatch(entity, entries);

    /// <summary>Clears the calling mod's server-authoritative visual override for <paramref name="slot"/> on
    /// <paramref name="entity"/>, falling back to any lower-priority mod override and syncing any winning change.</summary>
    /// <param name="entity">Target entity; must not be <see cref="EntityId.None"/>.</param>
    /// <param name="slot">The visual slot to clear for the calling mod.</param>
    /// <exception cref="ArgumentException"><paramref name="entity"/> is <see cref="EntityId.None"/> or
    /// <paramref name="slot"/> is not a valid <see cref="VisualSlot"/>.</exception>
    /// <exception cref="InvalidOperationException">Not called on the server tick thread, called on a joined client, or called outside mod code.</exception>
    [ServerOnly, TickThreadOnly]
    public static void Clear(EntityId entity, VisualSlot slot) =>
        VisualsRuntime.Clear(entity, slot);

    /// <summary>Clears all of the calling mod's server-authoritative visual overrides on <paramref name="entity"/>,
    /// leaving other mods' overrides intact and syncing any winning changes.</summary>
    /// <param name="entity">Target entity; must not be <see cref="EntityId.None"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="entity"/> is <see cref="EntityId.None"/>.</exception>
    /// <exception cref="InvalidOperationException">Not called on the server tick thread, called on a joined client, or called outside mod code.</exception>
    [ServerOnly, TickThreadOnly]
    public static void ClearAll(EntityId entity) =>
        VisualsRuntime.ClearAll(entity);

    /// <summary>Returns the current effective winning visual override for <paramref name="slot"/> on
    /// <paramref name="entity"/> across all active layers (including local preview on this client), or null when no
    /// override is active. Any thread.</summary>
    /// <param name="entity">The entity to query.</param>
    /// <param name="slot">The visual slot to query.</param>
    /// <returns>The winning <see cref="VisualOverride"/>, or null if none is active.</returns>
    /// <exception cref="ArgumentException"><paramref name="slot"/> is not a valid <see cref="VisualSlot"/>.</exception>
    [AnyThread]
    public static VisualOverride? Effective(EntityId entity, VisualSlot slot) =>
        VisualsRuntime.Effective(entity, slot);

    /// <summary>Sets or clears a client-only local preview override for one slot on the local player. Local preview
    /// entries always take precedence over synced server overrides on this client, are never sent to the server, and
    /// are cleared automatically when disconnecting, changing worlds, or unloading the mod. A try-on of colours is a
    /// preview with <see cref="VisualOverride.Colors"/> (<see cref="VisualOverride.Recolor"/>, needs
    /// <see cref="ColorsCapability"/>): it shows on the player in the world, not in <c>UiCharacterPreview</c>.</summary>
    /// <param name="entry">The local preview override to apply or clear.</param>
    /// <exception cref="ArgumentException"><paramref name="entry"/> has an invalid slot, flags, or item id.</exception>
    /// <exception cref="InvalidOperationException">Called on a dedicated server or outside mod code.</exception>
    /// <exception cref="KilnUnavailableException">A required slot capability (<see cref="EquipmentCapability"/> or
    /// <see cref="GliderCapability"/>) is unavailable.</exception>
    /// <seealso cref="Effective"/>
    [ClientOnly, AnyThread, RequiresCapability(EquipmentCapability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetLocalPreview(VisualOverride entry) =>
        VisualsRuntime.SetLocalPreview(entry, Assembly.GetCallingAssembly());

    /// <summary>Atomically sets or clears a batch of client-only local preview overrides on the local player. Local
    /// preview entries take precedence over synced server overrides on this client, are never sent to the server, and
    /// are cleared automatically when disconnecting, changing worlds, or unloading the mod.</summary>
    /// <param name="entries">Local preview overrides to apply in order.</param>
    /// <exception cref="ArgumentException">Any entry has an invalid slot, flags, or item id.</exception>
    /// <exception cref="InvalidOperationException">Called on a dedicated server or outside mod code.</exception>
    /// <exception cref="KilnUnavailableException">A required slot capability (<see cref="EquipmentCapability"/> or
    /// <see cref="GliderCapability"/>) is unavailable.</exception>
    [ClientOnly, AnyThread, RequiresCapability(EquipmentCapability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetLocalPreview(ReadOnlySpan<VisualOverride> entries) =>
        VisualsRuntime.SetLocalPreviewBatch(entries, Assembly.GetCallingAssembly());

    /// <summary>Clears the calling mod's client-only local preview override for <paramref name="slot"/> on the local
    /// player, revealing any underlying synced server override or real equipped look.</summary>
    /// <param name="slot">The visual slot to clear from local preview.</param>
    /// <exception cref="ArgumentException"><paramref name="slot"/> is not a valid <see cref="VisualSlot"/>.</exception>
    /// <exception cref="InvalidOperationException">Called on a dedicated server or outside mod code.</exception>
    [ClientOnly, AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ClearLocalPreview(VisualSlot slot) =>
        VisualsRuntime.ClearLocalPreview(slot, Assembly.GetCallingAssembly());

    /// <summary>Clears all of the calling mod's client-only local preview overrides on the local player.</summary>
    /// <exception cref="InvalidOperationException">Called on a dedicated server or outside mod code.</exception>
    /// <seealso cref="Effective"/>
    [ClientOnly, AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ClearAllLocalPreview() =>
        VisualsRuntime.ClearAllLocalPreview(Assembly.GetCallingAssembly());

    /// <summary>Raised on the server tick thread when the winning server-authoritative visual override for an
    /// <c>(entity, slot)</c> pair actually changes (from <see cref="Set(EntityId, VisualOverride)"/>,
    /// <see cref="Clear"/>, <see cref="ClearAll"/>, player departure, entity despawn, or mod unload). Owned by the
    /// subscribing mod and removed automatically when that mod unloads.</summary>
    public static event Action<EntityId, VisualSlot>? EffectiveChanged
    {
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        add => VisualsRuntime.AddEffectiveChanged(value, Assembly.GetCallingAssembly());
        remove => VisualsRuntime.RemoveEffectiveChanged(value);
    }

    /// <summary>Sets or updates the calling mod's server-authoritative emissive glow on <paramref name="entity"/>'s
    /// held weapon mesh(es) and replicates the winning glow to all ready Kiln clients over <c>kiln:visuals_glow</c> v1
    /// (<c>required: false</c>; vanilla clients ignore it safely without errors). When
    /// <see cref="WeaponGlow.ClearOnUnequip"/> is true (the default), the server automatically clears this glow when the
    /// entity unequips or switches away from the weapon held at call time. Since 0.2.0-dev.33.10.</summary>
    /// <param name="entity">Target entity (player, villager, or NPC holding a weapon); must not be <see cref="EntityId.None"/>.</param>
    /// <param name="glow">Glow colour, intensity, optional pulse settings, unequip behaviour, and priority.</param>
    /// <exception cref="ArgumentException"><paramref name="entity"/> is <see cref="EntityId.None"/>, or
    /// <paramref name="glow"/> has invalid intensity or pulse parameters.</exception>
    /// <exception cref="InvalidOperationException">Not called on the server tick thread, called on a joined client, or called outside mod code.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="HeldGlowCapability"/> is unavailable.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability(HeldGlowCapability)]
    public static void SetHeldGlow(EntityId entity, WeaponGlow glow) =>
        VisualsRuntime.SetHeldGlow(entity, glow);

    /// <summary>Clears the calling mod's server-authoritative held-weapon glow on <paramref name="entity"/>, falling
    /// back to any lower-priority mod glow and syncing any winning change to ready Kiln clients.
    /// Since 0.2.0-dev.33.10.</summary>
    /// <param name="entity">Target entity; must not be <see cref="EntityId.None"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="entity"/> is <see cref="EntityId.None"/>.</exception>
    /// <exception cref="InvalidOperationException">Not called on the server tick thread, called on a joined client, or called outside mod code.</exception>
    [ServerOnly, TickThreadOnly]
    public static void ClearHeldGlow(EntityId entity) =>
        VisualsRuntime.ClearHeldGlow(entity);

    /// <summary>Returns the current effective winning held-weapon glow on <paramref name="entity"/> across all active
    /// layers (including any client local preview on the local player), or null when no glow is active. Any thread.
    /// Since 0.2.0-dev.33.10.</summary>
    /// <param name="entity">The entity to query.</param>
    /// <returns>The winning <see cref="WeaponGlow"/>, or null if none is active.</returns>
    [AnyThread]
    public static WeaponGlow? EffectiveHeldGlow(EntityId entity) =>
        VisualsRuntime.EffectiveHeldGlow(entity);

    /// <summary>Sets a client-only local preview glow on the local player's held weapon. Local preview glows always
    /// take precedence locally over synced server glows on this client, are never sent to the server, and clear
    /// automatically when disconnecting, changing worlds, or unloading the mod. Since 0.2.0-dev.33.10.</summary>
    /// <param name="glow">Glow parameters to preview locally.</param>
    /// <exception cref="ArgumentException"><paramref name="glow"/> has invalid intensity or pulse parameters.</exception>
    /// <exception cref="InvalidOperationException">Called on a dedicated server or outside mod code.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="HeldGlowCapability"/> is unavailable on this client.</exception>
    /// <seealso cref="EffectiveHeldGlow"/>
    [ClientOnly, AnyThread, RequiresCapability(HeldGlowCapability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetLocalHeldGlowPreview(WeaponGlow glow) =>
        VisualsRuntime.SetLocalHeldGlowPreview(glow, Assembly.GetCallingAssembly());

    /// <summary>Clears the calling mod's client-only local held-weapon glow preview on the local player, revealing any
    /// underlying synced server glow. Since 0.2.0-dev.33.10.</summary>
    /// <exception cref="InvalidOperationException">Called on a dedicated server or outside mod code.</exception>
    [ClientOnly, AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ClearLocalHeldGlowPreview() =>
        VisualsRuntime.ClearLocalHeldGlowPreview(Assembly.GetCallingAssembly());

    /// <summary>Raised on the server tick thread when the winning server-authoritative held-weapon glow on an entity
    /// changes (from <see cref="SetHeldGlow"/>, <see cref="ClearHeldGlow"/>, automatic unequip clear, player departure,
    /// entity despawn, or mod unload). Owned by the subscribing mod and removed automatically when that mod unloads.
    /// Since 0.2.0-dev.33.10.</summary>
    public static event Action<EntityId, WeaponGlow?>? HeldGlowChanged
    {
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        add => VisualsRuntime.AddHeldGlowChanged(value, Assembly.GetCallingAssembly());
        remove => VisualsRuntime.RemoveHeldGlowChanged(value);
    }

    // ---- Whole-character overlays (1.0) ----

    /// <summary>Draws a mod's own image (or a colour) over everything one character wears and holds: blood, mud, ash,
    /// snow. Adds a layer, or replaces this mod's layer with the same <see cref="OverlayLayer.Key"/>, fading from the
    /// strength shown now over <see cref="OverlayLayer.FadeTime"/>. Every mod's layers are drawn, the higher
    /// <see cref="OverlayLayer.Priority"/> on top (then by mod and key). Players, humanoid NPCs and villagers with what
    /// they wear and hold, and creatures with their own model; an entity without such a model shows nothing. A layer
    /// belongs to the entity id and to this mod instance: it goes when the entity does and when the mod unloads. Players
    /// see it when their client runs Kiln with this mod installed (Kiln does not send the image). Not drawn in inventory
    /// and character-editor previews, on see-through materials or on glowing parts. Since 1.0.</summary>
    /// <param name="entity">The character; not <see cref="EntityId.None"/>.</param>
    /// <param name="layer">What to draw and how strong.</param>
    /// <exception cref="ArgumentException"><paramref name="entity"/> is <see cref="EntityId.None"/>, a value of
    /// <paramref name="layer"/> is out of its range, or its <see cref="OverlayLayer.Texture"/> is missing or no PNG.</exception>
    /// <exception cref="InvalidOperationException">Not on the server tick thread, or outside mod code.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="OverlayCapability"/> is unavailable.</exception>
    /// <remarks>A call from a mod that already unloaded does nothing.</remarks>
    [ServerOnly, TickThreadOnly, RequiresCapability(OverlayCapability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetOverlay(EntityId entity, OverlayLayer layer) =>
        VisualsOverlayRuntime.Set(entity, layer, Assembly.GetCallingAssembly());

    /// <summary>Takes this mod's layer with <paramref name="key"/> off <paramref name="entity"/>, at once or fading to
    /// nothing over <paramref name="fadeTime"/> seconds. Since 1.0.</summary>
    /// <param name="entity">The character; not <see cref="EntityId.None"/>.</param>
    /// <param name="key">The layer's <see cref="OverlayLayer.Key"/>.</param>
    /// <param name="fadeTime">Seconds to fade out, from 0.</param>
    /// <returns>True when this mod had that layer there.</returns>
    /// <exception cref="ArgumentException"><paramref name="entity"/> is <see cref="EntityId.None"/>, or
    /// <paramref name="key"/> or <paramref name="fadeTime"/> is out of range.</exception>
    /// <exception cref="InvalidOperationException">Not on the server tick thread, or outside mod code.</exception>
    [ServerOnly, TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool ClearOverlay(EntityId entity, string key = "", float fadeTime = 0f) =>
        VisualsOverlayRuntime.Clear(entity, key, fadeTime, Assembly.GetCallingAssembly());

    /// <summary>Takes every layer this mod put on <paramref name="entity"/> off, as <see cref="ClearOverlay"/> does one.
    /// Since 1.0.</summary>
    /// <param name="entity">The character; not <see cref="EntityId.None"/>.</param>
    /// <param name="fadeTime">Seconds to fade out, from 0.</param>
    /// <returns>True when this mod had a layer there.</returns>
    /// <exception cref="ArgumentException"><paramref name="entity"/> is <see cref="EntityId.None"/>, or
    /// <paramref name="fadeTime"/> is out of range.</exception>
    /// <exception cref="InvalidOperationException">Not on the server tick thread, or outside mod code.</exception>
    [ServerOnly, TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool ClearOverlays(EntityId entity, float fadeTime = 0f) =>
        VisualsOverlayRuntime.ClearAll(entity, fadeTime, Assembly.GetCallingAssembly());

    /// <summary>This mod's layer with <paramref name="key"/> on <paramref name="entity"/>, or null. On a joined client it
    /// is the server's state as received. A preview (<see cref="SetLocalOverlayPreview"/>) is not part of it. Any thread.
    /// Since 1.0.</summary>
    /// <param name="entity">The character.</param>
    /// <param name="key">The layer's <see cref="OverlayLayer.Key"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="key"/> is too long.</exception>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static OverlayState? OverlayOf(EntityId entity, string key = "") =>
        VisualsOverlayRuntime.Of(entity, key, Assembly.GetCallingAssembly());

    /// <summary>Every mod's layers on <paramref name="entity"/>, the bottom one first; empty when it has none. Any thread.
    /// Since 1.0.</summary>
    /// <param name="entity">The character.</param>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IReadOnlyList<OverlayState> OverlaysOf(EntityId entity) =>
        VisualsOverlayRuntime.All(entity, Assembly.GetCallingAssembly());

    /// <summary>Raised when the layers on an entity change: set, cleared, or gone with the entity or a mod. Not for each
    /// step of a fade. On the server tick thread; on a joined client on its main thread, when the server's change arrives
    /// and when the client leaves the world. Removed when the subscribing mod unloads. Since 1.0.</summary>
    public static event Action<EntityId>? OverlaysChanged
    {
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        add => VisualsOverlayRuntime.AddChanged(value, Assembly.GetCallingAssembly());
        remove => VisualsOverlayRuntime.RemoveChanged(value);
    }

    /// <summary>Shows a layer on the local player on this client only (a try-on): it takes the place of this mod's layer
    /// with the same key and sits above others of the same priority, is never sent to the server, and goes when the
    /// player leaves the world, gets a new character or the mod unloads. Since 1.0.</summary>
    /// <param name="layer">What to draw.</param>
    /// <exception cref="ArgumentException">As <see cref="SetOverlay"/>.</exception>
    /// <exception cref="InvalidOperationException">Called on a dedicated server or outside mod code.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="OverlayCapability"/> is unavailable on this client.</exception>
    [ClientOnly, AnyThread, RequiresCapability(OverlayCapability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetLocalOverlayPreview(OverlayLayer layer) =>
        VisualsOverlayRuntime.SetPreview(layer, Assembly.GetCallingAssembly());

    /// <summary>Takes this mod's preview with <paramref name="key"/> off the local player. Since 1.0.</summary>
    /// <param name="key">The preview's <see cref="OverlayLayer.Key"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="key"/> is too long.</exception>
    /// <exception cref="InvalidOperationException">Called on a dedicated server or outside mod code.</exception>
    [ClientOnly, AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ClearLocalOverlayPreview(string key = "") =>
        VisualsOverlayRuntime.ClearPreview(key, Assembly.GetCallingAssembly());

    /// <summary>This mod's preview with <paramref name="key"/> on the local player, or null. Since 1.0.</summary>
    /// <param name="key">The preview's <see cref="OverlayLayer.Key"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="key"/> is too long.</exception>
    /// <exception cref="InvalidOperationException">Called on a dedicated server.</exception>
    [ClientOnly, AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static OverlayLayer? LocalOverlayPreview(string key = "") =>
        VisualsOverlayRuntime.PreviewOf(key, Assembly.GetCallingAssembly());
}
