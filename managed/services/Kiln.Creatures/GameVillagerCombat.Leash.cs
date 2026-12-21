// SPDX-License-Identifier: MIT
// A Hold's Leash over the real game (since 1.0; the rule is VillagerFights.Leash.cs): the game's own chase leash in his EnemySettings,
// which Kiln's villager bodies carry since 1.0, and kiln.npcai's mark (KILN_REL_OVER) for an enemy beyond it.
using System.Runtime.InteropServices;

namespace Kiln;

internal sealed unsafe partial class GameVillagerCombat
{
    private static void Leash(CreatureRef c, double metres)
    {
        try { c.SetLeash(metres); }
        catch (Exception ex) when (VillagerFights.Refusal(ex))
        {
            Say($"the game's own leash can't be set on a guard here ({ex.Message}). Kiln still calls him back from an enemy beyond his Leash");
        }
    }

    public void Leash(EntityId v, double leash)
    {
        if (VillagerFights.Limits(leash)) Leash(Ref(v), leash);
        else Ref(v).ResetField(CreaturesNative.Leash, 0);
    }

    public bool Ignore(EntityId v, EntityId enemy, bool on)
    {
        var rc = LeashMarks.Set(v, enemy, on);
        if (rc is LeashMarks.Ok or LeashMarks.NotFound) return rc == LeashMarks.Ok;
        Say($"a guard can't be made to ignore an enemy beyond his Leash here ({LeashMarks.Why(rc)}). He doesn't chase it, but looks at no one " +
            "else while it is his target");
        return false;
    }

    public void IgnoreNone(EntityId v) => LeashMarks.Clear(v);

    public void Leave(EntityId v, EntityId target) => Ref(v).ForgetTarget(target);

    // once per process and text
    private static readonly HashSet<string> Said = [];
    private static void Say(string text)
    {
        if (Said.Add(text)) Backend.Current.Log(0, LogLevel.Warn, "Kiln.Creatures: villager combat: " + text);
    }
}

/// <summary>kiln.npcai's marks (native/core/abi/services/kiln_npcai.h, KILN_REL_OVER) of Kiln's own owner. Tick thread.</summary>
internal static unsafe class LeashMarks
{
    private const string Service = "kiln.npcai";
    // kiln-game-value: not a game value: Kiln's own C ABI relations (KILN_REL_GAME, KILN_REL_NEUTRAL, KILN_REL_OVER in kiln_npcai.h)
    private const uint Game = 0, Neutral = 3, Over = 0x100;
    internal const int Ok = 0, InvalidArgument = 1, NotFound = 2, Missing = -1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Str
    {
        public byte* Ptr;
        public nuint Len;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<Str, uint> OwnerOpen;
        public nint OwnerRelease, RelationSet, RelationGet, EntityRow;
        public delegate* unmanaged[Cdecl]<uint, uint, uint, uint, float, int> PairSet;
        public delegate* unmanaged[Cdecl]<uint, uint, int> PairClear;
    }

    private static uint _owner;

    private static Table* T
    {
        get
        {
            var t = (Table*)Services.Get<Table>(Service, 1);
            if (t == null || t->OwnerOpen == null || t->PairSet == null || t->PairClear == null) return null;
            if (_owner == 0)
            {
                var name = "kiln.villagers:hold-leash"u8;
                fixed (byte* p = name) _owner = t->OwnerOpen(new Str { Ptr = p, Len = (nuint)name.Length });
            }
            return _owner != 0 ? t : null;
        }
    }

    public static int Set(EntityId v, EntityId enemy, bool on)
    {
        var t = T;
        return t == null ? Missing : t->PairSet(_owner, v.Value, enemy.Value, (on ? Neutral : Game) | Over, 0);
    }

    public static void Clear(EntityId v)
    {
        var t = T;
        if (t != null) _ = t->PairClear(_owner, v.Value);
    }

    public static string Why(int rc) => rc switch
    {
        Missing => "kiln.npcai is not loaded",
        InvalidArgument => "this kiln.npcai is older than 1.0",
        _ => $"kiln.npcai answered {rc}; kiln.log has its own line on this",
    };
}
