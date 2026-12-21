// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Connects owned claims to the server tick and game services. Definitions are registered by mod load, and
/// the save pump reconciles only claims which have been requested.</summary>
internal static class OwnedEntityRuntime
{
    private sealed record Definition(OwnedEntityBodyDefinition Spec, ModContext Mod, string Namespace, ulong Generation);
    private sealed record Witness(OwnedRestoreClaim Claim, EntityRef Body, ulong NativeSession, ConcurrentEntity? Native);

    private static readonly Dictionary<string, Definition> Definitions = new(StringComparer.Ordinal);
    private static readonly Dictionary<OwnedRestoreKey, OwnedRecordStore.ActiveRecord> Active = [];
    private static List<OwnedRestoreKey>? _tickKeys = [];
    private static readonly Dictionary<EntityId, Witness> Bodies = [];
    private static readonly GameWorld World = new();
    private static readonly OwnedRestoreClaims Claims = new(World);
    private static ulong _nextDefinition, _bodyWorld, _owner;
    internal static Func<EntityId, bool>? PetBody { get; set; }
    internal static Func<Guid, bool>? AuthoredCreature { get; set; }

    internal static void Define(ModContext mod, OwnedEntityBodyDefinition definition)
    {
        var scope = mod.Info.Id.ToLowerInvariant();
        ArgumentNullException.ThrowIfNull(definition.Template);
        if (!OwnedRecordStore.ValidDefinition(definition.Id) || !OwnedRecordStore.InNamespace(definition.Id, scope) ||
            definition.Template.Id == Guid.Empty || definition.PayloadVersion == 0 ||
            !(definition.HalfWidth is >= 0.05 and <= 8) || !(definition.HalfDepth is >= 0.05 and <= 8) ||
            !(definition.Height is >= 0.05 and <= 16))
            throw new ArgumentException("the owned body needs the mod's own definition ID, a template, a payload version and valid bounds", nameof(definition));
        if (Definitions.ContainsKey(definition.Id))
            throw new ArgumentException($"owned body '{definition.Id}' is already registered", nameof(definition));
        if (ModContext.LateCall("OwnedEntityRecords.DefineBody", mod)) return;  // the retired instance, after the checks (R6, rule (b))
        var entry = new Definition(definition, mod, scope, ++_nextDefinition);
        Definitions.Add(definition.Id, entry);
        void Forget()
        {
            if (Definitions.GetValueOrDefault(definition.Id) == entry)
                Definitions.Remove(definition.Id);
            foreach (var key in Active.Where(kv => kv.Value.Definition == definition.Id).Select(kv => kv.Key).ToArray())
                Claims.Reconcile(key);
        }
        if (!mod.TryOnRetiring(Forget)) Forget();  // gone meanwhile: the definition goes at once
    }

    // OwnedEntityRecords.Body and Bodies (since 1.0, tick thread): the calling mod's own definitions, as given.
    internal static OwnedEntityBodyDefinition? BodyOf(ModContext mod, string id) =>
        Definitions.TryGetValue(id, out var def) && ReferenceEquals(def.Mod, mod) ? def.Spec : null;

    internal static IReadOnlyList<OwnedEntityBodyDefinition> BodiesOf(ModContext mod) =>
        Definitions.Values.Where(d => ReferenceEquals(d.Mod, mod)).Select(d => d.Spec).OrderBy(d => d.Id, StringComparer.Ordinal).ToArray();

    internal static OwnedEntityRestoreResult Restore(OwnedEntityRecord record, WorldPosition feet)
    {
        if (!Definitions.TryGetValue(record.Definition, out var def) || !def.Mod.Alive ||
            def.Spec.PayloadVersion != record.PayloadVersion)
            return new(EntityRef.None, "OwnedDefinitionUnavailable");
        var qualification = OwnedEntityEngine.Qualification();
        if (World.ServerSession == 0 || (qualification & OwnedSpawnQualification.Transient) == 0)
            return new(EntityRef.None, "OwnedTransientSpawnUnavailable");
        if ((qualification & OwnedSpawnQualification.Incarnation) == 0)
            return new(EntityRef.None, "OwnedLifetimeUnverified");
        if (_owner == 0 && (_owner = Backend.Current.OwnerCreate("kiln.owned_entities")) == 0)
            return new(EntityRef.None, "OwnedTransientSpawnUnavailable");

        SyncWorld();
        var key = new OwnedRestoreKey(record.Owner, record.Id);
        if (!Active.TryGetValue(key, out var active) || active.Definition != record.Definition)
            Active[key] = new(key, record.Definition);
        var old = Claims.Live(key);
        if (!old.IsNone) return new(old, null);

        feet = Spawn.OwnedTransientPosition(feet);
        var restore = new PlacementAttempt(new(feet, def.Spec.HalfWidth, def.Spec.HalfDepth, def.Spec.Height));
        var prior = World.Placement;
        OwnedRestoreClaim? claim;
        World.Placement = restore;
        try { claim = Claims.Begin(key); }
        finally { World.Placement = prior; }
        if (claim is null)
        {
            if (!Claims.Holds(key)) Active.Remove(key);
            return new(EntityRef.None, restore.Refusal ?? "OwnedRestorePending");
        }

        var nativeSession = WorldConcurrent.ServerSessionForService();
        if (nativeSession == 0)
        {
            Claims.NoBody(claim);
            return new(EntityRef.None, "OwnedTransientSpawnUnavailable");
        }

        SpawnResult made;
        try { made = Spawn.TrySpawnOwnedTransient(def.Spec.Template.Id, feet); }
        catch (Exception error) when (error is ArgumentException or KilnUnavailableException)
        {
            // The spawn wrapper throws these only before creation or after a checked native refusal before creation.
            Claims.NoBody(claim);
            return new(EntityRef.None, "OwnedSpawnRefused");
        }
        if (!made.Ok)
        {
            // An internal engine fault can leave the outcome unknown. Keep its claim in that case.
            if (made.Code is 1 or 2 or 3 or 4) Claims.NoBody(claim);
            return new(EntityRef.None, made.Reason ?? "OwnedSpawnRefused");
        }
        if (!made.Entity.IsNone && !made.Entity.Id.IsPlayer)
        {
            var native = WorldConcurrent.OpenForService(_owner, made.Entity.Id, expectedSession: nativeSession);
            Bodies[made.Entity.Id] = new Witness(claim, made.Entity, nativeSession, native.IsOk ? native.Value : null);
        }
        if (!Claims.Complete(claim, made.Entity)) return new(EntityRef.None, "OwnedBodyUnpublished");

        Spawn.PublishOwnedSpawn(made.Entity, def.Spec.Template.Id, feet);
        var live = Claims.Live(key);
        return live.IsNone ? new(EntityRef.None, "OwnedBodyChanged") : new(live, null);
    }

    internal static void Tick()
    {
        if (Active.Count == 0 || World.ServerSession == 0) return;
        if (!SyncWorld()) ReconcileActive();
    }

    internal static bool IsOwnedBody(EntityId entity) =>
        World.ServerSession != 0 && Bodies.TryGetValue(entity, out var witness) &&
        witness.Claim.Demand.ServerSession == World.ServerSession &&
        World.Observe(witness.Claim, witness.Body) != OwnedRestoreBodyEvidence.Gone;

    // ECS archetype moves can invalidate the layout stamp without replacing the entity.
    internal static OwnedRestoreBodyEvidence RefreshBodyWitness(ref ConcurrentEntity original,
        ConcurrentRead<ConcurrentEntity> read)
    {
        if (read.Status == ReadStatus.Absent) return OwnedRestoreBodyEvidence.Gone;
        if (!read.IsOk || original.IsNone || read.Value.IsNone || read.Value.Session != original.Session ||
            read.Value.World != original.World || read.Value.Id != original.Id) return OwnedRestoreBodyEvidence.Unknown;
        if (read.Value.Generation != original.Generation) return OwnedRestoreBodyEvidence.Gone;
        original = read.Value;
        return OwnedRestoreBodyEvidence.SpawnedByClaim;
    }

    // True when the server world changed and the active records were reconciled against it.
    private static bool SyncWorld()
    {
        var session = World.ServerSession;
        if (session == _bodyWorld) return false;
        Bodies.Clear();
        _bodyWorld = session;
        ReconcileActive();
        return true;
    }

    // Runs every server step while bodies are active. It walks a copy of the keys, because a reconcile can retire a
    // body and change Active. Reuse the key list between steps (a nested walk gets its own).
    private static void ReconcileActive()
    {
        var keys = _tickKeys ?? [];
        _tickKeys = null;
        try
        {
            keys.AddRange(Active.Keys);
            foreach (var key in keys)
            {
                Claims.Reconcile(key);
                if (!Claims.Holds(key)) Active.Remove(key);
            }
        }
        finally
        {
            keys.Clear();
            _tickKeys = keys;
        }
    }

    private sealed class PlacementAttempt(BodyPlacementRequest request)
    {
        internal readonly BodyPlacementRequest Request = request;
        internal string? Refusal;
    }

    private sealed class GameWorld : IOwnedRestoreWorld
    {
        internal PlacementAttempt? Placement;

        public ulong ServerSession => Lifecycle.IsServerRunning ? (ulong)Lifecycle.ServerSession : 0;

        public OwnedRestoreDemand? Current(OwnedRestoreKey key)
        {
            var store = SavesRuntime.Store;
            if (ServerSession == 0 || !SavesRuntime.WorldDataReady || store.OwnedRecords.Unmatched ||
                !Active.TryGetValue(key, out var active) || !Definitions.TryGetValue(active.Definition, out var def) || !def.Mod.Alive ||
                active.Current(store, def.Namespace) is not { DesiredPresence: true } record ||
                record.PayloadVersion != def.Spec.PayloadVersion) return null;
            try
            {
                foreach (var player in Players.All)
                {
                    if (CharacterData.KeyOf(player.Entity) != key.Owner) continue;
                    var visit = EntityRef.Of(player.Entity);
                    if (visit.HasSerial)
                        return new OwnedRestoreDemand(ServerSession, store.Session, Capabilities.CurrentBinding.Epoch,
                            record.Revision, def.Generation, visit);
                    break;
                }
            }
            catch (KilnUnavailableException) { }
            return null;
        }

        public bool CanSpawnTransient(OwnedRestoreClaim claim)
        {
            if (Placement is not { } attempt) return false;
            if (!Spawn.Available || !Spawn.WorldRunning || !WorldConcurrent.IsAvailable ||
                Capabilities.Get("spawn.destroy").State != CapabilityState.Available ||
                !Active.TryGetValue(claim.Key, out var active) || !Definitions.TryGetValue(active.Definition, out var def))
            {
                attempt.Refusal = "OwnedTransientSpawnUnavailable";
                return false;
            }
            var templateId = def.Spec.Template.Id;
            if (Spawn.Template(templateId) is { LoadedByGame: true, Expires: false } template &&
                (template.Kind is TemplateKind.Prop or TemplateKind.Creature ||
                 template is { Kind: TemplateKind.Other, Shipped: false } && AuthoredCreature?.Invoke(templateId) == true))
                return true;
            attempt.Refusal = "OwnedTemplateUnavailable";
            return false;
        }

        public bool HasFullPlacement(OwnedRestoreClaim claim)
        {
            if (Placement is not { } attempt) return false;
            var answer = Queries.CheckBodyPlacement(attempt.Request);
            var admission = OwnedPlacementPolicy.Admission(answer);
            if (admission == OwnedPlacementAdmission.Refused)
            {
                attempt.Refusal = answer.Reason ?? "OwnedPlacementUnqualified";
                return false;
            }
            if (admission == OwnedPlacementAdmission.RegisteredColliders)
                SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: owned body {claim.Key.Id} at {attempt.Request.Origin}: " +
                    "registered-collider clearance, not full clearance (shape registration is unqualified on this build)");
            return true;
        }

        public OwnedRestoreBodyEvidence Observe(OwnedRestoreClaim claim, EntityRef body)
        {
            if (claim.Demand.ServerSession != ServerSession || !Bodies.TryGetValue(body.Id, out var stamp) || stamp.Body != body ||
                !ReferenceEquals(claim, stamp.Claim)) return OwnedRestoreBodyEvidence.Unknown;
            var original = stamp.Native.GetValueOrDefault();
            if (original.IsNone || WorldConcurrent.ValidateForService(_owner, original) != ReadStatus.Ok)
            {
                var evidence = RefreshBodyWitness(ref original,
                    WorldConcurrent.OpenForService(_owner, body.Id, expectedSession: stamp.NativeSession));
                if (evidence == OwnedRestoreBodyEvidence.Gone) Bodies.Remove(body.Id);
                if (evidence != OwnedRestoreBodyEvidence.SpawnedByClaim) return evidence;
                Bodies[body.Id] = stamp with { Native = original };
            }
            return PetBody?.Invoke(body.Id) == true
                ? OwnedRestoreBodyEvidence.Pet : OwnedRestoreBodyEvidence.SpawnedByClaim;
        }

        public OwnedRestorePublication Publication(OwnedRestoreClaim claim, EntityRef body)
        {
            if (!Bodies.TryGetValue(body.Id, out var stamp) || stamp.Body != body || !ReferenceEquals(stamp.Claim, claim) ||
                stamp.Native is not { } original) return OwnedRestorePublication.Unknown;

            return WorldConcurrent.ReadForService<byte>(_owner, original, "DoNotSave").Status switch
            {
                ReadStatus.Ok => OwnedRestorePublication.Ready,
                ReadStatus.Absent or ReadStatus.SizeMismatch => OwnedRestorePublication.Refused,
                _ => OwnedRestorePublication.Unknown,
            };
        }

        public bool TryRetire(OwnedRestoreClaim claim, EntityRef body)
        {
            if (Observe(claim, body) != OwnedRestoreBodyEvidence.SpawnedByClaim) return false;
            try
            {
                if (body.HasSerial) Spawn.DestroyIfAlive(body);
                else Spawn.Destroy(body.Id); // the checked native ECS generation still identifies the body
            }
            catch (Exception error) when (error is SpawnException or KilnUnavailableException)
            {
                return false;
            }
            return Observe(claim, body) == OwnedRestoreBodyEvidence.Gone;
        }
    }
}

internal enum OwnedPlacementAdmission
{
    Refused,
    FullClearance,
    /// <summary>Every check of full clearance passed except shape registration (owner-approved 2026-12-03, for
    /// nonplayer owned restore only).</summary>
    RegisteredColliders,
}

/// <summary>Which placement answers an owned restore accepts. Full clearance, or "registered-collider clearance": the
/// support and headroom rays, the entity-origin check and every touched voxel cell passed, and the engine's overlap
/// found no registered shape in the body box while the touched scene chunks and terrain tiles stayed resident in the
/// same step. The native leg withholds only the registration proof then (ColliderRegistrationUnverified). It does not
/// cover a shape whose entity originates in a scene part that is not loaded, nor one not yet registered in this step
/// (docs/re/collider-registration.md). A positive contact still blocks. The owner approved this on 2026-12-03 for
/// nonplayer owned restore only (<see cref="OwnedEntityRuntime"/>'s placement): never rider, mortal or forced-recovery
/// placement, and never Pets. Kiln.Pets can see this type (InternalsVisibleTo) but must not call it.</summary>
internal static class OwnedPlacementPolicy
{
    private const BodyPlacementCoverage Registered = BodyPlacementCoverage.Sampled | BodyPlacementCoverage.VoxelVolume;

    /// <summary>The admission for one answer of <see cref="Queries.CheckBodyPlacement"/>: its candidate's coverage when
    /// it has one, its partial coverage otherwise.</summary>
    internal static OwnedPlacementAdmission Admission(in BodyPlacementResult answer) =>
        Admission(answer.Status, answer.Candidate?.Coverage ?? answer.Coverage, answer.Reason, answer.Candidate is not null);

    internal static OwnedPlacementAdmission Admission(BodyPlacementStatus status, BodyPlacementCoverage coverage,
        string? reason, bool candidate)
    {
        if (status == BodyPlacementStatus.Candidate)
            return candidate && (coverage & BodyPlacementCoverage.FullClearance) == BodyPlacementCoverage.FullClearance
                ? OwnedPlacementAdmission.FullClearance : OwnedPlacementAdmission.Refused;
        return status == BodyPlacementStatus.Unresolved && !candidate && reason == "ColliderRegistrationUnverified" &&
            coverage == Registered
            ? OwnedPlacementAdmission.RegisteredColliders : OwnedPlacementAdmission.Refused;
    }
}

[Flags]
internal enum OwnedSpawnQualification
{
    None = 0,
    Transient = 1,
    Incarnation = 2,
}

internal static unsafe class OwnedEntityEngine
{
    [StructLayout(LayoutKind.Sequential)]
    private struct IdentityTable
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<Identity*, int> Read;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Identity
    {
        public uint Size, Status, Side, Archive, Timestamp, ImageSize, Sections, Schema;
        public fixed byte Target[32], Sha256[65], Profile[63];
    }

    internal static OwnedSpawnQualification Qualification()
    {
        var table = Services.Get<IdentityTable>("kiln.engine", 1);
        if (table == null || table->Header.Size < (uint)sizeof(IdentityTable) || table->Read == null)
            return OwnedSpawnQualification.None;
        var identity = new Identity { Size = (uint)sizeof(Identity) };
        return table->Read(&identity) == 0 && identity.Status == 1
            ? QualificationForProfile(new ReadOnlySpan<byte>(identity.Profile, 63), Capabilities.Is(EntityIncarnation))
            : OwnedSpawnQualification.None;
    }

    /// <summary>kiln.world's entity lifetime ledger (dev.33): an incarnation per entity from the engine's own birth and
    /// retirement, which kiln.world's entity handles carry as their generation.</summary>
    internal const string EntityIncarnation = "world.entity_incarnation";

    internal static OwnedSpawnQualification QualificationForProfile(ReadOnlySpan<byte> profile, bool incarnations = false) =>
        // These profiles have transient-spawn evidence. Their ECS generation field is the parent ID, not a lifetime stamp,
        // and untracked SpawnTime can be shared by creations in one step: the incarnation comes only from kiln.world's
        // lifetime ledger, available only where its points are qualified on this exact build. The game clients (hosted and
        // local worlds) qualify since 0.2.0-dev.33.20 (owner, 2026-12-19: game tested by the community); before, only the
        // dedicated servers did.
        (profile.StartsWith("enshrouded-server-27054986\0"u8) ||
         profile.StartsWith("enshrouded-server-27235125\0"u8) ||
         profile.StartsWith("enshrouded-server-27410843\0"u8) ||
         profile.StartsWith("enshrouded-client-27234833\0"u8) ||
         profile.StartsWith("enshrouded-client-27410447\0"u8))
            ? OwnedSpawnQualification.Transient | (incarnations ? OwnedSpawnQualification.Incarnation : OwnedSpawnQualification.None)
            : OwnedSpawnQualification.None;
}
