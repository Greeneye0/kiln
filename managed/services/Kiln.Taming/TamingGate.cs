// SPDX-License-Identifier: MIT
// Kiln.Taming's calls into the Gate (Kiln.Gate): a taming mod's held refunds as petState taming.heldRefunds, written under
// that mod's owner (Kiln acting for the mod, DESIGN 1.3) with removal Keep, read back as JSON (lane G7).
#pragma warning disable KILNX032 // the Gate's instance registries are experimental in this release
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal static class TamingGate
{

    internal static bool Write(ModContext mod, string modId, string listOps)
    {
        var previous = ModAttribution.Capture();
        previous.SwitchTo(mod);  // the mod's owner: the Gate journals and saves the list as that mod's
        try
        {
            var key = GateKey.Pet(TamingGateStore.KeyOf(TamingGateStore.RecordOf(modId)));
            var t = Gate.Write(PetState.Taming.HeldRefunds, key, listOps, GateOp.Set, GateRemoval.Keep, "Kiln.Taming held refunds");
            return t.Ok;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            previous.Restore();
        }
    }

    /// <summary>An attempt's row in petState (Kiln.Pets' publisher, kiln.pets state_publish): its steps while it runs, gone
    /// once it is over (Committed, Canceled, Expired, Failed).</summary>
    internal static void Attempt(TamingChangedEvent ev)
    {
        var a = ev.After;
        var ended = a.State is TamingState.Committed or TamingState.Canceled or TamingState.Expired or TamingState.Failed;
        try { PetsGate.Attempt(a.Id.Value, a.CompletedSteps, a.TotalSteps, ended); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { }
    }

    internal static string? Read(string modId)
    {
        try { return Gate.ReadJson(TamingGateStore.RefOf(modId)); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { return null; }
    }

    // kiln.internal.pets.state v1 (native/services/creature_control/kiln_pets_state_internal.h; Kiln-internal: the exact
    // version, a size that covers saved_list): the held refunds the running world's load handed kiln.pets' binder, per key
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct PetsStateTable
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, byte*, nuint, nuint*, int> SavedList;
    }

    internal const string PetsStateService = "kiln.internal.pets.state";
    private const uint PetsStateVersion = 1;
    private static nint _petsState;  // once found: kiln.pets' table lives as long as the process (asked again while missing)
    private static byte[] _saved = new byte[16 * 1024];

    /// <summary>The list the running world's load handed back for a mod's held refunds (R2-4 F3: kiln.pets keeps it per key
    /// for the world session, whatever was written to the list since), or null: none came yet in this session, or no such
    /// table here (Kiln.Taming then reads the list alone). Tick thread (one buffer).</summary>
    internal static unsafe string? Saved(string modId)
    {
        var t = (PetsStateTable*)_petsState;
        if (t == null)
        {
            t = (PetsStateTable*)Backend.Current.Service(PetsStateService, PetsStateVersion);
            if (t == null || t->Header.Version != PetsStateVersion || t->Header.Size < (uint)sizeof(PetsStateTable) || t->SavedList == null)
                return null;
            _petsState = (nint)t;
        }
        var key = TamingGateStore.KeyOf(TamingGateStore.RecordOf(modId));
        for (var i = 0; i < 2; i++)
        {
            nuint len = 0;
            int rc;
            fixed (byte* b = _saved) rc = t->SavedList(key, b, (nuint)_saved.Length, &len);
            if (rc == PetsNative.Ok) return Encoding.UTF8.GetString(_saved, 0, (int)len);
            // NOT_FOUND: none yet; UNAVAILABLE: petState is no kind of the Gate here. A list is under 64 KiB
            if (rc != PetsNative.BufferTooSmall || len == 0 || len >= 1u << 20) return null;
            _saved = new byte[(int)len + 1];
        }
        return null;
    }
}
