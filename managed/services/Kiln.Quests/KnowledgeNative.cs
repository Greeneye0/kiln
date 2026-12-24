// SPDX-License-Identifier: MIT
// The native mirror of kiln.knowledge (native/services/quests/kiln_knowledge.h). Internal: the public surface is
// Knowledge.cs, KnowledgeJournal.cs and KnowledgeEvents.cs.
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal static unsafe class KnowledgeNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Info
    {
        public uint Size, Id, Flags;
        public byte WorldType, PlayerType, SkillPoints, Reserved;
        public uint WorldFlags, PlayerFlags, ExperienceId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct State
    {
        public uint Size, Target, Id, Value;
        public byte Type, NewMask, Present, Reserved;
        public uint Reserved2;
        public ulong Step;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Entry
    {
        public uint Id, Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Result
    {
        public uint Size, Op;
        public ulong Request;
        public uint Target, Id;
        public int Status;
        public uint Steps, Before, After;
        public byte Changed, Experience, ExperienceDropped;  // the two since 0.2.0-dev.32.13
        public fixed byte Reserved[5];
        public ulong Step;
        public fixed byte Reason[128];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Request
    {
        public uint Size, Op, Target, Id, Value, Flags;
        public nint Callback, User;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Query
    {
        public uint Id, CompareValue;
        public byte Compare, Type, PlayerOnly, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Name
    {
        public uint Size, Kind, Id, Catalog, Index;
        public Query Query;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JQuest
    {
        public uint Size, EntryId, Name, Priority;
        public byte Source, Type, Main, Tutorial, AllPlayers, R1, R2, R3;
        public uint Steps, Rewards;
        public fixed uint RewardXp[4];
        public fixed uint RewardItem[4];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JStep
    {
        public uint Size, EntryId, Name, Text, MapMarker;
        public Query Visible, Done;
        public uint ProgressSteps, RecommendedLevel, ItemIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Npc
    {
        public uint Size, NpcId, Name, Workshop, Item;
        public Query Unlock;
        public byte Unlocked, CraftingAssistant, R1, R2;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Event
    {
        public ulong Seq, Step;
        public uint Kind, Target, Id, OldValue, NewValue, Npc;
        public ulong Request;
        public uint Flags, Extra;
        public float Distance;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Op
    {
        public uint Id;
        public byte Type, R1, R2, R3;
        public uint Value, Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Settings
    {
        public uint Size;
        public byte VetoClient, CheckDialogue, LogClient, Reserved;
        public float DialogueRange;
        public uint AllowCount, Reserved2;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Status
    {
        public uint Size;
        public byte Knowledge, Changes, Journal, Npc, Dialogue, ClientInput, Program, World;
        public uint WorldObjects, PlayerObjects, WorldEntries, Players, Npcs, Quests, Queries, Pending;
        public ulong Submitted, Applied, Failed, ChangesSeen, ClientOps, ClientVetoed, DialogueEvents, DialogueHeld,
            DialogueDropped, LastSeq;
        public uint QueueMax, Applying;
        public fixed byte Reason[160];
    }

    // The Mother Flame (appended to the native table; KilnFlameStatus 160 bytes, KilnFlameResult 152 bytes)
    [StructLayout(LayoutKind.Sequential)]
    internal struct FlameState
    {
        public uint Size;
        public byte Available, Found, Tracked, Reserved;
        public uint Entity, Level, Cap, NetworkLevel, SystemLevel, Pending;
        public ulong Step, Submitted, Applied, Failed;
        public fixed byte Reason[96];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FlameOutcome
    {
        public uint Size;
        public int Status;
        public ulong Request;
        public uint Requested, Before, After, Cap;
        public byte Marked, Mirrored, Clamped, Reserved;
        public uint StepsToMirror, SystemLevel, Reserved2;
        public ulong Step;
        public fixed byte Reason[96];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<Status*, int> Status;
        public delegate* unmanaged[Cdecl]<uint, Info*, int> Info;
        public delegate* unmanaged[Cdecl]<uint, uint, State*, int> Get;
        public delegate* unmanaged[Cdecl]<uint, Entry*, uint, uint*, int> List;
        public delegate* unmanaged[Cdecl]<ulong, Request*, ulong*, int> Submit;
        public delegate* unmanaged[Cdecl]<ulong, Result*, int> Result;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, uint, ulong*, int> Grant;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, uint, ulong*, int> Revoke;
        public delegate* unmanaged[Cdecl]<uint, Query*, uint, byte*, int> Query;
        public delegate* unmanaged[Cdecl]<NativeStr, Name*, int> Resolve;
        public delegate* unmanaged[Cdecl]<uint, uint, byte*, nuint, nuint*, int> NameOf;
        public delegate* unmanaged[Cdecl]<uint, uint> CatalogCount;
        public delegate* unmanaged[Cdecl]<uint, uint, Name*, byte*, nuint, nuint*, int> CatalogAt;
        public delegate* unmanaged[Cdecl]<uint, JQuest*, int> JournalQuest;
        public delegate* unmanaged[Cdecl]<uint, uint, JStep*, int> JournalStep;
        public delegate* unmanaged[Cdecl]<uint, Npc*, byte*, nuint, nuint*, int> Npc;
        public delegate* unmanaged[Cdecl]<ulong, Event*, uint, uint*, int> Events;
        public delegate* unmanaged[Cdecl]<ulong> LastSeq;
        public delegate* unmanaged[Cdecl]<ulong, Op*, uint, uint*, int> HeldOps;
        public delegate* unmanaged[Cdecl]<ulong, int, int> Decide;
        public delegate* unmanaged[Cdecl]<uint, int> Listen;
        public delegate* unmanaged[Cdecl]<Settings*, int> GetSettings;
        public delegate* unmanaged[Cdecl]<Settings*, int> Configure;
        public delegate* unmanaged[Cdecl]<uint*, uint, int> Allow;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> NativeManifest;
        public delegate* unmanaged[Cdecl]<uint, uint, uint*, uint*, uint, int> LabRecord;
        // appended with the flame (managed and native ship together: Services.Get checks the whole table's size)
        public delegate* unmanaged[Cdecl]<FlameState*, int> FlameStatus;
        public delegate* unmanaged[Cdecl]<ulong, uint, ulong*, int> FlameSet;
        public delegate* unmanaged[Cdecl]<ulong, FlameOutcome*, int> FlameResult;
    }

    // The roster's reads (appended in 0.2.0-dev.29; kiln_knowledge.h "the roster"): KilnNpcUnlockReply, 40 bytes.
    [StructLayout(LayoutKind.Sequential)]
    internal struct NpcUnlockReply
    {
        public uint Size, Readiness, WorldKind, Generation, NpcId, Unlocked, KnowledgeVersion, ReservedZero;
        public ulong Revision;
    }

    /// <summary>The table with the members appended in 0.2.0-dev.29 (roster_world, roster_budget, npc_unlock_at at
    /// 240, 248, 256). <see cref="Table"/> stays the prefix every kiln.knowledge of this release line has: an older
    /// one without these members keeps working, and only the roster's reads say it is older.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct RosterTable
    {
        public Table V1;
        public delegate* unmanaged[Cdecl]<uint, uint*, uint*, int> RosterWorld;
        public delegate* unmanaged[Cdecl]<uint, uint, KilnCapacityInfo*, int> RosterBudget;
        public delegate* unmanaged[Cdecl]<uint, uint, uint, NpcUnlockReply*, int> NpcUnlockAt;
    }

    /// <summary>The roster's members, or null when kiln.knowledge is missing or older than 0.2.0-dev.29 (its header
    /// says how many members it has).</summary>
    internal static RosterTable* Roster(Table* t) =>
        t != null && sizeof(NpcUnlockReply) == 40 && t->Header.Size >= (uint)sizeof(RosterTable) ? (RosterTable*)t : null;

    // Shared progression (appended in 0.2.0-dev.32.13; kiln_knowledge.h "shared progression").
    [StructLayout(LayoutKind.Sequential)]
    internal struct CatchUpRequest
    {
        public uint Size, Target;
        public Entry* Entries;
        public uint Count, Flags, PerStep, QueueBelow;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CatchUpStatus
    {
        public uint Size, State;
        public ulong Id;
        public uint Target, Entries, Reached, Raised, Skipped, Applied, Failed, ExperienceDropped, Steps, Reserved;
        public ulong SubmittedStep, FinishedStep;
        public fixed byte Reason[128];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ShareStatus
    {
        public uint Size;
        public byte NoExperience, Objects, CatchUp, Guard;
        public uint WorldObjects, PlayerObjects, CatchUps, QueueLimit, GuardedIds;
        public byte QuestGuard;  // kf-quest-xp (0.2.0-dev.32.13): was reserved, 0 from an older native
        public byte Reserved8a, Reserved8b, Reserved8c;
        public ulong ExperienceDropped, ExperienceWithheld, CatchUpGrants;
        public fixed byte Reason[160];
        public ulong QuestExperienceWithheld;  // kf-quest-xp: present when Size >= 224
        public byte GuardReady;                // kf-api-fixes (0.2.0-dev.32.14): present when Size >= 232
        public byte WithheldEvents;            // kindred-api (0.2.0-dev.32.17): was reserved, 0 from an older native
        public fixed byte ReservedEnd[6];
    }

    /// <summary>The size of <see cref="ShareStatus"/> from kf-quest-xp (0.2.0-dev.32.13) up to <see cref="ShareStatus.QuestExperienceWithheld"/>.</summary>
    internal const uint ShareStatusSize3213 = 224;

    /// <summary>The table with the shared-progression members appended in 0.2.0-dev.32.13 (share_status ..
    /// experience_guard at 264 .. 312). Null from <see cref="Share"/> on an older kiln.knowledge.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct ShareTable
    {
        public RosterTable V29;
        public delegate* unmanaged[Cdecl]<ShareStatus*, int> ShareStatusFn;
        public delegate* unmanaged[Cdecl]<uint, uint> ObjectCount;
        public delegate* unmanaged[Cdecl]<uint, uint, Info*, int> ObjectAt;
        public delegate* unmanaged[Cdecl]<ulong, CatchUpRequest*, ulong*, int> CatchUpStart;
        public delegate* unmanaged[Cdecl]<ulong, CatchUpStatus*, int> CatchUpStatusFn;
        public delegate* unmanaged[Cdecl]<ulong, int> CatchUpCancel;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint*, uint, int> ExperienceGuard;
    }

    /// <summary>The shared-progression members, or null when kiln.knowledge is missing or older than 0.2.0-dev.32.13.</summary>
    internal static ShareTable* Share(Table* t) =>
        t != null && sizeof(CatchUpRequest) == 32 && sizeof(CatchUpStatus) == 200 && sizeof(ShareStatus) == 232 &&
        t->Header.Size >= (uint)sizeof(ShareTable) ? (ShareTable*)t : null;

    // list_states (appended in 0.2.0-dev.32.14, kf-api-fixes; kiln_knowledge.h KilnKnowledgeListState, 12 bytes): list()'s
    // id and value with the object's type and the "new" markers.
    [StructLayout(LayoutKind.Sequential)]
    internal struct ListState
    {
        public uint Id, Value;
        public byte Type, TypeReason, NewMask, Reserved;
    }

    /// <summary>KilnKnowledgeListState.type_reason: the type was read, the build has no object of that target with the id,
    /// or the static objects did not read.</summary>
    internal const byte TypeRead = 0, TypeNoObject = 1, TypeUnread = 2;

    /// <summary>The table with list_states appended in 0.2.0-dev.32.14 (at 320). Null from <see cref="Lists"/> on an older
    /// kiln.knowledge.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct ListTable
    {
        public ShareTable V3213;
        public delegate* unmanaged[Cdecl]<uint, ListState*, uint, uint*, int> ListStates;
    }

    /// <summary>list_states, or null when kiln.knowledge is missing or older than 0.2.0-dev.32.14.</summary>
    internal static ListTable* Lists(Table* t) =>
        sizeof(ListState) == 12 && Share(t) != null && t->Header.Size >= (uint)sizeof(ListTable) ? (ListTable*)t : null;

    /// <summary>The table with experience_guard_ex appended in 0.2.0-dev.32.14 (at 328, kf-api-fixes): experience_guard
    /// that says which refusal an UNAVAILABLE was. Null from <see cref="GuardEx"/> on an older kiln.knowledge.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct GuardTable
    {
        public ListTable V3214;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint*, uint, uint*, int> ExperienceGuardEx;
    }

    /// <summary>kiln_knowledge.h KILN_KNOW_GUARD_* (OK, NOT_READY, NOT_IN_GAME, OFF, QUEST_REWARD): experience_guard_ex's refusal.</summary>
    internal const uint GuardOk = 0, GuardNotReady = 1, GuardNotInGame = 2, GuardUnavailable = 3, GuardQuestReward = 4;

    /// <summary>experience_guard_ex, or null when kiln.knowledge is missing or older than 0.2.0-dev.32.14.</summary>
    internal static GuardTable* GuardEx(Table* t) =>
        Lists(t) != null && t->Header.Size >= (uint)sizeof(GuardTable) ? (GuardTable*)t : null;

    // kiln_knowledge.h KilnKnowledgeLocalInfo (0.2.0-dev.33.17, kiln#329, 40 bytes): a joined-client journal watch.
    [StructLayout(LayoutKind.Sequential)]
    internal struct LocalInfo
    {
        public uint Size, Status, Why, Count, Mode, KnowledgeVersion;
        public ulong Revision;
        public uint Passes, Reserved;
    }

    /// <summary>The table with the joined-client journal appended in 0.2.0-dev.33.17 (local_watch, local_read,
    /// local_unwatch at 336 .. 352). Null from <see cref="Local"/> on an older kiln.knowledge.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct LocalTable
    {
        public GuardTable V3214;
        public delegate* unmanaged[Cdecl]<ulong, Query*, uint, uint, ulong*, int> LocalWatch;
        public delegate* unmanaged[Cdecl]<ulong, byte*, uint, LocalInfo*, int> LocalRead;
        public delegate* unmanaged[Cdecl]<ulong, int> LocalUnwatch;
    }

    /// <summary>The joined-client journal, or null when kiln.knowledge is missing or older than 0.2.0-dev.33.17.</summary>
    internal static LocalTable* Local(Table* t) =>
        sizeof(LocalInfo) == 40 && GuardEx(t) != null && t->Header.Size >= (uint)sizeof(LocalTable) ? (LocalTable*)t : null;

    /// <summary>The table with experience_guard_get appended in 1.0 (at 360): the ids an owner withholds the XP of for a
    /// player, as the guard holds them (<see cref="KnowledgeScope.WithheldExperience"/>). Null from <see cref="GuardGet"/>
    /// on an older kiln.knowledge.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct GuardGetTable
    {
        public LocalTable V3317;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint*, uint, uint*, int> ExperienceGuardGet;
    }

    /// <summary>experience_guard_get, or null when kiln.knowledge is missing or older than 1.0.</summary>
    internal static GuardGetTable* GuardGet(Table* t) =>
        Local(t) != null && t->Header.Size >= (uint)sizeof(GuardGetTable) ? (GuardGetTable*)t : null;

    internal const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, WrongThread = 4, BufferTooSmall = 5,
        Revoked = 6, Internal = 7;

    private static Table* _table;
    private static bool _looked;

    /// <summary>Forgets a remembered miss, so the next use looks for the table again (ServiceCaps.WhenFound: the refresh
    /// found it after all).</summary>
    internal static void LookAgain()
    {
        if (_table == null) _looked = false;
    }

    internal static Table* T
    {
        get
        {
            if (_table != null || _looked) return _table;
            _looked = true;
            if (sizeof(Info) != 28 || sizeof(State) != 32 || sizeof(Result) != 184 || sizeof(Request) != 40 ||
                sizeof(Query) != 12 || sizeof(Name) != 32 || sizeof(JQuest) != 64 || sizeof(JStep) != 56 ||
                sizeof(Npc) != 36 || sizeof(Event) != 64 || sizeof(Op) != 16 || sizeof(Settings) != 20 ||
                sizeof(Status) != 296 || sizeof(FlameState) != 160 || sizeof(FlameOutcome) != 152)
                return null;  // layout drift between this assembly and the header: refuse rather than misread
            var t = Services.Get<Table>("kiln.knowledge", 1);
            if (t != null && t->Header.Size < (uint)sizeof(Table)) t = null;
            _table = t;
            return _table;
        }
    }

    internal static Table* Require(string api)
    {
        var t = T;
        if (t != null) return t;
        LookAgain();  // a miss remembered from before the table came: asked once more, so the first call after it works
        if ((t = T) != null) return t;
        QuestsCaps.Rows.Ensure();
        throw ServiceCaps.Unavailable(QuestsCaps.Service, $"Knowledge.{api}: kiln.knowledge is unavailable on this server");
    }

    internal static string Text(byte* p, int max)
    {
        var n = 0;
        while (n < max && p[n] != 0) n++;
        return Encoding.UTF8.GetString(p, n);
    }

    internal static string Code(int rc) => rc switch
    {
        Ok => "ok",
        InvalidArgument => "invalid",
        NotFound => "not_found",
        Unavailable => "unavailable",
        WrongThread => "wrong_thread",
        BufferTooSmall => "busy",
        _ => "internal",
    };

    internal static void Check(int rc, string api)
    {
        switch (rc)
        {
            case Ok: return;
            // not a capability: "no world" and "the player is not in game" are refusals about this call's target
            case Unavailable: throw new NotSupportedException($"Knowledge.{api}: unavailable (no world, the player is not in game, or the part is off on this build)");
            case WrongThread: throw new InvalidOperationException($"Knowledge.{api}: call it on the tick thread");
            case InvalidArgument: throw new ArgumentException($"Knowledge.{api}: invalid arguments");
            default: throw new InvalidOperationException($"Knowledge.{api}: kiln.knowledge returned {rc}");
        }
    }

    internal static KnowledgeQuery FromNative(in Query q) =>
        new(q.Id, (KnowledgeQueryType)q.Type, (KnowledgeCompare)q.Compare, q.CompareValue, q.PlayerOnly != 0);

    internal static Query ToNative(in KnowledgeQuery q) => new()
    {
        Id = q.Id, CompareValue = q.CompareValue, Compare = (byte)q.Compare, Type = (byte)q.Type, PlayerOnly = q.PlayerOnly ? (byte)1 : (byte)0,
    };
}
