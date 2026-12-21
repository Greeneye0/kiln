// SPDX-License-Identifier: MIT
using System.Reflection;
using Xunit;

namespace Kiln.ContractTests;

// These calls need the authoritative server world (a dedicated server or a self-hosted game's server side); the docs
// show the marker as "server only".
public sealed class ServerSideMarkerTests
{
    [Fact]
    public void Server_world_attachment_animation_and_gait_calls_are_marked_server_only()
    {
        Assert.True(Attribute.IsDefined(typeof(Attachments), typeof(ServerOnlyAttribute)));
        Assert.True(Attribute.IsDefined(typeof(AttachmentHandle), typeof(ServerOnlyAttribute)));
        AssertServerTick(
            (typeof(Attachments), ["Capture", "Attach", "Watch"]),
            (typeof(ActorAnimations), ["OverrideLocomotion", "OverrideLocomotionStates", "SetLocomotion", "SetLocomotionStates", "Release", "Play"]),
            (typeof(PlayerAnimStates), ["RequestPose"]),
            (typeof(CreatureHandle), ["StartGaits"]));
    }

    [Fact]
    public void Server_handles_mark_operations_and_live_status_reads()
    {
        AssertServerTick((typeof(GroundMover), ["Retire"]), (typeof(CreatureVisualAttachment), ["Change", "Remove"]));
        foreach (var type in new[] { typeof(CreatureVisualAttachment), typeof(AnimationLease) })
        {
            var status = type.GetProperty("Status")!;
            Assert.True(Attribute.IsDefined(status, typeof(ServerOnlyAttribute)), $"{type.Name}.Status lacks [ServerOnly]");
            Assert.True(Attribute.IsDefined(status, typeof(TickThreadOnlyAttribute)), $"{type.Name}.Status lacks [TickThreadOnly]");
        }
    }

    [Fact]
    public void Owned_entity_records_bodies_and_player_input_reads_are_marked_server_only()
    {
        // sweep s6: the record service and the server's input reads carried only [TickThreadOnly]; the bodies already had both.
        AssertServerTick(
            (typeof(OwnedEntityRecords), ["For", "Find", "Create", "Update", "Delete", "DefineBody", "Restore", "Body"]),
            (typeof(PlayerStates), ["InputSessionOf", "InputOf"]));
        // DefineBody's list read (since 1.0) is a property, marked as its call
        var bodies = typeof(OwnedEntityRecords).GetProperty(nameof(OwnedEntityRecords.Bodies))!;
        Assert.True(Attribute.IsDefined(bodies, typeof(ServerOnlyAttribute)), "OwnedEntityRecords.Bodies lacks [ServerOnly]");
        Assert.True(Attribute.IsDefined(bodies, typeof(TickThreadOnlyAttribute)), "OwnedEntityRecords.Bodies lacks [TickThreadOnly]");
    }

    private static void AssertServerTick(params (Type Type, string[] Names)[] calls)
    {
        foreach (var (type, names) in calls)
        foreach (var name in names)
        {
            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance)
                .Where(m => m.Name == name).ToArray();
            Assert.NotEmpty(methods);
            foreach (var method in methods)
            {
                Assert.True(Attribute.IsDefined(method, typeof(ServerOnlyAttribute)), $"{type.Name}.{name} lacks [ServerOnly]");
                Assert.True(Attribute.IsDefined(method, typeof(TickThreadOnlyAttribute)), $"{type.Name}.{name} lacks [TickThreadOnly]");
            }
        }
    }
}
