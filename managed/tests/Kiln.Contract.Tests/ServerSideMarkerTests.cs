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
        var calls = new (Type Type, string[] Names)[]
        {
            (typeof(Attachments), ["Capture", "Attach", "Watch"]),
            (typeof(ActorAnimations), ["OverrideLocomotion", "OverrideLocomotionStates", "SetLocomotion", "SetLocomotionStates", "Release", "Play"]),
            (typeof(PlayerAnimStates), ["RequestPose"]),
            (typeof(CreatureHandle), ["StartGaits"]),
        };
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
