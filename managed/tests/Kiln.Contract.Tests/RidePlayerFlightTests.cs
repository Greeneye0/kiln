// SPDX-License-Identifier: MIT
// Players fly on a creature (0.2.0-dev.33.28): the public RideSeats calls end to end on fake native tables. One ride keeps one session,
// lease and attachment from the ground through the air and back.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.Contract.Tests;
using Kiln.TestKit;
using Xunit;

namespace Kiln.ContractTests;

public sealed unsafe partial class RidePlayerFlightTests : FakeTableTest
{
    private const uint Body = 4096, Rider = 1;
    private static readonly AttachmentOffset Saddle = new(new Vector3(0, 2, 0), Quaternion.Identity);
    private static readonly AttachmentOffset Front = new(new Vector3(0, 2.5f, 1), Quaternion.Identity);
    private static readonly AttachmentOffset Back = new(new Vector3(0, 2, -1), Quaternion.Identity);

    private readonly IEntitySerialSource? _entities = IdentitySources.Entities;
    private readonly CreatureControlNative.TableOverride _control = CreatureControlNative.SwapTableForTest(null);
    private readonly List<RideSessionId> _boarded = [];

    // ---- the fake world ----

    private sealed class Sim
    {
        public int Acquires, Releases, Attaches, Ends, ForceEnds, Updates;
        public readonly List<uint> EndAs = [];
        public ulong Lease = 100;
        public bool Released, LeaseLost, HoldLost;
        public ulong Transition = 5;
        public bool LeaseWaits;             // another lease still has the body
        public (ControlResultCode Code, string Why)? NoLease;  // the broker's refusal of a new lease

        public bool Flight;                 // a flight record exists on the lease
        public FlightPhase Phase;
        public ulong Step = 10;
        public float Clearance = 5;
        public uint InspectResult;          // FlightResult of inspect_flight with a flight
        public bool EngineFlies;            // the engine flies the body by itself: no flight of Kiln's
        public FlightResult Refusal;        // the service reads nothing: gone (Unavailable), or it no longer lets the lease (NoAuthority)
        public bool ReadFails;              // read_flight answers an error
        public bool BodyWaits;              // the body isn't ready for gameplay: the flight waits, no order reaches the engine
        public bool Suspended;              // and a service since mod API 0.2.80 says so in the reading's phase
        public LandingRefusal Below = LandingRefusal.None;  // what the reading says about the ground below
        public bool TouchingDown;           // the engine owns the touchdown: a landing can't be broken off any more
        public int Starts, Drives, VelocityDrives, GroundDrives, TakeOffs, OldLands, Lands, Cancels, Reads, Looks;
        public Vector3 Move, Velocity;
        public CreatureControlNative.GroundCommand Ground;
        public CreatureControlNative.FlightTakeOffCommand TakeOff;
        public CreatureControlNative.FlightContact Contact;  // step 0: it hit nothing
        public uint TakeOffAnswer;          // FlightResult
        public uint LandAnswer = (uint)LandingRefusal.None;
        public string LastOrder = "";

        public AttachmentNative.Request Request;
        public AttachmentStatus Attachment = AttachmentStatus.Pending;
        public AttachmentReason Loss;
        public AttachmentOffset Offset;
        public AttachmentOffset? Pending;
        public AttachmentReason UpdateRefusal;
        public bool Veto;

        public bool Jump, Forward = true;
        public ulong Sample;
    }

    private static Sim S = new();

    private sealed class Serials : IEntitySerialSource
    {
        public bool TryGetSerial(EntityId entity, out ulong serial)
        {
            serial = entity.Value;
            return entity.Value != 0;
        }
    }

    private static PlayerStates.Native.InputSessionData Session => new()
    {
        WorldSession = 99, JoinedStep = 10, Entity = Rider, Connection = 64, Peer = 0,
    };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint InputFields() => (uint)(PlayerInputFields.Move | PlayerInputFields.Look | PlayerInputFields.Jump |
                                                 PlayerInputFields.Sneak | PlayerInputFields.Sprint);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int InputSession(uint entity, PlayerStates.Native.InputSessionData* session)
    {
        if (entity != Rider) return PlayerStates.Native.NotFound;
        *session = Session;
        return PlayerStates.Native.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadInput(PlayerStates.Native.InputSessionData* session, PlayerStates.Native.InputSampleData* sample)
    {
        sample->Status = (uint)PlayerInputStatus.Fresh;
        sample->Fields = (uint)(PlayerInputFields.Move | PlayerInputFields.Look | PlayerInputFields.Jump |
                                PlayerInputFields.Sneak | PlayerInputFields.Sprint);
        sample->SampleStep = ++S.Sample;
        sample->MoveY = S.Forward ? 1 : 0;
        sample->LookZ = 1;
        var held = PlayerInputButtons.Sprint | (S.Jump ? PlayerInputButtons.Jump : 0);
        sample->Held = (uint)held;
        sample->Pressed = 0;
        return PlayerStates.Native.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Scan(uint* entities, uint count, uint tier, PlayerStates.Native.Snapshot* snapshots) => PlayerStates.Native.NotFound;

    [StructLayout(LayoutKind.Sequential)]
    private struct PlayersTable
    {
        public ServiceHeader Header;
        public nint Status, List;
        public delegate* unmanaged[Cdecl]<uint, Players.NativePlayer*, int> Get;
        public nint FindName, FindSteamId, Position, Events, LastSeq, Subscribe, Unsubscribe, RawSlot, ReplayLog, ProbePosition;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PlayerGet(uint entity, Players.NativePlayer* player)
    {
        if (entity != Rider) return 2;  // NotFound
        *player = new Players.NativePlayer
        {
            Size = (uint)sizeof(Players.NativePlayer), Entity = Rider, Slot = Rider - 1, State = 2, Flags = 0x10,
            Handle = 64, JoinedStep = 10,
        };
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientStateData
    {
        public uint Size, Side, Session, Generation, LocalPlayer, Flags, ClientSession, ServerSession;
        public ulong ClientSteps, ServerSteps;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientTable
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ClientStateData*, int> State;
        public nint SubscribeTick, Unsubscribe, Post, OnClientThread, ClientWorld;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ClientStateFn(ClientStateData* state)
    {
        state->Side = 1;
        state->Session = 2;  // hosting: the local player is eligible
        state->LocalPlayer = Rider;
        state->Flags = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HoldStatus(uint entity, ulong stamp, PlayerActions actions, PlayerActionHoldsNative.NativeStatus* status)
    {
        status->Available = actions;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HoldAcquire(ulong owner, uint entity, ulong stamp, PlayerActions actions, ulong* handle)
    {
        *handle = 9;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HoldRelease(ulong owner, ulong handle) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HoldInstalled(ulong owner, ulong handle, uint* installed)
    {
        *installed = S.HoldLost ? 0u : 1u;
        return 0;
    }

    // ---- kiln.attachments (the 80-byte table with end_as) ----

    [StructLayout(LayoutKind.Sequential)]
    private struct AttachmentTable
    {
        public AttachmentNative.ForceTable Force;
        public delegate* unmanaged[Cdecl]<ulong, ulong, uint, AttachmentNative.State*, int> EndAs;
    }

    private static void Fill(AttachmentNative.State* state, AttachmentStatus status, AttachmentReason reason)
    {
        state->Status = (uint)status;
        state->Reason = (uint)reason;
        state->Handle = 500;
        state->Owner = 77;
        state->Request = S.Request;
        state->Request.Offset = S.Offset;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Open(ulong owner, uint entity, AttachmentNative.Key* key)
    {
        var stamp = entity <= 1023 ? RideSeats.ExpectedPlayerStamp(new PlayerInputSession(Session)) : 0UL;
        *key = new AttachmentNative.Key { Entity = entity, Generation = 7, World = 99, PlayerSession = stamp };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Attach(ulong owner, AttachmentNative.Request* request, AttachmentNative.State* state)
    {
        S.Attaches++;
        S.Request = *request;
        S.Offset = request->Offset;
        Fill(state, AttachmentStatus.Pending, AttachmentReason.None);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Query(ulong owner, ulong handle, AttachmentNative.State* state)
    {
        Fill(state, S.Attachment, S.Loss);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Update(ulong owner, ulong handle, AttachmentOffset* offset, AttachmentNative.State* state)
    {
        S.Updates++;
        if (S.Pending is not null) Fill(state, AttachmentStatus.Refused, AttachmentReason.Busy);
        else if (S.UpdateRefusal != 0) Fill(state, AttachmentStatus.Refused, S.UpdateRefusal);
        else
        {
            S.Pending = *offset;
            Fill(state, AttachmentStatus.Pending, AttachmentReason.None);
        }
        return 0;
    }

    private static void Exit(AttachmentNative.State* state)
    {
        if (S.Pending is not null) Fill(state, AttachmentStatus.Refused, AttachmentReason.Busy);
        else if (S.Veto) Fill(state, AttachmentStatus.Refused, AttachmentReason.Vetoed);
        else
        {
            S.Attachment = AttachmentStatus.Ended;
            S.Loss = AttachmentReason.Voluntary;
            Fill(state, AttachmentStatus.Ended, AttachmentReason.Voluntary);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int End(ulong owner, ulong handle, AttachmentNative.State* state)
    {
        S.Ends++;
        Exit(state);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ForceEnd(ulong owner, ulong handle, AttachmentNative.State* state)
    {
        S.ForceEnds++;
        S.Pending = null;
        S.Attachment = AttachmentStatus.Ended;
        S.Loss = AttachmentReason.Forced;
        Fill(state, AttachmentStatus.Ended, AttachmentReason.Forced);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int EndAs(ulong owner, ulong handle, uint exit, AttachmentNative.State* state)
    {
        S.EndAs.Add(exit);
        Exit(state);
        return 0;
    }

    // ---- kiln.creature_control (the 200-byte table) ----

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int BindBody(ulong owner, uint entity, uint kind, uint retire, CreatureControlNative.BodyKey* key)
    {
        *key = new CreatureControlNative.BodyKey { WorldEpoch = 99, BodyGeneration = 7, Entity = entity };
        return 0;
    }

    private static void Lease(CreatureControlNative.State* state, ulong lease)
    {
        var active = !S.Released && !S.LeaseLost && !S.LeaseWaits;
        *state = new CreatureControlNative.State
        {
            Size = (uint)sizeof(CreatureControlNative.State),
            LeaseState = (uint)(active ? ControlLeaseState.Active : S.LeaseWaits ? ControlLeaseState.Pending : ControlLeaseState.Released),
            RequestedRole = (uint)ControlRole.Ridden,
            EffectiveRole = (uint)ControlRole.Ridden,
            Body = new CreatureControlNative.BodyKey { WorldEpoch = 99, BodyGeneration = 7, Entity = Body },
            Lease = lease,
            WinningLease = active ? lease : 0,
            RequestId = 1,
            TransitionSequence = S.Transition,
        };
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Acquire(ulong owner, CreatureControlNative.Request* request, CreatureControlNative.State* state)
    {
        S.Acquires++;
        if (S.NoLease is { } no)
        {
            *state = new CreatureControlNative.State
            {
                Size = (uint)sizeof(CreatureControlNative.State), LeaseState = (uint)ControlLeaseState.Failed, Result = (uint)no.Code,
            };
            for (var i = 0; i < no.Why.Length; i++) state->Reason[i] = (byte)no.Why[i];
            return 0;
        }
        S.Released = false;
        Lease(state, ++S.Lease);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int QueryLease(ulong owner, ulong lease, CreatureControlNative.State* state)
    {
        Lease(state, lease);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CanDrive(ulong owner, ulong lease, CreatureControlNative.BodyKey body, ulong transition, uint* drive)
    {
        *drive = S.Released || S.LeaseLost ? 0u : 1u;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Release(ulong owner, ulong lease)
    {
        S.Releases++;
        S.Released = true;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NextRequest(ulong owner, ulong* id)
    {
        *id = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReleaseBody(ulong owner, CreatureControlNative.BodyKey body) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DriveGround(ulong owner, CreatureControlNative.GroundCommand* command, uint* result)
    {
        S.GroundDrives++;
        S.Ground = *command;
        S.LastOrder = "ground";
        *result = (uint)GroundDriveResult.Queued;
        return 0;
    }

    private static void State(CreatureControlNative.FlightState* state, FlightPhase phase, uint result) =>
        *state = new CreatureControlNative.FlightState
        {
            Size = (uint)sizeof(CreatureControlNative.FlightState), Phase = (uint)phase, Result = result, Clearance = S.Clearance,
        };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Start(ulong owner, CreatureControlNative.FlightAuthority* a, CreatureControlNative.FlightProfile* p,
        CreatureControlNative.FlightState* state)
    {
        S.Starts++;
        S.Flight = true;
        S.Phase = FlightPhase.TakingOff;
        State(state, S.Phase, (uint)FlightResult.Accepted);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Drive(ulong owner, CreatureControlNative.FlightCommand* command, uint* result)
    {
        S.Drives++;
        S.Move = command->Move;
        S.LastOrder = "direction";
        *result = (uint)(S.Phase == FlightPhase.Airborne && !S.BodyWaits ? FlightResult.Accepted : FlightResult.NotReady);
        return 0;
    }

    // inspect_flight as the native service answers: no record says LostAuthority with NotStarted; Falling and a lost flight say
    // LostAuthority with NoAuthority.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Inspect(ulong owner, CreatureControlNative.FlightAuthority* a, CreatureControlNative.FlightState* state)
    {
        if (S.Refusal != 0) State(state, FlightPhase.LostAuthority, (uint)S.Refusal);
        else if (!S.Flight) State(state, FlightPhase.LostAuthority, (uint)FlightResult.NotStarted);
        else if (S.Phase is FlightPhase.Falling or FlightPhase.LostAuthority)
            State(state, FlightPhase.LostAuthority, (uint)FlightResult.NoAuthority);
        else State(state, S.Phase, S.InspectResult);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int LandFlight(ulong owner, CreatureControlNative.FlightAuthority* a, CreatureControlNative.FlightSite* site,
        CreatureControlNative.FlightState* state)
    {
        S.OldLands++;
        if (S.BodyWaits)
        {
            State(state, S.Phase, (uint)FlightResult.NotReady);
            return 0;
        }
        S.Phase = FlightPhase.Landing;
        State(state, S.Phase, (uint)FlightResult.Accepted);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TakeOff(ulong owner, CreatureControlNative.FlightAuthority* a, CreatureControlNative.FlightTakeOffCommand* command,
        CreatureControlNative.FlightState* state)
    {
        S.TakeOffs++;
        S.TakeOff = *command;
        if (S.TakeOffAnswer == 0)
        {
            S.Flight = true;
            if (S.Phase != FlightPhase.Airborne) S.Phase = FlightPhase.TakingOff;
        }
        State(state, S.Flight ? S.Phase : FlightPhase.Grounded, S.TakeOffAnswer);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DriveVelocity(ulong owner, CreatureControlNative.FlightVelocityCommand* command, uint* result)
    {
        S.VelocityDrives++;
        S.Velocity = command->Velocity;
        S.LastOrder = "velocity";
        *result = (uint)FlightResult.Accepted;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadFlight(ulong owner, CreatureControlNative.FlightAuthority* a, CreatureControlNative.FlightReadingReply* reply)
    {
        S.Reads++;
        if (reply->Flags == CreatureControlNative.ReadingLookOnly) S.Looks++;
        if (S.ReadFails) return 5;
        if (S.Refusal != 0)
        {
            *reply = new CreatureControlNative.FlightReadingReply
            {
                Size = (uint)sizeof(CreatureControlNative.FlightReadingReply), Phase = (uint)FlightPhase.LostAuthority,
                Result = (uint)S.Refusal, TakeOff = (uint)S.Refusal, Height = -1,
                Landing = new()
                {
                    Refusal = (uint)(S.Refusal == FlightResult.NoAuthority ? LandingRefusal.NoAuthority : LandingRefusal.Unavailable),
                },
            };
            return 0;
        }
        var phase = S.Flight ? S.Phase : S.EngineFlies ? FlightPhase.Airborne : FlightPhase.Grounded;
        if (S.Suspended && phase is FlightPhase.Airborne or FlightPhase.Landing) phase = FlightPhase.Suspended;
        *reply = new CreatureControlNative.FlightReadingReply
        {
            Size = (uint)sizeof(CreatureControlNative.FlightReadingReply),
            Phase = (uint)phase,
            Result = (uint)(!S.Flight || phase == FlightPhase.Grounded ? FlightResult.NotStarted
                : phase is FlightPhase.TakingOff or FlightPhase.Airborne && !S.BodyWaits ? FlightResult.Accepted
                : phase == FlightPhase.LostAuthority ? FlightResult.NoAuthority : FlightResult.NotReady),
            TakeOff = (uint)(phase == FlightPhase.Grounded || !S.Flight ? FlightResult.Accepted : FlightResult.NotReady),
            Step = ++S.Step,
            Height = S.Clearance,
            Flags = S.Contact.Step != 0 ? CreatureControlNative.ReadingHasContact : 0,
            Contact = S.Contact,
            Ground = (uint)FlightGround.Ground,
            Landing = new()
            {
                Refusal = (uint)(phase == FlightPhase.Airborne ? S.Below : LandingRefusal.NotFlying), Step = S.Step,
            },
        };
        return 0;
    }

    private static void Landing(CreatureControlNative.LandingCheckReply* reply, uint refusal) =>
        *reply = new CreatureControlNative.LandingCheckReply
        {
            Size = (uint)sizeof(CreatureControlNative.LandingCheckReply), Refusal = refusal, Step = S.Step,
        };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CheckLanding(ulong owner, CreatureControlNative.FlightAuthority* a, CreatureControlNative.FlightLandingCommand* command,
        CreatureControlNative.LandingCheckReply* reply)
    {
        Landing(reply, S.LandAnswer);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Land(ulong owner, CreatureControlNative.FlightAuthority* a, CreatureControlNative.FlightLandingCommand* command,
        CreatureControlNative.LandingCheckReply* reply)
    {
        S.Lands++;
        if (S.LandAnswer == (uint)LandingRefusal.None) S.Phase = FlightPhase.Landing;
        Landing(reply, S.LandAnswer);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CancelLanding(ulong owner, CreatureControlNative.FlightAuthority* a, CreatureControlNative.FlightState* state)
    {
        S.Cancels++;
        if (S.Phase == FlightPhase.Landing && !S.TouchingDown) S.Phase = FlightPhase.Airborne;
        State(state, S.Phase, (uint)FlightResult.Accepted);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Position(uint entity, WorldNative.Vec3* position)
    {
        *position = new WorldNative.Vec3 { X = 2, Y = 40, Z = 0 };   // the rider stands beside the body
        return WorldNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Transform(uint entity, WorldNative.Transform* transform)
    {
        *transform = default;
        transform->Position = new WorldNative.Vec3 { X = 2, Y = 40, Z = 0 };
        transform->Rotation[3] = 1f;
        transform->Scale[0] = transform->Scale[1] = transform->Scale[2] = 1f;
        return WorldNative.Ok;
    }

    // kiln.spawn's table as far as the gait driver reads it: the body's template and place.
    [StructLayout(LayoutKind.Sequential)]
    private struct SpawnEntries
    {
        public ServiceHeader Header;
        public nint Spawn, SpawnItem, Destroy;
        public delegate* unmanaged[Cdecl]<uint, SpawnSnapshot*, int> EntityInfo;
        public nint Find, TemplateFind;
        public delegate* unmanaged[Cdecl]<void*, void*, int> TemplateGet;
        public nint TemplateCount, TemplateAt, TrackedCount, TrackedAt, Cleanup, Refresh, WorldKey, WorldState, Capabilities;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpawnSnapshot
    {
        public uint Size, HasTemplate;
        public fixed byte Template[16];
        public double X, Y, Z;
        public fixed float Rotation[4];
        public float Yaw;
        public uint Tracked;
        public ulong Serial;
        public long SpawnTime;
        public uint HasSpawnTime, Parent;
    }

    private static readonly Guid Template = new("5d9e2f4a-7b1c-4f0e-9a63-2c8b1d4e6f70");

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int EntityInfo(uint entity, SpawnSnapshot* info)
    {
        info->HasTemplate = 1;
        Template.TryWriteBytes(new Span<byte>(info->Template, 16));
        (info->X, info->Y, info->Z) = (2, 40, 0);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NoTemplate(void* id, void* info) => 2;  // NotFound

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ComponentHash(NativeStr name) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* NoComponent(uint entity, uint hash, uint* size) => null;

    private CreatureControlNative.PlayerFlightTable* _cc;
    private AttachmentTable* _attachments;

    public RidePlayerFlightTests()
    {
        S = new Sim();
        IdentitySources.Entities = new Serials();

        var states = Alloc<PlayerStates.Native.Table>();
        states->Header = new ServiceHeader { Size = (uint)sizeof(PlayerStates.Native.Table), Version = 1 };
        states->Scan = &Scan;
        states->InputFields = &InputFields;
        states->InputSession = &InputSession;
        states->ReadInput = &ReadInput;
        Swap(typeof(PlayerStates), "_looked", false);
        Serve("kiln.playerstate", states, typeof(PlayerStates), "_table");

        var players = Alloc<PlayersTable>();
        players->Header = new ServiceHeader { Size = (uint)sizeof(PlayersTable), Version = 1 };
        players->Get = &PlayerGet;
        var playersField = typeof(Players).GetField("_table", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        Swap(typeof(Players), "_table", System.Reflection.Pointer.Box(null, playersField.FieldType));
        Swap(typeof(Players), "_looked", false);
        Backend.Tables["kiln.players"] = (nint)players;

        var client = Alloc<ClientTable>();
        client->Header = new ServiceHeader { Size = (uint)sizeof(ClientTable), Version = 1 };
        client->State = &ClientStateFn;
        var clientField = typeof(Client).GetField("_table", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        Swap(typeof(Client), "_table", System.Reflection.Pointer.Box(null, clientField.FieldType));
        Backend.Tables["kiln.client"] = (nint)client;

        var holds = Alloc<PlayerActionHoldsNative.InstalledTable>();
        holds->Base.Header = new ServiceHeader { Size = (uint)sizeof(PlayerActionHoldsNative.InstalledTable), Version = 1 };
        holds->Base.Status = &HoldStatus;
        holds->Base.Acquire = &HoldAcquire;
        holds->Base.Release = &HoldRelease;
        holds->IsInstalled = &HoldInstalled;
        Backend.Tables[PlayerActionHoldsNative.Service] = (nint)holds;

        _attachments = Alloc<AttachmentTable>();
        _attachments->Force.Prefix.Header = new ServiceHeader { Size = (uint)sizeof(AttachmentTable), Version = 1 };
        _attachments->Force.Prefix.Open = &Open;
        _attachments->Force.Prefix.Attach = &Attach;
        _attachments->Force.Prefix.Update = &Update;
        _attachments->Force.Prefix.Query = &Query;
        _attachments->Force.Prefix.End = &End;
        _attachments->Force.ForceEnd = &ForceEnd;
        _attachments->EndAs = &EndAs;
        Backend.Tables["kiln.attachments"] = (nint)_attachments;

        _cc = Alloc<CreatureControlNative.PlayerFlightTable>();
        ref var ground = ref _cc->Landing.Flight.Mover.Ground;
        ground.Base.Header = new ServiceHeader { Size = (uint)sizeof(CreatureControlNative.PlayerFlightTable), Version = 1 };
        ground.Base.BindBody = &BindBody;
        ground.Base.AcquireControl = &Acquire;
        ground.Base.QueryControl = &QueryLease;
        ground.Base.CanDrive = &CanDrive;
        ground.Base.ReleaseControl = &Release;
        ground.Base.NextRequest = &NextRequest;
        ground.Base.ReleaseBody = &ReleaseBody;
        ground.DriveGround = &DriveGround;
        _cc->Landing.Flight.Start = &Start;
        _cc->Landing.Flight.Drive = &Drive;
        _cc->Landing.Flight.Inspect = &Inspect;
        _cc->Landing.Land = &LandFlight;
        _cc->TakeOff = &TakeOff;
        _cc->DriveVelocity = &DriveVelocity;
        _cc->ReadFlight = &ReadFlight;
        _cc->CheckLanding = &CheckLanding;
        _cc->Land = &Land;
        _cc->CancelLanding = &CancelLanding;
        CreatureControlNative.SwapTableForTest((CreatureControlNative.Table*)_cc);

        var world = Alloc<WorldNative.Table>();
        world->Header = new ServiceHeader { Size = (uint)sizeof(WorldNative.Table), Version = WorldNative.Version };
        world->GetPosition = &Position;
        world->GetTransform = &Transform;
        world->ComponentHash = &ComponentHash;
        world->Component = &NoComponent;
        Swap(typeof(WorldNative), "_looked", false);
        Serve(WorldNative.Name, world, typeof(WorldNative), "_table");

        foreach (var row in new[]
                 {
                     RideSeats.PlayerCarryCapability, RideSeats.FlightRiddenCapability, RideSeats.LandingCapability,
                     "attachments.root", "creature_control", "creature_control.ground", "creature_control.flight",
                     "creature_control.flight.profiles",
                 })
            Backend.Features.Add(row);
    }

    public override void Dispose()
    {
        // Whatever a test left in the way: the seat table is one for all tests, so no ride may outlive its own.
        Confirm();
        (S.Veto, S.HoldLost, S.LeaseWaits, S.ReadFails, S.Refusal) = (false, false, false, false, default);
        HostAccess.Current = Mod;
        foreach (var id in _boarded) RideSeats.EndAs(id, RideExit.LetGo);
        Walk(4);
        Mod.Retire();
        CreatureControlNative.SwapTableForTest(_control.Table, _control.Overridden);
        IdentitySources.Entities = _entities;
        base.Dispose();
    }

    // Starting gaits needs the server tick of a world: the ride's (the fake attachments capture world 99).
    private sealed class GaitPool() : KitTaskPool(0, () => true, "gait-test-", notifyEnded: false)
    {
        public override ulong ServerSession => 99;
    }

    private void ServeSpawn()
    {
        var spawn = Alloc<SpawnEntries>();
        spawn->Header = new ServiceHeader { Size = (uint)sizeof(SpawnEntries), Version = 1 };
        spawn->EntityInfo = &EntityInfo;
        spawn->TemplateGet = &NoTemplate;
        // As Serve, with the wrapper's own (private) pointer type for the cached field.
        var cached = typeof(Spawn).GetField("_table", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        Swap(typeof(Spawn), "_table", System.Reflection.Pointer.Box(null, cached.FieldType));
        Backend.Tables["kiln.spawn"] = (nint)spawn;
    }

    private static RideSeat Seat(RideDrive drive = RideDrive.Seat) =>
        new(new AttachmentEntity(new AttachmentNative.Key { Entity = Body, Generation = 7, World = 99 }), Saddle, 10f, true)
        {
            Drive = drive,
        };

    /// <summary>Boards and confirms the attachment: an active ride.</summary>
    private RideSessionId Ride(RideSeat? seat = null)
    {
        var boarding = RideSeats.Board(seat ?? Seat(), new EntityId(Rider));
        Assert.Equal((RideStatus.Boarding, RideReason.None), (boarding.Status, boarding.Reason));
        _boarded.Add(boarding.Id);
        Step();
        S.Attachment = AttachmentStatus.Active;
        Step();
        Assert.Equal(RideStatus.Active, RideSeats.Inspect(boarding.Id).Status);
        return boarding.Id;
    }

    private static void Confirm()
    {
        if (S.Pending is { } moved) S.Offset = moved;
        S.Pending = null;
    }

    private static RideSnapshot Now(RideSessionId id) => RideSeats.Inspect(id);

    private void Fly(RideSessionId id)
    {
        Assert.Equal(FlightResult.Accepted, RideSeats.TakeOff(id).Result);
        S.Phase = FlightPhase.Airborne;
        Step();
        Assert.Equal(FlightPhase.Airborne, Now(id).FlightPhase);
    }

    // ---- one ride, ground to air to ground ----

    [Fact]
    public void AGroundSeatTakesOffFliesLandsAndGallopsAsOneRide()
    {
        var id = Ride();
        var lease = Now(id).Lease;
        Assert.NotEqual(default, lease);
        Assert.Equal(FlightPhase.Grounded, Now(id).FlightPhase);
        Assert.Equal((uint)GroundGait.Sprint, S.Ground.Gait);

        var state = RideSeats.TakeOff(id, new FlightTakeOff { Style = TakeOffStyle.Running, Mode = FlightMode.Momentum });
        Assert.Equal(FlightResult.Accepted, state.Result);
        Assert.Equal((1u, 1u), (S.TakeOff.Style, S.TakeOff.Profile.Mode));
        var ground = S.GroundDrives;
        Step();  // taking off: the seat sends nothing
        Assert.Equal((RideStatus.Active, FlightPhase.TakingOff), (Now(id).Status, Now(id).FlightPhase));
        Assert.Equal((ground, 0, 0), (S.GroundDrives, S.Drives, S.Starts));

        S.Phase = FlightPhase.Airborne;
        Step(2);
        Assert.Equal(2, S.Drives);
        Assert.Equal(ground, S.GroundDrives);
        Assert.True(S.Move.Z > 0.9f, $"the seat flies forward: {S.Move}");

        var landing = RideSeats.Land(id);
        Assert.True(landing.Ok);
        var drives = S.Drives;
        Step(2);  // landing: nothing sent
        Assert.Equal((RideStatus.Active, FlightPhase.Landing, RideReason.None), (Now(id).Status, Now(id).FlightPhase, Now(id).Reason));
        Assert.Equal((drives, ground), (S.Drives, S.GroundDrives));

        S.Phase = FlightPhase.Grounded;
        S.Jump = true;  // a press held through the landing does not jump
        Step();
        Assert.Equal((RideStatus.Active, FlightPhase.Grounded), (Now(id).Status, Now(id).FlightPhase));
        Assert.Equal((ground + 1, (uint)GroundGait.Sprint, 0u), (S.GroundDrives, S.Ground.Gait, S.Ground.Jump));
        Assert.Equal((lease, id), (Now(id).Lease, Now(id).Id));
        Assert.Equal((1, 1, 0, 0), (S.Acquires, S.Attaches, S.Releases, S.Ends));
        Assert.Equal(0, S.Starts);
    }

    [Fact]
    public void AFlightStartedThroughCreatureControlIsFollowedToo()
    {
        var id = Ride();
        var authority = CreatureControl.Inspect(Now(id).Lease)!;
        Assert.Equal(FlightResult.Accepted, CreatureControl.StartFlight(authority, new FlightProfile(6, 4, 20, 24)).Result);
        S.Phase = FlightPhase.Airborne;
        var ground = S.GroundDrives;
        Step();
        Assert.Equal((RideStatus.Active, FlightPhase.Airborne), (Now(id).Status, Now(id).FlightPhase));
        Assert.Equal((ground, 1), (S.GroundDrives, S.Drives));
    }

    [Fact]
    public void ATakeOffThatDoesNotHappenAndAnUnexpectedTouchDownLeaveTheRideOnTheGround()
    {
        var id = Ride();
        S.TakeOffAnswer = (uint)FlightResult.NotReady;
        Assert.Equal(FlightResult.NotReady, RideSeats.TakeOff(id).Result);
        S.TakeOffAnswer = 0;
        Assert.Equal(FlightResult.Accepted, RideSeats.TakeOff(id).Result);
        S.Phase = FlightPhase.TimedOut;
        S.InspectResult = (uint)FlightResult.Unavailable;
        var ground = S.GroundDrives;
        Step();
        Assert.Equal((RideStatus.Active, ground + 1), (Now(id).Status, S.GroundDrives));

        S.InspectResult = 0;
        Fly(id);
        S.Phase = FlightPhase.Grounded;
        ground = S.GroundDrives;
        Step();
        Assert.Equal((RideStatus.Active, ground + 1, 0), (Now(id).Status, S.GroundDrives, S.Starts));
    }

    [Fact]
    public void AHeldJumpOnTheGroundDoesNotTakeAGroundSeatOff()
    {
        var id = Ride();
        Fly(id);
        S.Phase = FlightPhase.Grounded;
        S.Jump = true;
        Step(3);
        Assert.Equal((0, 1, FlightPhase.Grounded), (S.Starts, S.TakeOffs, Now(id).FlightPhase));
    }

    // ---- who steers ----

    [Fact]
    public void TheModsOrderAfterTheSeatsWinsAndModDriveSubmitsNeutral()
    {
        var id = Ride();
        Fly(id);
        var authority = CreatureControl.Inspect(Now(id).Lease)!;
        Step();  // the seat, then the mod in the same step
        Assert.Equal(FlightResult.Accepted, CreatureControl.DriveFlightVelocity(authority, new FlightVelocity(new Vector3(0, 0, 30), default)));
        Assert.Equal(("velocity", 30f), (S.LastOrder, S.Velocity.Z));

        var snapshot = RideSeats.SetDrive(id, RideDrive.Mod);
        Assert.Equal((RideStatus.Active, RideDrive.Mod), (snapshot.Status, snapshot.Drive));
        Step();
        Assert.Equal(Vector3.Zero, S.Move);

        S.Phase = FlightPhase.Grounded;
        Step();
        Assert.Equal((0f, 0f, 0u), (S.Ground.MoveX, S.Ground.MoveZ, S.Ground.Jump));
        Assert.Equal((uint)GroundGait.Walk, S.Ground.Gait);

        Assert.Equal(RideDrive.Seat, RideSeats.SetDrive(id, RideDrive.Seat).Drive);
        Step();
        Assert.Equal((uint)GroundGait.Sprint, S.Ground.Gait);
        Assert.Throws<ArgumentOutOfRangeException>(() => RideSeats.SetDrive(id, (RideDrive)7));
    }

    [Fact]
    public void ASeatCanStartWithModDriveAndAnUnknownDriveIsNoSeat()
    {
        var id = Ride(Seat(RideDrive.Mod));
        Assert.Equal((RideDrive.Mod, 0f, 0f), (Now(id).Drive, S.Ground.MoveX, S.Ground.MoveZ));
        Assert.True(S.GroundDrives > 0);
        Assert.Equal(RideReason.InvalidSeat, RideSeats.Board(Seat((RideDrive)7), new EntityId(Rider)).Reason);
    }

    // ---- moving the rider ----

    [Fact]
    public void TheNewestMoveWinsAndThereOnlyWhenConfirmed()
    {
        var id = Ride();
        Assert.Equal((Saddle, (AttachmentOffset?)null), (Now(id).Offset, Now(id).MovingTo));
        Assert.Equal(new RideMove(RideMoveStatus.There, RideReason.None, Saddle), RideSeats.Move(id, Saddle));
        Assert.Equal(0, S.Updates);

        Assert.Equal(new RideMove(RideMoveStatus.Moving, RideReason.None, Saddle), RideSeats.Move(id, Front));
        Assert.Equal(new RideMove(RideMoveStatus.Moving, RideReason.None, Saddle), RideSeats.Move(id, Back));
        Step(2);
        Assert.Equal((1, Front), (S.Updates, S.Pending));
        Assert.Equal((Saddle, (AttachmentOffset?)Back), (Now(id).Offset, Now(id).MovingTo));

        Confirm();
        Step();
        Assert.Equal((2, Back), (S.Updates, S.Pending));
        Assert.Equal((Front, (AttachmentOffset?)Back), (Now(id).Offset, Now(id).MovingTo));
        Assert.Equal(RideMoveStatus.Moving, RideSeats.Move(id, Back).Status);

        Confirm();
        Step();
        Assert.Equal((Back, (AttachmentOffset?)null), (Now(id).Offset, Now(id).MovingTo));
        Assert.Equal(RideMoveStatus.There, RideSeats.Move(id, Back).Status);
        Assert.Equal(2, S.Updates);
    }

    [Fact]
    public void AMoveBackWhileTheFirstIsOnItsWayIsStillAMove()
    {
        var id = Ride();
        Assert.Equal(RideMoveStatus.Moving, RideSeats.Move(id, Front).Status);
        Assert.Equal(RideMoveStatus.Moving, RideSeats.Move(id, Saddle).Status);
        Assert.Equal((Saddle, (AttachmentOffset?)Saddle), (Now(id).Offset, Now(id).MovingTo));  // Front is under way, then back
        Confirm();
        Step();
        Assert.Equal((Front, (AttachmentOffset?)Saddle), (Now(id).Offset, Now(id).MovingTo));
        Confirm();
        Step();
        Assert.Equal((Saddle, (AttachmentOffset?)null, 2), (Now(id).Offset, Now(id).MovingTo, S.Updates));
    }

    [Fact]
    public void TheOffsetIsTheRelationsAlsoWhenTheModMovedItsRiderThroughTheAttachment()
    {
        var id = Ride();
        S.Offset = Back;
        Step();
        Assert.Equal((Back, (AttachmentOffset?)null), (Now(id).Offset, Now(id).MovingTo));
        Assert.Equal(new RideMove(RideMoveStatus.There, RideReason.None, Back), RideSeats.Move(id, Back));
        Assert.Equal(new RideMove(RideMoveStatus.Moving, RideReason.None, Back), RideSeats.Move(id, Saddle));
    }

    [Fact]
    public void AMoveThatFailsLeavesTheRiderWhereTheyAre()
    {
        var id = Ride();
        S.UpdateRefusal = AttachmentReason.Vetoed;
        Assert.Equal(new RideMove(RideMoveStatus.Refused, RideReason.AttachmentRefused, Saddle), RideSeats.Move(id, Front));
        Assert.Null(Now(id).MovingTo);

        S.UpdateRefusal = 0;
        Assert.Equal(RideMoveStatus.Moving, RideSeats.Move(id, Front).Status);
        S.Pending = null;  // the engine gives the change up
        Step(40);
        Assert.Equal((RideStatus.Active, Saddle, (AttachmentOffset?)null), (Now(id).Status, Now(id).Offset, Now(id).MovingTo));

        var crooked = new AttachmentOffset(new Vector3(float.NaN, 0, 0), Quaternion.Identity);
        Assert.Equal(new RideMove(RideMoveStatus.Refused, RideReason.InvalidSeat, Saddle), RideSeats.Move(id, crooked));
    }

    [Fact]
    public void AMoveWhileBoardingIsSentOnceTheRideIsActive()
    {
        var boarding = RideSeats.Board(Seat(), new EntityId(Rider));
        _boarded.Add(boarding.Id);
        Assert.Equal(RideMoveStatus.Moving, RideSeats.Move(boarding.Id, Front).Status);
        Step();
        Assert.Equal(0, S.Updates);
        S.Attachment = AttachmentStatus.Active;
        Step(2);
        Assert.Equal((1, Front), (S.Updates, S.Pending));
        Confirm();
        Step();
        Assert.Equal(Front, Now(boarding.Id).Offset);
    }

    // ---- ends ----

    [Theory]
    [InlineData(RideExit.Normal)]
    [InlineData(RideExit.SafeFall)]
    [InlineData(RideExit.LetGo)]
    public void EndDuringAMoveFollowsByItself(RideExit how)
    {
        var id = Ride();
        Assert.Equal(RideMoveStatus.Moving, RideSeats.Move(id, Front).Status);
        var waiting = RideSeats.EndAs(id, how);
        Assert.Equal((RideStatus.Active, RideReason.Voluntary), (waiting.Status, waiting.Reason));
        Assert.Equal(new RideMove(RideMoveStatus.Refused, RideReason.Voluntary, Saddle), RideSeats.Move(id, Back));
        Step(3);
        Assert.Equal((0, 0), (S.Ends, S.EndAs.Count));
        Confirm();
        Step();
        var ended = Now(id);
        Assert.Equal((RideStatus.Ended, RideReason.Voluntary), (ended.Status, ended.Reason));
        Assert.Equal((default(ControlLeaseId), (AttachmentOffset?)null), (ended.Lease, ended.MovingTo));
        if (how == RideExit.Normal) Assert.Equal((1, 0), (S.Ends, S.EndAs.Count));
        else Assert.Equal([how == RideExit.SafeFall ? 1u : 2u], S.EndAs);
    }

    [Theory]
    [InlineData(RideExit.SafeFall, 1u, false)]
    [InlineData(RideExit.LetGo, 2u, false)]
    [InlineData(RideExit.SafeFall, 1u, true)]
    [InlineData(RideExit.LetGo, 2u, true)]
    public void LettingGoEndsAtOnceOnTheGroundAndInTheAir(RideExit how, uint exit, bool inTheAir)
    {
        var id = Ride();
        if (inTheAir) Fly(id);
        var ended = RideSeats.EndAs(id, how);
        Assert.Equal((RideStatus.Ended, RideReason.Voluntary), (ended.Status, ended.Reason));
        Assert.Equal([exit], S.EndAs);
        Assert.Equal((0, 0, 0, 1), (S.Ends, S.OldLands, S.ForceEnds, S.Releases));
    }

    [Fact]
    public void ANormalEndOnTheGroundGetsOffInPlace()
    {
        var id = Ride();
        var ended = RideSeats.EndAs(id, RideExit.Normal);
        Assert.Equal((RideStatus.Ended, RideReason.Voluntary, 1, 0), (ended.Status, ended.Reason, S.Ends, S.EndAs.Count));
        Assert.Throws<ArgumentOutOfRangeException>(() => RideSeats.EndAs(id, (RideExit)3));
    }

    [Fact]
    public void AVetoedExitKeepsTheRideAndATableWithoutTheExitRefusesIt()
    {
        var id = Ride();
        S.Veto = true;
        var vetoed = RideSeats.EndAs(id, RideExit.SafeFall);
        Assert.Equal((RideStatus.Active, RideReason.AttachmentRefused), (vetoed.Status, vetoed.Reason));

        S.Veto = false;
        _attachments->Force.Prefix.Header.Size = (uint)sizeof(AttachmentNative.ForceTable);
        var refused = RideSeats.EndAs(id, RideExit.LetGo);
        Assert.Equal((RideStatus.Active, RideReason.Unavailable), (refused.Status, refused.Reason));
        Assert.Equal((0, 0, 0), (S.Ends, S.ForceEnds, S.Releases));
        Step();
        Assert.Equal(RideStatus.Active, Now(id).Status);
        _attachments->Force.Prefix.Header.Size = (uint)sizeof(AttachmentTable);
    }

    [Fact]
    public void EndInTheAirLandsFirstAndWithoutAPlaceTheRideGoesOnWithTheReason()
    {
        var id = Ride();
        Fly(id);
        S.Clearance = -1;  // no ground known below
        var stays = RideSeats.End(id);
        Assert.Equal((RideStatus.Active, RideReason.ProtectionUnavailable), (stays.Status, stays.Reason));
        Step(2);
        Assert.Equal((RideStatus.Active, 0, 0), (Now(id).Status, S.OldLands, S.Ends));

        S.Clearance = 5;
        var landing = RideSeats.End(id);
        Assert.Equal((RideStatus.Active, RideReason.Voluntary, 1), (landing.Status, landing.Reason, S.OldLands));
        Step(2);
        Assert.Equal(RideStatus.Active, Now(id).Status);
        S.Phase = FlightPhase.Grounded;
        Step();
        Assert.Equal((RideStatus.Ended, RideReason.Voluntary, 1), (Now(id).Status, Now(id).Reason, S.Ends));
    }

    [Fact]
    public void TakeOffBreaksOffALandingAlsoTheOneOfAnEnd()
    {
        var id = Ride();
        Fly(id);
        Assert.Equal(RideReason.Voluntary, RideSeats.End(id).Reason);
        var flying = RideSeats.TakeOff(id);
        Assert.Equal((FlightResult.Accepted, FlightPhase.Airborne), (flying.Result, flying.Phase));
        Assert.Equal((1, 1), (S.Cancels, S.TakeOffs));
        Assert.Equal((RideStatus.Active, RideReason.None), (Now(id).Status, Now(id).Reason));
        Step(2);
        S.Phase = FlightPhase.Grounded;
        Step();
        Assert.Equal((RideStatus.Active, 0), (Now(id).Status, S.Ends));
    }

    [Fact]
    public void ATakeOffOnceTheEngineSetsTheCreatureDownIsNotReadyAndTheEndGoesOn()
    {
        var id = Ride();
        Fly(id);
        Assert.Equal(RideReason.Voluntary, RideSeats.End(id).Reason);
        S.TouchingDown = true;
        var late = RideSeats.TakeOff(id);
        Assert.Equal((FlightResult.NotReady, FlightPhase.Landing), (late.Result, late.Phase));
        Assert.Equal(RideReason.Voluntary, Now(id).Reason);
        S.Phase = FlightPhase.Grounded;
        Step();
        Assert.Equal((RideStatus.Ended, RideReason.Voluntary), (Now(id).Status, Now(id).Reason));
    }

    [Fact]
    public void TheSnapshotHasThePhaseOfTheModsOwnCallAtOnce()
    {
        var id = Ride();
        Assert.Equal(FlightResult.Accepted, RideSeats.TakeOff(id).Result);
        Assert.Equal(FlightPhase.TakingOff, Now(id).FlightPhase);
        S.Phase = FlightPhase.Airborne;
        Step();
        Assert.True(RideSeats.Land(id).Ok);
        Assert.Equal(FlightPhase.Landing, Now(id).FlightPhase);
        Assert.Equal(FlightResult.Accepted, RideSeats.TakeOff(id).Result);
        Assert.Equal(FlightPhase.Airborne, Now(id).FlightPhase);
        Assert.Equal(FlightPhase.Landing, RideSeats.End(id).FlightPhase);
    }

    [Fact]
    public void ABrokenOffLandingAndAKnockDownKeepTheRide()
    {
        var id = Ride();
        Fly(id);
        Assert.True(RideSeats.Land(id, new FlightLanding { Style = LandingStyle.Running }).Ok);
        Step();
        S.Phase = FlightPhase.Airborne;  // broken off by itself
        var drives = S.Drives;
        Step();
        Assert.Equal((RideStatus.Active, drives + 1), (Now(id).Status, S.Drives));

        S.Phase = FlightPhase.Falling;
        var ground = S.GroundDrives;
        Step(3);
        Assert.Equal((RideStatus.Active, FlightPhase.Falling), (Now(id).Status, Now(id).FlightPhase));
        Assert.Equal((drives + 1, ground), (S.Drives, S.GroundDrives));
        var stays = RideSeats.End(id);
        Assert.Equal((RideStatus.Active, RideReason.ProtectionUnavailable), (stays.Status, stays.Reason));
        S.Phase = FlightPhase.Grounded;
        Step();
        Assert.Equal((RideStatus.Active, ground + 1), (Now(id).Status, S.GroundDrives));
    }

    // The place around the creature isn't loaded for a moment: the native flight waits and says when it is over. The seat's
    // two seconds are for a flight that doesn't answer at all, and the rider can get off meanwhile.
    [Theory]
    [InlineData(FlightResult.Accepted)]
    [InlineData(FlightResult.NotReady)]
    [InlineData(FlightResult.LandingAborted)]
    public void ACreatureThatIsNotReadyKeepsTheRideAndTheRiderCanGetOff(FlightResult inspected)
    {
        var id = Ride();
        Fly(id);
        S.BodyWaits = true;
        S.InspectResult = (uint)inspected;
        Step(60 * 10);
        Assert.Equal((RideStatus.Active, FlightPhase.Airborne), (Now(id).Status, Now(id).FlightPhase));
        Assert.Equal((FlightResult?)FlightResult.NotReady, RideSeats.ReadFlight(id).Result);
        var stays = RideSeats.End(id);  // no place to land is known there
        Assert.Equal((RideStatus.Active, RideReason.ProtectionUnavailable), (stays.Status, stays.Reason));
        S.BodyWaits = false;
        S.InspectResult = (uint)FlightResult.Accepted;
        Step(3);
        Assert.Equal(RideStatus.Active, Now(id).Status);
        S.BodyWaits = true;
        Step(3);
        RideSeats.EndAs(id, RideExit.SafeFall);
        Step(2);
        Assert.Equal((RideStatus.Ended, RideReason.Voluntary), (Now(id).Status, Now(id).Reason));
        Assert.DoesNotContain(Backend.Lines, l => l.Contains("closed by Kiln", StringComparison.Ordinal));
    }

    // The seat goes by the new phase for every mod; a mod made before it existed still reads the one it knows.
    [Theory]
    [InlineData("0.2.79", FlightPhase.Airborne)]
    [InlineData("0.2.80", FlightPhase.Suspended)]
    public void AModMadeBeforeSuspendedReadsAirborneOnItsRide(string madeFor, FlightPhase reads)
    {
        Mod.BuiltForApi = Version.Parse(madeFor);
        var id = Ride();
        Fly(id);
        S.BodyWaits = S.Suspended = true;
        Step(60 * 5);
        var reading = RideSeats.ReadFlight(id);
        Assert.Equal((RideStatus.Active, reads), (Now(id).Status, Now(id).FlightPhase));
        Assert.Equal((reads, (FlightResult?)FlightResult.NotReady), (reading.Phase, reading.Result));
        S.BodyWaits = S.Suspended = false;
        Step(3);
        Assert.Equal((RideStatus.Active, FlightPhase.Airborne), (Now(id).Status, Now(id).FlightPhase));
        Assert.Equal(FlightPhase.Airborne, RideSeats.ReadFlight(id).Phase);
    }

    // A teleport took the rider away: the native seat ends by itself, as if they had got off. No landing is tried, nothing
    // detaches them a second time, and it is no ride that Kiln closed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARiderWhoIsTeleportedAwayHasLeftTheSeat(bool landing)
    {
        var id = Ride();
        Fly(id);
        if (landing)
        {
            RideSeats.End(id);
            Step(1);
            Assert.Equal(RideStatus.Active, Now(id).Status);
        }
        var ends = (S.Ends, S.ForceEnds, S.EndAs.Count);
        (S.Attachment, S.Loss) = (AttachmentStatus.Ending, AttachmentReason.Voluntary);
        Step(1);
        Assert.NotEqual(RideStatus.Active, Now(id).Status);
        S.Attachment = AttachmentStatus.Ended;
        Step(2);
        Assert.Equal((RideStatus.Ended, RideReason.Voluntary), (Now(id).Status, Now(id).Reason));
        Assert.Equal(ends, (S.Ends, S.ForceEnds, S.EndAs.Count));
        Assert.DoesNotContain(Backend.Lines, l => l.Contains("closed by Kiln", StringComparison.Ordinal));
    }

    // A ride Kiln closes says so once, with where that came from. One a mod or a player ends doesn't.
    [Fact]
    public void ARideThatKilnClosesSaysWhereThatCameFrom()
    {
        string Line(RideSessionId ride) =>
            Assert.Single(Backend.Lines, l => l.Contains($"ride {ride} ", StringComparison.Ordinal) && l.Contains("closed by Kiln", StringComparison.Ordinal));

        var lost = Ride();
        Fly(lost);
        S.Phase = FlightPhase.LostAuthority;
        Step(5);
        Assert.Equal(RideReason.AuthorityLost, Now(lost).Reason);
        Assert.Contains("AuthorityLost, from the drive step: the flight lost the creature", Line(lost));

        (S.Attachment, S.Flight, S.Phase) = (AttachmentStatus.Pending, false, FlightPhase.Grounded);
        var stuck = Ride();
        Fly(stuck);
        S.InspectResult = (uint)FlightResult.NotReady;  // no order reaches the engine, and the reading knows no reason
        Step(60 * 3);
        Assert.Equal(RideReason.TimedOut, Now(stuck).Reason);
        Assert.Contains("TimedOut, from the drive step: the flight", Line(stuck));

        (S.Attachment, S.Flight, S.Phase, S.InspectResult) = (AttachmentStatus.Pending, false, FlightPhase.Grounded, 0);
        var gone = Ride();
        S.Attachment = AttachmentStatus.Ended;
        S.Loss = AttachmentReason.ParentDied;
        Step(3);
        Assert.Contains("Stale, from the attachment", Line(gone));

        (S.Attachment, S.Loss) = (AttachmentStatus.Pending, default);
        var left = Ride();
        RideSeats.EndAs(left, RideExit.LetGo);
        Step(3);
        Assert.Equal(RideReason.Voluntary, Now(left).Reason);
        Assert.DoesNotContain(Backend.Lines, l => l.Contains($"ride {left} ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(AttachmentReason.ParentDied, RideReason.Stale)]
    [InlineData(AttachmentReason.ChildDied, RideReason.Stale)]
    [InlineData(AttachmentReason.Disconnected, RideReason.Disconnected)]
    public void WhatEndsARideOnTheGroundEndsItInTheAir(AttachmentReason loss, RideReason reason)
    {
        var id = Ride();
        Fly(id);
        S.Attachment = AttachmentStatus.Ended;
        S.Loss = loss;
        Step();
        Assert.Equal((RideStatus.Ended, reason), (Now(id).Status, Now(id).Reason));
        Assert.Equal((0, 1), (S.OldLands, S.Releases));
    }

    [Theory]
    [InlineData(false, RideReason.ActionsUnavailable)]
    [InlineData(true, RideReason.Forced)]
    public void ALostActionHoldOrAnOperatorEndsTheRideInTheAirWithoutLandingFirst(bool operatorEnd, RideReason reason)
    {
        var id = Ride();
        Fly(id);
        if (operatorEnd)
        {
            RideSeats.RegisterOperatorCommand();
            Assert.True(Commands.Execute(CommandSource.Console, $"rides end {id}").Ok);
        }
        else S.HoldLost = true;
        Step(3);
        Assert.Equal((RideStatus.Ended, reason), (Now(id).Status, Now(id).Reason));
        Assert.Equal((0, 0, 1), (S.OldLands, S.Lands, S.Releases));
        S.HoldLost = false;
    }

    [Fact]
    public void ALostLeaseOrLostFlightEndsTheRideInTheAir()
    {
        var id = Ride();
        Fly(id);
        S.LeaseLost = true;
        Step(3);
        Assert.Equal((RideStatus.Ended, RideReason.AuthorityLost), (Now(id).Status, Now(id).Reason));

        S.LeaseLost = false;
        S.Attachment = AttachmentStatus.Pending;
        S.Flight = false;
        S.Phase = FlightPhase.Grounded;
        var next = Ride();
        Fly(next);
        S.InspectResult = (uint)FlightResult.Unavailable;
        Step(3);
        Assert.Equal((RideStatus.Ended, RideReason.Unavailable), (Now(next).Status, Now(next).Reason));
    }

    [Theory]
    [InlineData(FlightResult.Unavailable, RideReason.Unavailable)]
    [InlineData(FlightResult.NoAuthority, RideReason.AuthorityLost)]
    public void AFlightThatCanNoLongerBeReadEndsTheRideInTheAir(FlightResult refusal, RideReason reason)
    {
        var id = Ride();
        Fly(id);
        var ground = S.GroundDrives;
        S.Refusal = refusal;  // read_flight and inspect_flight both answer without a step
        Step(3);
        Assert.Equal((RideStatus.Ended, reason), (Now(id).Status, Now(id).Reason));
        Assert.Equal((ground, 1, 0), (S.GroundDrives, S.Releases, S.OldLands));
    }

    [Fact]
    public void AReadingThatFailsOnceDoesNotEndAFlight()
    {
        var id = Ride();
        Fly(id);
        var (ground, drives) = (S.GroundDrives, S.Drives);
        S.ReadFails = true;  // inspect_flight still knows the flight
        Step(2);
        Assert.Equal((RideStatus.Active, FlightPhase.Airborne), (Now(id).Status, Now(id).FlightPhase));
        Assert.Equal((ground, drives + 2), (S.GroundDrives, S.Drives));
        S.Phase = FlightPhase.Grounded;
        Step();
        Assert.Equal((RideStatus.Active, ground + 1), (Now(id).Status, S.GroundDrives));
    }

    [Fact]
    public void ALostFlightEndsTheRideInsteadOfWalkingInTheAir()
    {
        var id = Ride();
        Fly(id);
        var ground = S.GroundDrives;
        S.Phase = FlightPhase.LostAuthority;  // the reading has its step
        Step(3);
        Assert.Equal((RideStatus.Ended, RideReason.AuthorityLost), (Now(id).Status, Now(id).Reason));
        Assert.Equal((ground, 1), (S.GroundDrives, S.Releases));
    }

    [Fact]
    public void ANewLeaseTransitionEndsTheRideAlsoWhenTheCreatureTookOffInTheSameStep()
    {
        var id = Ride();
        Assert.Equal(FlightResult.Accepted, RideSeats.TakeOff(id).Result);
        S.Transition++;
        Step(3);
        Assert.Equal((RideStatus.Ended, RideReason.AuthorityLost), (Now(id).Status, Now(id).Reason));
    }

    [Theory]
    [InlineData(LandingRefusal.NoGround)]
    [InlineData(LandingRefusal.NotLoaded)]
    [InlineData(LandingRefusal.Uneven)]
    [InlineData(LandingRefusal.Blocked)]
    [InlineData(LandingRefusal.Water)]
    public void EndOverABadPlaceSaysSoAtOnceAndTheRideGoesOn(LandingRefusal below)
    {
        var id = Ride();
        Fly(id);
        S.Below = below;
        var stays = RideSeats.End(id);
        Assert.Equal((RideStatus.Active, RideReason.ProtectionUnavailable, 0), (stays.Status, stays.Reason, S.OldLands));
        Assert.Equal(below, RideSeats.ReadFlight(id).Landing.Refusal);
        var drives = S.Drives;
        Step();
        Assert.Equal((RideStatus.Active, RideReason.None, drives + 1), (Now(id).Status, Now(id).Reason, S.Drives));

        S.Below = LandingRefusal.Pending;  // not looked yet: Kiln tries
        Assert.Equal((RideReason.Voluntary, 1), (RideSeats.End(id).Reason, S.OldLands));
    }

    // ---- a ride without a flight call: as in 33.26 ----

    [Fact]
    public void ACreatureTheEngineFliesIsRiddenAsBefore()
    {
        var id = Ride();
        S.EngineFlies = true;  // a stock flyer: no flight of Kiln's on the lease
        var ground = S.GroundDrives;
        Step(3);
        Assert.Equal((RideStatus.Active, ground + 3), (Now(id).Status, S.GroundDrives));
        Assert.Equal((0, 0), (S.Drives, S.Starts));
        Assert.Equal(FlightPhase.Airborne, Now(id).FlightPhase);
        var ended = RideSeats.End(id);  // gets off in place, no landing first
        Assert.Equal((RideStatus.Ended, RideReason.Voluntary, 1, 0), (ended.Status, ended.Reason, S.Ends, S.OldLands));
    }

    [Theory]
    [InlineData(FlightResult.Unavailable, false)]
    [InlineData(FlightResult.NoAuthority, false)]  // the switch playerFlight is off
    [InlineData(default(FlightResult), true)]
    public void AGroundRideDoesNotNeedAFlightReading(FlightResult refusal, bool fails)
    {
        var id = Ride();
        (S.Refusal, S.ReadFails) = (refusal, fails);
        var ground = S.GroundDrives;
        Step(3);
        Assert.Equal((RideStatus.Active, ground + 3, FlightPhase.Grounded), (Now(id).Status, S.GroundDrives, Now(id).FlightPhase));
        var ended = RideSeats.End(id);
        Assert.Equal((RideStatus.Ended, RideReason.Voluntary, 1), (ended.Status, ended.Reason, S.Ends));
    }

    // ---- a flying seat ----

    [Fact]
    public void APlayerBoardsAFlyingSeatAndTheModsLandingWorksOnIt()
    {
        var id = Ride(Seat() with { Flight = new RideFlight(RideFlightMode.Hover, new FlightProfile(6, 4, 20, 24)) });
        Assert.Equal(1, S.Starts);
        S.Phase = FlightPhase.Airborne;
        Step();
        Assert.Equal((RideStatus.Active, FlightPhase.Airborne), (Now(id).Status, Now(id).FlightPhase));

        Assert.True(RideSeats.Land(id).Ok);
        Step(2);
        Assert.Equal((RideStatus.Active, FlightPhase.Landing), (Now(id).Status, Now(id).FlightPhase));
        S.Phase = FlightPhase.Grounded;
        var ground = S.GroundDrives;
        Step(2);
        Assert.Equal((RideStatus.Active, ground), (Now(id).Status, S.GroundDrives));
        S.Jump = true;  // a held Jump takes a flying seat off again
        Step();
        Assert.Equal((RideStatus.Active, 2), (Now(id).Status, S.Starts));
    }

    // ---- readings, rows, strangers and late calls ----

    [Fact]
    public void TheRideReadsItsFlightAndTakesOffFromTheGround()
    {
        var id = Ride();
        var reading = RideSeats.ReadFlight(id);
        Assert.Equal((FlightPhase.Grounded, (FlightResult?)FlightResult.NotStarted, (FlightResult?)FlightResult.Accepted),
            (reading.Phase, reading.Result, reading.TakeOff));
    }

    [Fact]
    public void ARideTakesOffWithABodyAndReadsWhatItHit()
    {
        var id = Ride();
        Assert.Null(RideSeats.ReadFlight(id).Contact);
        var body = new FlightBody(new(0, 1.5f, 0), new(0, 2.5f, 0), 0.5f);
        Assert.Equal(FlightResult.Accepted, RideSeats.TakeOff(id, new FlightTakeOff { Body = body }).Result);
        Assert.Equal(CreatureControlNative.TakeOffHasBody, S.TakeOff.Flags);
        Assert.Equal((body.From, body.To, body.Radius), (S.TakeOff.Body.From, S.TakeOff.Body.To, S.TakeOff.Body.Radius));
        S.Contact = new() { Step = 7, Kind = 2, Normal = new(0, 0, -1), Before = new(0, 0, 30) };
        var hit = RideSeats.ReadFlight(id).Contact!.Value;
        Assert.Equal((7ul, FlightContactKind.Building, 30f), (hit.Step, hit.Kind, hit.ImpactSpeed));
    }

    // A creature nobody can take now: the answer keeps the refusal's own reason, and kiln.log has its words once.
    [Theory]
    [InlineData(ControlResultCode.Busy, "Busy: the body has a Ridden lease already", RideReason.AuthorityLost)]
    [InlineData(ControlResultCode.BodyGone, "BodyGone: the body is not bound under this key (gone, or stale)", RideReason.Stale)]
    [InlineData(ControlResultCode.WorldEnded, "WorldEnded: the server world stopped", RideReason.Stale)]
    [InlineData(ControlResultCode.CapabilityOff, "CapabilityOff: the role is not served", RideReason.Unavailable)]
    [InlineData(ControlResultCode.OwnerUnloaded, "OwnerUnloaded: the mod is going", RideReason.OwnerUnloaded)]
    public void ARefusedLeaseKeepsItsOwnReason(ControlResultCode code, string why, RideReason reason)
    {
        S.NoLease = (code, why);
        var refused = RideSeats.Board(Seat(), new EntityId(Rider));
        Assert.Equal((RideStatus.Refused, reason), (refused.Status, refused.Reason));
        Assert.Equal(refused.Reason, RideSeats.Board(Seat(), new EntityId(Rider)).Reason);  // a mod that asks again
        Assert.Single(Backend.Lines, l => l.Contains("kiln rides:", StringComparison.Ordinal) && l.Contains(why, StringComparison.Ordinal));

        S.NoLease = null;
        Ride();
    }

    [Fact]
    public void AReadingSaysWhyThereIsNone()
    {
        var boarding = RideSeats.Board(Seat(), new EntityId(Rider));
        _boarded.Add(boarding.Id);
        S.LeaseWaits = true;
        var early = RideSeats.ReadFlight(boarding.Id);  // the lease isn't the ride's yet: every call says the same
        Assert.Equal((FlightPhase.Grounded, (FlightResult?)FlightResult.NotReady, (FlightResult?)FlightResult.NotReady, LandingRefusal.Pending, 0ul),
            (early.Phase, early.Result, early.TakeOff, early.Landing.Refusal, early.Step));
        Assert.Equal((FlightResult.NotReady, LandingRefusal.Pending),
            (RideSeats.TakeOff(boarding.Id).Result, RideSeats.Land(boarding.Id).Refusal));

        S.LeaseWaits = false;
        Step();
        S.Attachment = AttachmentStatus.Active;
        Step();
        S.Refusal = FlightResult.NoAuthority;  // what the service answers for a rider's lease with playerFlight off
        Backend.Features.Remove(RideSeats.FlightRiddenCapability);
        var off = RideSeats.ReadFlight(boarding.Id);
        Assert.Equal((FlightPhase.Grounded, (FlightResult?)FlightResult.Unavailable, (FlightResult?)FlightResult.Unavailable, LandingRefusal.Unavailable),
            (off.Phase, off.Result, off.TakeOff, off.Landing.Refusal));
    }

    [Fact]
    public void WithoutItsRowNothingFliesOrLands()
    {
        var id = Ride();
        Backend.Features.Remove(RideSeats.FlightRiddenCapability);
        Assert.Equal(FlightResult.Unavailable, RideSeats.TakeOff(id).Result);
        Assert.Equal((FlightResult?)FlightResult.Unavailable, RideSeats.ReadFlight(id).TakeOff);
        Backend.Features.Remove(RideSeats.LandingCapability);
        Assert.Equal(LandingRefusal.Unavailable, RideSeats.Land(id).Refusal);
        Assert.Equal((0, 0), (S.TakeOffs, S.Lands));

        var flying = Seat() with { Flight = new RideFlight(RideFlightMode.Hover, new FlightProfile(6, 4, 20, 24)) };
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.Board(flying, new EntityId(Rider)).Reason);
        Assert.Equal(1, S.Attaches);
    }

    [Fact]
    public void TheGaitDriverOfARideWaitsInTheAirAndGoesOnAfterTheLanding()
    {
        ServeSpawn();
        var id = Ride();
        var previous = TaskBackend.Current;
        using var pool = new GaitPool();
        using var restore = new Restore(() => TaskBackend.Install(previous));
        TaskBackend.Install(pool);
        var source = RideSeats.GaitSource(id);
        var gaits = CreatureGaitDriver.Start(new GaitProfile(1, [(2u, 0.5, 0.3)]), Template, source.Lease, 0, source.IsActive);
        const string air = "The creature is in the air.";
        ulong step = 500;
        void Tick()
        {
            Step();
            HostAccess.Current = Mod;
            var tick = HostAccess.Tick(++step, (uint)step * 2, 2, 0, 40.8);
            Mod.Tick.RaisePre(in tick);
        }

        Tick();
        Tick();
        Assert.NotEqual(air, gaits.Reason);
        Assert.NotNull(gaits.MeasuredSpeed);
        Assert.Equal(2, S.Looks);  // the driver only looks: it also runs on leases of mods that know the older flight only

        Assert.Equal(FlightResult.Accepted, RideSeats.TakeOff(id).Result);
        foreach (var phase in new[] { FlightPhase.TakingOff, FlightPhase.Airborne, FlightPhase.Landing, FlightPhase.Falling })
        {
            S.Phase = phase;
            Tick();
            Assert.Equal((air, (double?)null), (gaits.Reason, gaits.MeasuredSpeed));
        }

        (S.Flight, S.Phase) = (false, FlightPhase.Grounded);
        Tick();
        Tick();
        Assert.NotEqual(air, gaits.Reason);
        Assert.NotNull(gaits.MeasuredSpeed);

        S.EngineFlies = true;  // no flight of Kiln's: the driver goes on, as in 33.26
        Tick();
        Assert.NotEqual(air, gaits.Reason);
        Assert.NotNull(gaits.MeasuredSpeed);
        gaits.Stop();
    }

    [Fact]
    public void ATableWithoutTheFlightEntriesSaysUnavailable()
    {
        var id = Ride();
        var reads = S.Reads;
        _cc->Landing.Flight.Mover.Ground.Base.Header.Size = (uint)sizeof(CreatureControlNative.LandingTable);
        Assert.Equal(FlightResult.Unavailable, RideSeats.TakeOff(id).Result);
        Assert.Equal(LandingRefusal.Unavailable, RideSeats.Land(id).Refusal);
        var reading = RideSeats.ReadFlight(id);
        Assert.Equal((LandingRefusal.Unavailable, (FlightResult?)FlightResult.Unavailable), (reading.Landing.Refusal, reading.TakeOff));
        var ground = S.GroundDrives;
        Step(2);
        Assert.Equal((RideStatus.Active, ground + 2, reads), (Now(id).Status, S.GroundDrives, S.Reads));
    }

    private static string Nos(RideSessionId id) => string.Join("; ",
        Say(RideSeats.TakeOff(id)), Say(RideSeats.TakeOff(id, default)), Say(RideSeats.Land(id)), Say(RideSeats.Land(id, default)),
        Say(RideSeats.ReadFlight(id)), Say(RideSeats.Move(id, Front)), Say(RideSeats.SetDrive(id, RideDrive.Mod)),
        Say(RideSeats.EndAs(id, RideExit.SafeFall)), Say(RideSeats.Move(id, Front, Sec(1))), Say(RideSeats.SetSlot(id, null)),
        Say(RideSeats.SetFlightLead(id, new FlightLead())), $"{RideSeats.FlightLeadOf(id)}");

    private static string Say(FlightState s) => $"{s.Phase} {s.Result}";
    private static string Say(LandingCheck c) => $"{c.Refusal} {c.Ok}";
    private static string Say(FlightReading r) => $"{r.Phase} {r.Result} {r.TakeOff} {r.Landing.Refusal}";
    private static string Say(RideMove m) => $"{m.Status} {m.Reason}";
    private static string Say(RideSnapshot s) => $"{s.Status} {s.Reason}";

    private static string Native() =>
        $"{S.TakeOffs} {S.Lands} {S.Cancels} {S.Reads} {S.Updates} {S.EndAs.Count} {S.Ends} {S.Releases} {S.ForceEnds}";

    private const string Stranger =
        "LostAuthority NoAuthority; LostAuthority NoAuthority; NoAuthority False; NoAuthority False; " +
        "LostAuthority NoAuthority NoAuthority NoAuthority; Refused Stale; Refused Stale; Refused Stale; Refused Stale; Refused Stale; " +
        "Refused Stale; ";

    [Fact]
    public void AnotherModsRideAndAnUnknownOneAnswerNoAndChangeNothing()
    {
        var id = Ride();
        var before = Native();
        Assert.Equal(Stranger, Nos(id with { Sequence = id.Sequence + 1 }));
        HostAccess.Current = HostAccess.CreateContext(new ModInfo("other", "Other", "1.0.0", "."), 78, ".");
        Assert.Equal(Stranger, Nos(id));
        Assert.Equal(before, Native());
        HostAccess.Current = Mod;
        Assert.Equal((RideStatus.Active, RideDrive.Seat), (Now(id).Status, Now(id).Drive));
    }

    [Fact]
    public void ALateCallOfEachNewMemberDoesNothingAndAnswersNo()
    {
        var id = Ride();
        var old = HostAccess.CreateContext(new ModInfo("late", "Late", "1.0.0", "."), 79, ".");
        var answers = new List<string>();
        LateCalls.LateCall(old, () => answers.Add(Nos(id)), Native, LateCallShapes.NullUnderFlow);
        LateCalls.LateCall(old, () => Assert.Null(RideSeats.SlotPlace(default, "Generic00")), Native, LateCallShapes.NullUnderFlow);
        Assert.Equal(
            "LostAuthority NoAuthority; LostAuthority NoAuthority; NoAuthority False; NoAuthority False; " +
            "LostAuthority NoAuthority NoAuthority NoAuthority; Refused OwnerUnloaded; Refused OwnerUnloaded; Refused OwnerUnloaded; " +
            "Refused OwnerUnloaded; Refused OwnerUnloaded; Refused OwnerUnloaded; ",
            Assert.Single(answers));

        // The unloading instance's own call keeps the refusal every ride call has always had.
        foreach (var call in new Action[]
                 {
                     () => RideSeats.TakeOff(id), () => RideSeats.TakeOff(id, default), () => RideSeats.Land(id),
                     () => RideSeats.Land(id, default), () => RideSeats.ReadFlight(id), () => RideSeats.Move(id, Front),
                     () => RideSeats.SetDrive(id, RideDrive.Mod), () => RideSeats.EndAs(id, RideExit.LetGo),
                     () => RideSeats.Move(id, Front, Sec(1)), () => RideSeats.SetSlot(id, null),
                     () => RideSeats.SetFlightLead(id, new FlightLead()),
                     () => RideSeats.SlotPlace(default, "Generic00"),
                 })
            LateCalls.LateCall(old, call, Native, LateCallShapes.OnTick,
                e => e is InvalidOperationException && e.Message == "Seat sessions require a live Kiln mod.");
    }

    [Fact]
    public void AnEmptyAnswerNeverSaysYes()
    {
        Assert.False(default(LandingCheck).Ok);
        Assert.False(default(LandingCheck).WaterChecked);
        Assert.Equal(RideMoveStatus.Refused, default(RideMove).Status);
        Assert.Null(default(FlightReading).Result);
        Assert.Null(default(FlightReading).TakeOff);
        Assert.Equal(LandingRefusal.Pending, default(FlightReading).Landing.Refusal);
    }
}
