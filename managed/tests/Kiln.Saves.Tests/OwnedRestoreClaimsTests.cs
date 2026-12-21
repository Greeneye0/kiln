// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln;

public sealed class OwnedRestoreClaimsTests
{
    private static readonly OwnedRestoreKey Key = new(InstanceHarness.Hero, Guid.NewGuid());
    private static readonly EntityRef First = new(new EntityId(4001), 1);
    private static readonly EntityRef Second = new(new EntityId(4002), 2);
    private static readonly EntityRef Player = new(new EntityId(1), 8);

    private sealed class World : IOwnedRestoreWorld
    {
        public ulong ServerSession { get; set; } = 1;
        public OwnedRestoreDemand? Demand = new(1, 5, 2, 1, 1, Player);
        public bool Transient, Placement, Pet, Unreadable, PublishUnreadable, Publish = true, CanRetire = true;
        public readonly Dictionary<EntityRef, OwnedRestoreClaim> Bodies = [];
        public readonly List<EntityRef> Retired = [];
        public Action? DuringPlacement, DuringRetirement;

        public OwnedRestoreDemand? Current(OwnedRestoreKey key) => key == Key ? Demand : null;
        public bool CanSpawnTransient(OwnedRestoreClaim claim) => Transient;
        public bool HasFullPlacement(OwnedRestoreClaim claim)
        {
            DuringPlacement?.Invoke();
            return Placement;
        }
        public OwnedRestoreBodyEvidence Observe(OwnedRestoreClaim claim, EntityRef body)
        {
            if (Unreadable) return OwnedRestoreBodyEvidence.Unknown;
            if (Pet) return OwnedRestoreBodyEvidence.Pet;
            if (!Bodies.TryGetValue(body, out var origin)) return OwnedRestoreBodyEvidence.Gone;
            return ReferenceEquals(claim, origin) ? OwnedRestoreBodyEvidence.SpawnedByClaim : OwnedRestoreBodyEvidence.Unknown;
        }
        public OwnedRestorePublication Publication(OwnedRestoreClaim claim, EntityRef body) =>
            PublishUnreadable ? OwnedRestorePublication.Unknown : Publish ? OwnedRestorePublication.Ready : OwnedRestorePublication.Refused;
        public bool TryRetire(OwnedRestoreClaim claim, EntityRef body)
        {
            Retired.Add(body);
            var gone = CanRetire && Bodies.Remove(body);
            DuringRetirement?.Invoke();
            return gone;
        }
    }

    [Fact]
    public void The_transient_profile_cannot_admit_creation_without_a_qualified_incarnation()
    {
        Assert.Equal(OwnedSpawnQualification.Transient,
            OwnedEntityEngine.QualificationForProfile("enshrouded-server-27054986\0"u8));
        Assert.Equal(OwnedSpawnQualification.Transient,
            OwnedEntityEngine.QualificationForProfile("enshrouded-server-27235125\0"u8));
        Assert.Equal(OwnedSpawnQualification.Transient,
            OwnedEntityEngine.QualificationForProfile("enshrouded-server-27410843\0"u8));
        Assert.Equal(OwnedSpawnQualification.None,
            OwnedEntityEngine.QualificationForProfile("enshrouded-server-27054986-other\0"u8));
        Assert.Equal(OwnedSpawnQualification.None,
            OwnedEntityEngine.QualificationForProfile("enshrouded-server-27235125-other\0"u8));
        Assert.Equal(OwnedSpawnQualification.None,
            OwnedEntityEngine.QualificationForProfile("enshrouded-server-27410843-other\0"u8));
        Assert.Equal(OwnedSpawnQualification.None,
            OwnedEntityEngine.QualificationForProfile("enshrouded-server-27410843"u8));
        // Hosted and local worlds (the game client) since 0.2.0-dev.33.20.
        Assert.Equal(OwnedSpawnQualification.Transient,
            OwnedEntityEngine.QualificationForProfile("enshrouded-client-27234833\0"u8));
        Assert.Equal(OwnedSpawnQualification.Transient,
            OwnedEntityEngine.QualificationForProfile("enshrouded-client-27410447\0"u8));
        Assert.Equal(OwnedSpawnQualification.None,
            OwnedEntityEngine.QualificationForProfile("enshrouded-client-27410447-other\0"u8));
        Assert.Equal(OwnedSpawnQualification.None,
            OwnedEntityEngine.QualificationForProfile("enshrouded-client-27410447"u8));
        Assert.Equal(OwnedSpawnQualification.None,
            OwnedEntityEngine.QualificationForProfile("enshrouded-client-27063612\0"u8));
        Assert.Equal(OwnedSpawnQualification.None,
            OwnedEntityEngine.QualificationForProfile("enshrouded-server-99999999\0"u8));
    }

    [Fact]
    public void The_lifetime_ledger_row_adds_the_incarnation_only_on_the_transient_profile()
    {
        Assert.Equal(OwnedSpawnQualification.Transient | OwnedSpawnQualification.Incarnation,
            OwnedEntityEngine.QualificationForProfile("enshrouded-server-27054986\0"u8, incarnations: true));
        Assert.Equal(OwnedSpawnQualification.Transient | OwnedSpawnQualification.Incarnation,
            OwnedEntityEngine.QualificationForProfile("enshrouded-server-27235125\0"u8, incarnations: true));
        Assert.Equal(OwnedSpawnQualification.Transient | OwnedSpawnQualification.Incarnation,
            OwnedEntityEngine.QualificationForProfile("enshrouded-server-27410843\0"u8, incarnations: true));
        Assert.Equal(OwnedSpawnQualification.None,
            OwnedEntityEngine.QualificationForProfile("enshrouded-server-27054986-other\0"u8, incarnations: true));
        Assert.Equal(OwnedSpawnQualification.None,
            OwnedEntityEngine.QualificationForProfile("enshrouded-server-27235125-other\0"u8, incarnations: true));
        Assert.Equal(OwnedSpawnQualification.None,
            OwnedEntityEngine.QualificationForProfile("enshrouded-server-27410843-other\0"u8, incarnations: true));
        Assert.Equal(OwnedSpawnQualification.None,
            OwnedEntityEngine.QualificationForProfile("enshrouded-server-99999999\0"u8, incarnations: true));
        Assert.Equal(OwnedSpawnQualification.None,
            OwnedEntityEngine.QualificationForProfile("enshrouded-client-27063612\0"u8, incarnations: true));
        Assert.Equal(OwnedSpawnQualification.Transient | OwnedSpawnQualification.Incarnation,
            OwnedEntityEngine.QualificationForProfile("enshrouded-client-27234833\0"u8, incarnations: true));
        Assert.Equal(OwnedSpawnQualification.Transient | OwnedSpawnQualification.Incarnation,
            OwnedEntityEngine.QualificationForProfile("enshrouded-client-27410447\0"u8, incarnations: true));
        Assert.Equal(OwnedSpawnQualification.Transient,
            OwnedEntityEngine.QualificationForProfile("enshrouded-client-27410447\0"u8, incarnations: false));
        Assert.Equal("world.entity_incarnation", OwnedEntityEngine.EntityIncarnation);
    }

    [Fact]
    public void New_body_requires_a_current_definition_full_placement_and_verified_transient_spawning()
    {
        var world = new World();
        var claims = new OwnedRestoreClaims(world);
        Assert.Null(claims.Begin(Key));
        world.Transient = true;
        Assert.Null(claims.Begin(Key));
        world.Placement = true;
        world.Demand = world.Demand!.Value with { Definition = 0 };
        Assert.Null(claims.Begin(Key));
        world.Demand = world.Demand!.Value with { Definition = 1 };
        Assert.NotNull(claims.Begin(Key));
        Assert.Null(claims.Begin(Key));
    }

    [Fact]
    public void Reentrant_restore_while_qualifying_placement_cannot_start_a_second_claim()
    {
        var world = new World { Transient = true, Placement = true };
        var claims = new OwnedRestoreClaims(world);
        world.DuringPlacement = () => Assert.Null(claims.Begin(Key));
        Assert.NotNull(claims.Begin(Key));
    }

    [Fact]
    public void A_prior_success_can_be_read_back_only_with_proven_current_body_and_authority()
    {
        var world = new World { Transient = true, Placement = true };
        var claims = new OwnedRestoreClaims(world);
        var claim = claims.Begin(Key)!;
        world.Bodies.Add(First, claim);
        Assert.True(claims.Complete(claim, First));
        Assert.True(claims.Complete(claim, First));
        Assert.Equal(First, claims.Live(Key));
        Assert.Null(claims.Begin(Key));
        world.ServerSession = 0;
        Assert.True(claims.Live(Key).IsNone);
        world.ServerSession = 1;

        world.Bodies.Remove(First); // the engine retired it
        Assert.True(claims.Live(Key).IsNone);
        Assert.NotNull(claims.Begin(Key));
    }

    [Fact]
    public void A_failed_publication_must_retire_the_first_body_before_retry()
    {
        var world = new World { Transient = true, Placement = true, Publish = false, CanRetire = false };
        var claims = new OwnedRestoreClaims(world);
        var first = claims.Begin(Key)!;
        world.Bodies.Add(First, first);
        Assert.False(claims.Complete(first, First));
        Assert.True(claims.Live(Key).IsNone);
        Assert.Null(claims.Begin(Key));
        Assert.Contains(First, world.Retired);

        world.CanRetire = true;
        world.Publish = true;
        claims.Reconcile(Key);
        var second = claims.Begin(Key)!;
        Assert.NotSame(first, second);
        world.Bodies.Add(Second, second);
        Assert.True(claims.Complete(second, Second));
        Assert.False(claims.Complete(first, First));
        Assert.Equal(Second, claims.Live(Key));
    }

    [Fact]
    public void A_retirement_callback_cannot_admit_another_attempt_before_retirement_returns()
    {
        var world = new World { Transient = true, Placement = true, Publish = false };
        var claims = new OwnedRestoreClaims(world);
        var first = claims.Begin(Key)!;
        world.Bodies.Add(First, first);
        world.DuringRetirement = () => Assert.Null(claims.Begin(Key));
        Assert.False(claims.Complete(first, First));
        Assert.Equal([First], world.Retired);
        Assert.NotNull(claims.Begin(Key));
    }

    [Fact]
    public void An_archetype_change_refreshes_the_same_body_but_a_reused_id_never_qualifies()
    {
        static ConcurrentEntity Entity(uint generation, ulong layout, ulong session = 6) => new(new EcsObjectRefNative
        {
            Size = 40, Entity = 4001, Generation = generation, WorldKind = (uint)WorldKind.Server,
            Session = session, LayoutStamp = layout, ReloadEpoch = 1,
        });

        var original = Entity(17, 21);
        var moved = Entity(17, 28);
        Assert.NotEqual(original, moved);
        Assert.Equal(OwnedRestoreBodyEvidence.SpawnedByClaim,
            OwnedEntityRuntime.RefreshBodyWitness(ref original, new(ReadStatus.Ok, moved)));
        Assert.Equal(moved, original);
        Assert.Equal(OwnedRestoreBodyEvidence.Gone,
            OwnedEntityRuntime.RefreshBodyWitness(ref original, new(ReadStatus.Ok, Entity(18, 28))));
        Assert.Equal(OwnedRestoreBodyEvidence.Unknown,
            OwnedEntityRuntime.RefreshBodyWitness(ref original, new(ReadStatus.Ok, Entity(17, 28, session: 7))));
        Assert.Equal(OwnedRestoreBodyEvidence.Unknown,
            OwnedEntityRuntime.RefreshBodyWitness(ref original, new(ReadStatus.Unreadable, default)));
        Assert.Equal(moved, original);
    }

    [Fact]
    public void A_body_with_no_initial_native_stamp_can_only_be_released_after_checked_absence()
    {
        ConcurrentEntity original = default;
        var occupied = new ConcurrentEntity(new EcsObjectRefNative
        {
            Size = 40, Entity = 4001, Generation = 17, WorldKind = (uint)WorldKind.Server,
            Session = 6, LayoutStamp = 21, ReloadEpoch = 1,
        });
        Assert.Equal(OwnedRestoreBodyEvidence.Unknown,
            OwnedEntityRuntime.RefreshBodyWitness(ref original, new(ReadStatus.Ok, occupied)));
        Assert.Equal(OwnedRestoreBodyEvidence.Unknown,
            OwnedEntityRuntime.RefreshBodyWitness(ref original, new(ReadStatus.Busy, default)));
        Assert.Equal(OwnedRestoreBodyEvidence.Gone,
            OwnedEntityRuntime.RefreshBodyWitness(ref original, new(ReadStatus.Absent, default)));
        Assert.True(original.IsNone);
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("dismissed")]
    [InlineData("new revision")]
    [InlineData("different login")]
    [InlineData("save reload")]
    [InlineData("binding changed")]
    public void A_pending_body_cannot_publish_after_its_claim_changes(string change)
    {
        var world = new World { Transient = true, Placement = true };
        var claims = new OwnedRestoreClaims(world);
        var claim = claims.Begin(Key)!;
        var demand = world.Demand!.Value;
        world.Demand = change switch
        {
            "deleted" or "dismissed" => null,
            "new revision" => demand with { RecordRevision = 2 },
            "different login" => demand with { OwnerVisit = Player with { Serial = 10 } },
            "save reload" => demand with { SaveSession = 6 },
            _ => demand with { Binding = 3 },
        };
        world.Bodies.Add(First, claim);
        Assert.False(claims.Complete(claim, First));
        Assert.Equal([First], world.Retired);
        Assert.True(claims.Live(Key).IsNone);
    }

    [Fact]
    public void An_attempt_cannot_publish_or_retire_a_pet_body()
    {
        var world = new World { Transient = true, Placement = true, Pet = true };
        var claims = new OwnedRestoreClaims(world);
        var claim = claims.Begin(Key)!;
        world.Bodies.Add(First, claim); // even a conflicting adapter witness cannot take authority away from Pets
        Assert.False(claims.Complete(claim, First));
        Assert.True(claims.Live(Key).IsNone);
        Assert.Empty(world.Retired);
        Assert.Null(claims.Begin(Key));
    }

    [Fact]
    public void Unreadable_body_holds_the_claim_and_is_never_published_or_destroyed()
    {
        var world = new World { Transient = true, Placement = true, Unreadable = true };
        var claims = new OwnedRestoreClaims(world);
        var claim = claims.Begin(Key)!;
        world.Bodies.Add(First, claim);
        Assert.False(claims.Complete(claim, First));
        Assert.True(claims.Live(Key).IsNone);
        Assert.Null(claims.Begin(Key));
        Assert.Empty(world.Retired);

        world.Unreadable = false;
        claims.Reconcile(Key);
        Assert.Equal([First], world.Retired);
        Assert.NotNull(claims.Begin(Key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_transiently_unreadable_published_body_resumes_the_same_binding_on_recovery(bool tagOnly)
    {
        var world = new World { Transient = true, Placement = true };
        var claims = new OwnedRestoreClaims(world);
        var claim = claims.Begin(Key)!;
        world.Bodies.Add(First, claim);
        Assert.True(claims.Complete(claim, First));

        world.Unreadable = !tagOnly;
        world.PublishUnreadable = tagOnly;
        Assert.True(claims.Live(Key).IsNone);
        Assert.Empty(world.Retired);

        world.Unreadable = world.PublishUnreadable = false;
        Assert.Equal(First, claims.Live(Key));
        Assert.Empty(world.Retired);
    }

    [Fact]
    public void A_confirmed_no_body_result_releases_its_exact_claim()
    {
        var world = new World { Transient = true, Placement = true };
        var claims = new OwnedRestoreClaims(world);
        var claim = claims.Begin(Key)!;
        claims.NoBody(claim);
        var next = claims.Begin(Key)!;
        Assert.NotSame(claim, next);
        claims.NoBody(claim);
        Assert.Null(claims.Begin(Key));
    }

    [Fact]
    public void A_previous_world_completion_cannot_touch_the_new_world()
    {
        var world = new World { Transient = true, Placement = true };
        var claims = new OwnedRestoreClaims(world);
        var first = claims.Begin(Key)!;
        world.ServerSession = 2;
        world.Demand = world.Demand!.Value with { ServerSession = 2, SaveSession = 7 };
        var second = claims.Begin(Key)!;
        world.Bodies.Add(First, second); // the engine reused the id and serial in another world
        Assert.False(claims.Complete(first, First));
        Assert.Empty(world.Retired);
        Assert.True(claims.Complete(second, First));
    }
}
