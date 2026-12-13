// SPDX-License-Identifier: MIT
// The seam between a Kiln service that keeps per-character records across leave/rejoin and restarts
// (such as Kiln.Players' per-slot gear visibility) and Kiln.Saves, which owns world-sidecar character bundles
// (ServiceCharacters: "service/<service>/character/<account>.<id>"). The two assemblies do not reference each other:
// Kiln.Saves plugs in Store when it starts, and services call Ensure() to start Kiln.Saves on demand. Tick thread.
using System.Runtime.CompilerServices;

namespace Kiln;

internal static class ServiceCharacterData
{
    /// <summary>Kiln.Saves' side: one JSON document per (service, account, characterId), staged and committed with the
    /// world's save generations.</summary>
    internal interface IStore
    {
        /// <summary>The active world has loaded its character bundles. A false result is not an empty record.</summary>
        bool Ready { get; }

        /// <summary>The service's JSON document for this character in the open world, or null when absent or unavailable.</summary>
        string? Get(string service, ulong account, Guid characterId);

        /// <summary>Replaces the service's JSON document for this character (written with the next world save staging).
        /// Returns false when the character lacks a stable id or kiln.saves is unavailable.</summary>
        bool Set(string service, ulong account, Guid characterId, string json);

        /// <summary>Removes the service's document for this character (from the next staging on).</summary>
        bool Remove(string service, ulong account, Guid characterId);
    }

    private static bool _tried;

    /// <summary>Set by Kiln.Saves when it starts; null without it (or replaced in unit tests).</summary>
    internal static IStore? Store;

    /// <summary>Raised on the server tick thread right before Kiln.Saves serializes service character bundles.</summary>
    internal static event Action? Staging;

    /// <summary>Raised on the server tick thread when the open world closes or reloads (services drop session state).</summary>
    internal static event Action? WorldChanged;

    /// <summary>The store, starting Kiln.Saves once if nothing has. Null without the assembly (unit tests or minimal install).</summary>
    internal static IStore? Ensure()
    {
        if (Store is null && !_tried)
        {
            _tried = true;
            try
            {
                if (Type.GetType("Kiln.SavesRuntime, Kiln.Saves") is { } t)
                    RuntimeHelpers.RunModuleConstructor(t.Module.ModuleHandle);
            }
            catch (Exception e)
            {
                Backend.Current.Log(0, LogLevel.Warn, $"kiln: Kiln.Saves could not be started for service character data: {e.Message}");
            }
        }
        return Store;
    }

    internal static void RaiseStaging()
    {
        if (Staging is not { } handlers) return;
        foreach (Action h in handlers.GetInvocationList())
        {
            try { h(); }
            catch (Exception e) { Backend.Current.Log(0, LogLevel.Error, $"kiln: service character data (staging) threw: {e}"); }
        }
    }

    internal static void RaiseWorldChanged()
    {
        if (WorldChanged is not { } handlers) return;
        foreach (Action h in handlers.GetInvocationList())
        {
            try { h(); }
            catch (Exception e) { Backend.Current.Log(0, LogLevel.Error, $"kiln: service character data (world changed) threw: {e}"); }
        }
    }

    /// <summary>Tests: resets the one-shot assembly-load probe.</summary>
    internal static void ResetForTests()
    {
        _tried = false;
    }
}
