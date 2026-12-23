// SPDX-License-Identifier: MIT
// The Gate's instance records saved with the world (G1b; out/gate-design/DESIGN.md 2.5, docs/kiln/services/saves.md
// "The Gate's records"): one bundle per instance registry, scope gate/<registry>, in the same generations as every mod's
// data, so a world file of revision R always pairs with the Gate records of R (the crash rule of kiln.saves holds
// unchanged). The records themselves (format 1, migration, the load rules: matching, parking, removal at load) are the
// core's (native/core/src/services/gate_save.cpp, kiln.internal.gate.records); Kiln.Saves stores the bundles and answers
// the core's questions about keys and mods (GateKeys). Tick thread.
namespace Kiln;

internal static class GateRecords
{
    internal const string Prefix = "gate/";

    /// <summary>The core's side (kiln.internal.gate.records), or a test's fake.</summary>
    internal interface ICore
    {
        /// <summary>The bundles of a loaded generation (scope after "gate/", bundle text), and its revision (0: none).</summary>
        void Load(IReadOnlyList<(string Scope, string Text)> bundles, uint revision);

        /// <summary>This staging's bundles; null when the core could not stage (then the loaded ones are kept as they are).</summary>
        IReadOnlyList<(string Scope, string Text)>? Stage(uint revision);

        void Pump();
        void Close();
        string? Report();

        /// <summary>The server's session ends (a stop: the mods unload before the final save): their revokes are no removal.</summary>
        void SessionEnding();

        /// <summary>An item a player carried away is back as another entity (review of G8p): the Gate's cells of its old key move
        /// to the new one (gate_host.h rekey).</summary>
        void Rekey(uint kind, ulong fromA, ulong fromB, ulong toA, ulong toB) { }
    }

    /// <summary>Tests: a fake core (null: the native one).</summary>
    internal static ICore? CoreOverride;

    private static readonly List<(string Scope, string Text)> Absorbed = [];
    private static uint _revision;
    private static bool _read, _started;
    private static ICore? _native;
    private static bool _looked, _unavailableLogged;

    /// <summary>The core's records table, or null (an older core or kiln.saves: the bundles are kept as they were loaded).</summary>
    private static ICore? Core
    {
        get
        {
            if (CoreOverride is { } fake) return fake;
            if (_looked) return _native;
            _looked = true;
            _native = GateSaveNative.Open(out var why);
            if (_native is null && !_unavailableLogged)
            {
                _unavailableLogged = true;
                SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: the Gate's records are not kept on this build ({why}); saved ones stay as they are");
            }
            return _native;
        }
    }

    /// <summary>Tests: forget the native table looked up and the world's state.</summary>
    internal static void Reset()
    {
        Absorbed.Clear();
        _read = _started = false;
        _revision = 0;
        _looked = _unavailableLogged = false;
        _native = null;
    }

    /// <summary>The store read a gate/ bundle of the loaded generation.</summary>
    internal static void Absorb(string scope, string text) => Absorbed.Add((scope, text));

    /// <summary>The store read its generation (revision 0: none, or a new world). The records are handed to the core when
    /// the world's matching starts (<see cref="StartMatching"/>), when entities can be found and mods are loaded.</summary>
    internal static void Read(uint revision)
    {
        _revision = revision;
        _read = true;
        _started = false;
    }

    /// <summary>The world's matching starts (WorldStore: with EntityData's and InstanceData's): the core decides each saved
    /// record now (and in the pump, for the keys that wait).</summary>
    internal static void StartMatching()
    {
        if (!_read || _started || Core is not { } core) return;
        _started = true;
        GateKeys.Shared.BeginLoad(Absorbed);
        core.Load(Absorbed, _revision);
    }

    /// <summary>The store let the world's data go (a load of another generation, a hosted world's close).</summary>
    internal static void Clear()
    {
        var started = _started;
        Absorbed.Clear();
        _read = _started = false;
        _revision = 0;
        if (started) Core?.Close();
        GateKeys.Shared.Clear();
    }

    /// <summary>A staging (before the entity attachments are serialized: the keys of creatures are attachments of the scope
    /// kiln:gate). Returns the bundles to write: the core's, or, when the core is not there or never got the world, what was
    /// loaded, unchanged (nothing is lost on a build without the Gate).</summary>
    internal static List<(string Scope, byte[] Data)> Stage(uint revision)
    {
        IReadOnlyList<(string Scope, string Text)>? staged = null;
        if (_started && Core is { } core)
        {
            GateKeys.Shared.BeginStage();
            try
            {
                staged = core.Stage(revision);
                if (staged is null) SaveFailures.Failed();  // what changed since the load is not in this save
            }
            finally
            {
                GateKeys.Shared.EndStage();
            }
        }
        staged ??= Absorbed;
        var list = new List<(string Scope, byte[] Data)>(staged.Count);
        foreach (var (scope, text) in staged)
            if (scope.Length > 0 && !scope.Contains('/')) list.Add((Prefix + scope, System.Text.Encoding.UTF8.GetBytes(text)));
        return list;
    }

    /// <summary>The pump (about once a second): keys that wait are asked again.</summary>
    internal static void Pump()
    {
        if (!_started || Core is not { } core) return;
        GateKeys.Shared.Refresh();
        core.Pump();
    }

    /// <summary>An item a player carried away that InstanceData found again, as another entity (review of G8p): the Gate's
    /// holds and journal rows of its old key move to the new one at the Gate's next turn, before it checks them.</summary>
    internal static void Retarget(ItemInstanceRef from, ItemInstanceRef to)
    {
        if (!_started || Core is not { } core) return;
        core.Rekey(GateKeys.Item, from.Entity.Id.Value, from.Entity.Serial, to.Entity.Id.Value, to.Entity.Serial);
    }

    /// <summary>The server is stopping (Kiln.Saves' ServerStopping handler: after the mods' own handlers, before they
    /// unload; the final save comes after the unload). The Gate takes the mods' revokes from now on as the session's end,
    /// not their removal (D11): nothing is reverted or released, and the final save stages their records as live, so the
    /// next start re-arms them (their mod loads) or removes them then (it was uninstalled). Review of G1b (G9's lab1).</summary>
    internal static void ServerStopping() => Core?.SessionEnding();

    /// <summary>What happened to the loaded records (for /kiln gate and reports); null without the core.</summary>
    internal static string? Report() => _started ? Core?.Report() : null;
}
