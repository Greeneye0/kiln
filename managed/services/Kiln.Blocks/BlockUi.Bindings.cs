// SPDX-License-Identifier: MIT
// BlockUi.Bindings: a mod's own data for its tables, trees and values (dossier 09 §4.2, §5.2), bound as mod.<id>.
namespace Kiln;

public static partial class BlockUi
{
    /// <summary>
    /// A mod's own data for its UI blocks: define a source (a scalar, rows or a tree with typed fields) before the blocks
    /// that bind it as <c>mod.&lt;id&gt;</c>, on every side, then publish snapshots of it from any thread where there is an
    /// overlay (<c>ui.blocks.bindings</c>). Windows show the last committed
    /// publication; the mod's code is never called from a frame.
    /// <code>
    /// BlockUi.Bindings.Define("quests", new UiDataSchema(UiDataShape.Rows, Fields: [new("name", UiScalarType.String), new("done", UiScalarType.Bool)]));
    /// await BlockUi.Bindings.Publish("quests", new UiDataSnapshot.Rows([new("q1", new Dictionary&lt;string, UiScalar&gt; { ["name"] = new UiScalar.String("Find the spring"), ["done"] = new UiScalar.Bool(false) })]));
    /// </code>
    /// </summary>
    public static class Bindings
    {
        /// <summary>The capability of mods' own data.</summary>
        public const string Capability = "ui.blocks.bindings";

        /// <summary>Declares a data source of this mod (at most 64). Refused when the id is taken. Works on every side, a
        /// dedicated server included: the windows that bind <c>mod.&lt;id&gt;</c> are checked and kept there too, so define
        /// the source on every side and publish where there is an overlay. A call of a mod that already unloaded (a late
        /// call: from a thread, a timer or an await that resumes after the unload) is refused <c>Unloaded</c> and adds
        /// nothing, so the same mod loaded again defines the id (from a thread or a timer too, since 1.0).</summary>
        /// <exception cref="ArgumentException">A bad id or schema (fields: at most 16, ids <c>[a-z][a-z0-9_-]{0,63}</c>, none of the built-in key/label/parent/depth).</exception>
        /// <exception cref="InvalidOperationException">Called outside a mod's code.</exception>
        /// <seealso cref="Schema"/>
        /// <seealso cref="Defined"/>
        [AnyThread]
        public static UiDataRegistration Define(string id, UiDataSchema schema)
        {
            if (!TryMod("BlockUi.Bindings.Define", out var mod, out var caller)) return new UiDataRegistration(false, Unloaded(caller), id, null);
            return UiDataRegistry.Define(mod, id, schema, caller);
        }

        /// <summary>Publishes a snapshot of a source: copied and checked at once, committed at Kiln's next service tick
        /// (UiBindingValueChangedEvent then comes on the game's main thread). A
        /// tree with a repeated key, a missing parent or a loop, or rows with a repeated key, are refused whole (the last
        /// publication stays); a newer publication before the commit makes this one Superseded. A mod that already unloaded
        /// publishes nothing: <c>Unloaded</c> (a late call: from a thread, a timer or an await; from a thread or a timer too,
        /// and where there is no overlay, since 1.0). Code Kiln runs for a mod as it unloads still meets the overlay and snapshot
        /// checks it made before 1.0, then publishes nothing: <c>Unloaded</c>.</summary>
        /// <exception cref="ArgumentException">The snapshot does not fit the schema (shape, a missing field, a field's type).</exception>
        /// <exception cref="InvalidOperationException">Called outside a mod's code.</exception>
        /// <exception cref="KilnUnavailableException"><c>ui.blocks.bindings</c> is off.</exception>
        /// <seealso cref="Current"/>
        [ClientOnly, AnyThread, RequiresCapability(Capability)]
        public static Task<UiDataPublishResult> Publish(string id, UiDataSnapshot snapshot)
        {
            // a late call (code of the mod after it unloaded: its thread, a timer, an await) publishes nothing, before the
            // overlay check; a call from no mod's code still meets the overlay check first, as in 33.23. The unloading
            // instance's own call (Kiln running its code as it unloads) meets 33.23's overlay and snapshot checks, then
            // publishes nothing: UiDataRegistry.Publish answers Unloaded for it, logged once
            if (!ModContext.TryCallerOrRetired("BlockUi.Bindings.Publish", out var caller)) return Task.FromResult(new UiDataPublishResult(false, Unloaded(caller), 0));
            if (!UiRuntime.Active) throw new KilnUnavailableException(Capability, "no overlay here: mods' data is shown only on a player's game");
            return UiDataRegistry.Publish(ModId(caller), id, snapshot, caller);
        }

        /// <summary>The schema of this mod's data source <paramref name="id"/>, as <see cref="Define"/> took it; null when
        /// this mod has none of that id (never defined, or its registration was disposed, or the mod unloaded: also for a
        /// late call of the unloaded mod, while the same mod loaded again has its own). Another
        /// mod's source of the same id is not this one. Every side, like Define. Since 1.0.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="id"/> is null.</exception>
        /// <exception cref="InvalidOperationException">Called outside a mod's code.</exception>
        [AnyThread]
        public static UiDataSchema? Schema(string id)
        {
            ArgumentNullException.ThrowIfNull(id);
            return Reader("BlockUi.Bindings.Schema") is { } mod ? UiDataRegistry.SchemaOf(mod, id) : null;
        }

        /// <summary>The ids of this mod's data sources now (<see cref="Define"/>d and not disposed), in ordinal order. A new
        /// list each call; empty for a mod that already unloaded. Every side. Since 1.0.</summary>
        /// <exception cref="InvalidOperationException">Called outside a mod's code.</exception>
        [AnyThread]
        public static IReadOnlyList<string> Defined => Reader("BlockUi.Bindings.Defined") is { } mod ? UiDataRegistry.IdsOf(mod) : [];

        /// <summary>The last committed publication of this mod's data source <paramref name="id"/> (what windows show), in
        /// the terms <see cref="Publish"/> took, with the version it was committed at. Null before the first commit, when
        /// this mod has no source of that id, and for a mod that already unloaded. Since 1.0.</summary>
        /// <remarks>A publication shows here once its Publish task completed Ok (at Kiln's next service tick), not while it
        /// waits; one refused or superseded never does. A tree's nodes come each before its children, children in the
        /// order they were given. A dedicated server, where Publish is refused, answers null. Needs no capability (null
        /// without <c>ui.blocks.bindings</c>). The value is a new copy each call.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="id"/> is null.</exception>
        /// <exception cref="InvalidOperationException">Called outside a mod's code.</exception>
        [AnyThread]
        public static UiDataPublication? Current(string id)
        {
            ArgumentNullException.ThrowIfNull(id);
            return Reader("BlockUi.Bindings.Current") is { } mod ? UiDataRegistry.PublicationOf(mod, id) : null;
        }

        // The calling mod's id for a read; null for a mod that already unloaded (a late call): its sources went with it,
        // and the same mod loaded again has its own under the same id.
        private static string? Reader(string api) => TryMod(api, out var mod, out _) ? mod : null;

        // The calling mod (its id owns the data). False for a late call (code of a mod that already unloaded: its thread, a
        // timer, an await; logged once), with what is known of the mod.
        private static bool TryMod(string api, out string mod, out ModContext? caller)
        {
            mod = "";
            if (!ModContext.TryCaller(api, out caller)) return false;
            mod = ModId(caller);
            return true;
        }

        private static string ModId(ModContext? caller) =>
            caller?.Info.Id ?? throw new InvalidOperationException("BlockUi.Bindings is called from a mod's code: there is no mod here to own the data");

        private static string Unloaded(ModContext? gone) =>
            $"{UiStateReasons.Unloaded}: {(gone is null ? "the mod" : "mod " + gone.Info.Id)} unloaded";
    }
}
