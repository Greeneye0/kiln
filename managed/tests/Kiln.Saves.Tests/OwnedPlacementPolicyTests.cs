// SPDX-License-Identifier: MIT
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
}
