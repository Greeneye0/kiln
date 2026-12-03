// SPDX-License-Identifier: MIT
using System.Reflection;
using Xunit;

namespace Kiln;

/// <summary>Owned restore's placement admission: full clearance, or the labelled registered-collider clearance that
/// differs from it only by the unqualified shape registration (docs/re/collider-registration.md).</summary>
public sealed class OwnedPlacementPolicyTests
{
    private const BodyPlacementCoverage Registered = BodyPlacementCoverage.Sampled | BodyPlacementCoverage.VoxelVolume;

    private static OwnedPlacementAdmission Admit(BodyPlacementStatus status, BodyPlacementCoverage coverage, string? reason,
        bool candidate = false) => OwnedPlacementPolicy.Admission(status, coverage, reason, candidate);

    [Fact]
    public void A_full_clearance_candidate_is_admitted_as_full_clearance() =>
        Assert.Equal(OwnedPlacementAdmission.FullClearance,
            Admit(BodyPlacementStatus.Candidate, BodyPlacementCoverage.FullClearance, null, candidate: true));

    [Fact]
    public void Every_check_but_shape_registration_is_admitted_as_registered_collider_clearance() =>
        Assert.Equal(OwnedPlacementAdmission.RegisteredColliders,
            Admit(BodyPlacementStatus.Unresolved, Registered, "ColliderRegistrationUnverified"));

    [Theory]
    [InlineData(BodyPlacementCoverage.VoxelSupportSamples | BodyPlacementCoverage.VoxelHeadroomSamples | BodyPlacementCoverage.VoxelVolume)]
    [InlineData(BodyPlacementCoverage.Sampled)]
    [InlineData(BodyPlacementCoverage.VoxelSupportSamples | BodyPlacementCoverage.EntityOrigins | BodyPlacementCoverage.VoxelVolume)]
    [InlineData(BodyPlacementCoverage.FullClearance)]
    public void Registration_refusals_without_exactly_the_other_checks_are_refused(BodyPlacementCoverage coverage) =>
        Assert.Equal(OwnedPlacementAdmission.Refused,
            Admit(BodyPlacementStatus.Unresolved, coverage, "ColliderRegistrationUnverified"));

    [Theory]
    [InlineData(BodyPlacementStatus.Unresolved, "ColliderResidencyUnverified")]
    [InlineData(BodyPlacementStatus.Unresolved, "ColliderHitLimit")]
    [InlineData(BodyPlacementStatus.Unresolved, "ColliderQueryUnavailable")]
    [InlineData(BodyPlacementStatus.Unresolved, "WorldChanged")]
    [InlineData(BodyPlacementStatus.Unresolved, null)]
    [InlineData(BodyPlacementStatus.Blocked, "ColliderInBody")]
    [InlineData(BodyPlacementStatus.Blocked, "ColliderRegistrationUnverified")]
    [InlineData(BodyPlacementStatus.PendingBudget, "ColliderRegistrationUnverified")]
    [InlineData(BodyPlacementStatus.Candidate, "ColliderRegistrationUnverified")]
    public void Any_other_answer_with_the_same_coverage_is_refused(BodyPlacementStatus status, string? reason) =>
        Assert.Equal(OwnedPlacementAdmission.Refused, Admit(status, Registered, reason));

    [Fact]
    public void A_candidate_object_on_a_refusal_or_a_candidate_without_full_coverage_is_refused()
    {
        Assert.Equal(OwnedPlacementAdmission.Refused,
            Admit(BodyPlacementStatus.Unresolved, Registered, "ColliderRegistrationUnverified", candidate: true));
        Assert.Equal(OwnedPlacementAdmission.Refused,
            Admit(BodyPlacementStatus.Candidate, Registered, null, candidate: true));
        Assert.Equal(OwnedPlacementAdmission.Refused,
            Admit(BodyPlacementStatus.Candidate, BodyPlacementCoverage.FullClearance, null, candidate: false));
    }

    // The reasons a body placement answer carries (Kiln.Queries' managed and native legs), the restore's own fallback,
    // and near misses of the admitted one.
    private static readonly string?[] Reasons =
    [
        null, "", "Refused", "OwnedPlacementUnqualified", "ColliderRegistrationUnverified", "ColliderResidencyUnverified",
        "ColliderInBody", "ColliderHitLimit", "ColliderQueryUnavailable", "ColliderWorldNotReady", "ColliderVolumeOutOfRange",
        "ColliderQueryFault", "InvalidColliderBuffer", "InvalidColliderCount", "EntityLifetimeUnverified",
        "BodyIdentityUnavailable", "ExclusionIdentityUnavailable", "BudgetExceeded", "FrameBudget", "WorldNotReady",
        "WorldChanged", "StepChanged", "ProgramGuardUnavailable", "InsufficientCoverage", "EntityOriginInBody",
        "OriginScanLimit", "OriginUnreadable", "OriginQueryUnavailable", "EntityRealmUnavailable", "VolumeQueryUnavailable",
        "VolumeRealmUnavailable", "VoxelObstruction", "NoVoxelSupport", "NotLoaded", "InvalidHit", "UnrepresentableBody",
        "VoxelQueryUnavailable", "RealmOrRayUnavailable", "colliderregistrationunverified", "ColliderRegistrationUnverified ",
        "ColliderRegistrationUnverified\0",
    ];

    [Fact]
    public void Exactly_one_answer_besides_a_full_clearance_candidate_is_admitted()
    {
        var statuses = Enum.GetValues<BodyPlacementStatus>().Append((BodyPlacementStatus)(-1)).Append((BodyPlacementStatus)4);
        // the five coverage groups in every combination, and an unknown sixth bit
        var answers = from status in statuses
                      from bits in Enumerable.Range(0, 64)
                      from reason in Reasons
                      from candidate in new[] { false, true }
                      select (Status: status, Coverage: (BodyPlacementCoverage)bits, Reason: reason, Candidate: candidate);
        var registered = new List<(BodyPlacementStatus, BodyPlacementCoverage, string?, bool)>();
        var full = 0;
        foreach (var (status, coverage, reason, candidate) in answers)
        {
            var admission = Admit(status, coverage, reason, candidate);
            if (admission == OwnedPlacementAdmission.RegisteredColliders)
                registered.Add((status, coverage, reason, candidate));
            else if (admission == OwnedPlacementAdmission.FullClearance)
            {
                // unchanged by the registered-collider policy: a full candidate, whatever else the answer carries
                Assert.True(status == BodyPlacementStatus.Candidate && candidate &&
                    (coverage & BodyPlacementCoverage.FullClearance) == BodyPlacementCoverage.FullClearance,
                    $"{status} {coverage} {reason} {candidate}");
                full++;
            }
            else Assert.Equal(OwnedPlacementAdmission.Refused, admission);
        }
        Assert.Equal((BodyPlacementStatus.Unresolved, Registered, (string?)"ColliderRegistrationUnverified", false),
            Assert.Single(registered));
        Assert.Equal(2 * Reasons.Length, full); // a full candidate with and without the unknown bit, with any reason
    }

    // The two answers the dev.33 lab's War Horse restore received at the same site (out/lifetime/lab/anim-1), as
    // Queries.CheckBodyPlacement builds them for a full-clearance request: a collider contact stops before the voxel
    // volume and keeps the sampled coverage; the registration refusal comes after a clear voxel volume.
    [Fact]
    public void The_lab_war_horse_contact_is_refused_and_its_registration_refusal_is_admitted()
    {
        Assert.Equal(OwnedPlacementAdmission.Refused, OwnedPlacementPolicy.Admission(
            Result(BodyPlacementStatus.Blocked, BodyPlacementCoverage.Sampled, "ColliderInBody")));
        Assert.Equal(OwnedPlacementAdmission.RegisteredColliders, OwnedPlacementPolicy.Admission(
            Result(BodyPlacementStatus.Unresolved, Registered, "ColliderRegistrationUnverified")));
    }

    [Fact]
    public void A_query_answer_is_judged_by_its_candidate_s_coverage_and_presence()
    {
        Assert.Equal(OwnedPlacementAdmission.FullClearance, OwnedPlacementPolicy.Admission(Result(BodyPlacementStatus.Candidate,
            BodyPlacementCoverage.FullClearance, null, Candidate(BodyPlacementCoverage.FullClearance))));
        Assert.Equal(OwnedPlacementAdmission.Refused, OwnedPlacementPolicy.Admission(Result(BodyPlacementStatus.Candidate,
            BodyPlacementCoverage.FullClearance, null)));
        Assert.Equal(OwnedPlacementAdmission.Refused, OwnedPlacementPolicy.Admission(Result(BodyPlacementStatus.Candidate,
            BodyPlacementCoverage.FullClearance, null, Candidate(Registered))));
        Assert.Equal(OwnedPlacementAdmission.Refused, OwnedPlacementPolicy.Admission(Result(BodyPlacementStatus.Unresolved,
            Registered, "ColliderRegistrationUnverified", Candidate(Registered))));
        Assert.Equal(OwnedPlacementAdmission.Refused, OwnedPlacementPolicy.Admission(default));
    }

    private static BodyPlacementResult Result(BodyPlacementStatus status, BodyPlacementCoverage coverage, string? reason,
        BodyPlacementCandidate? candidate = null) =>
        (BodyPlacementResult)typeof(BodyPlacementResult).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance,
            [typeof(BodyPlacementStatus), typeof(BodyPlacementCoverage), typeof(string), typeof(BodyPlacementCandidate)])!
        .Invoke([status, coverage, reason, candidate]);

    private static BodyPlacementCandidate Candidate(BodyPlacementCoverage coverage) =>
        (BodyPlacementCandidate)typeof(BodyPlacementCandidate).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance,
            [typeof(BodyPlacementRequest), typeof(BodyPlacementCoverage), typeof(long), typeof(long)])!
        .Invoke([new BodyPlacementRequest(new WorldPosition(3021.65, 903.5, 1536.25), 0.8, 1.6, 2.4), coverage, 1L, 1L]);
}
