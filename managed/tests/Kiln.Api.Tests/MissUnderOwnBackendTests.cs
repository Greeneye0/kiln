// SPDX-License-Identifier: MIT
// A service that remembers a missing table (Players' _looked) and first asked while a test's own backend was in place
// asks again when a harness starts: the kit's backend answers then. HammerMaterialsTests puts a backend without
// kiln.players in place, and a Players test that ran after it failed with "kiln.players is unavailable" (kiln#387).
using System.Reflection;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Api.Tests;

public sealed unsafe class MissUnderOwnBackendTests
{
    [Fact]
    public void A_miss_remembered_under_a_tests_own_backend_is_forgotten_when_a_harness_starts()
    {
        var previous = Backend.Current;
        Backend.Current = new BuildingInputTests.FakeBackend();  // no kiln.players
        try
        {
            Assert.False(RemembersItsMiss.Here);
        }
        finally
        {
            Backend.Current = previous;
        }
        using var kiln = new KilnHarness();
        kiln.Boot();
        Assert.True(RemembersItsMiss.Here);  // the kit's kiln.players
    }

    [Fact]
    public void A_miss_remembered_under_the_placeholder_backend_is_forgotten_when_a_harness_starts()
    {
        var previous = Backend.Current;
        // Kiln.Api's own placeholder, the backend before any is set: a service's module initializer can ask under it
        Backend.Current = (IKilnBackend)Activator.CreateInstance(typeof(Backend).GetNestedType("NullBackend", BindingFlags.NonPublic)!, nonPublic: true)!;
        try
        {
            Assert.False(RemembersUnderPlaceholder.Here);
        }
        finally
        {
            Backend.Current = previous;
        }
        using var kiln = new KilnHarness();
        kiln.Boot();
        Assert.True(RemembersUnderPlaceholder.Here);  // the kit's kiln.players
    }

    // Players.T's shape: one lookup, a miss kept until something forgets it.
    private static class RemembersItsMiss
    {
        private static ServiceHeader* _table;
        private static bool _looked;

        public static bool Here
        {
            get
            {
                if (_table == null && !_looked)
                {
                    _looked = true;
                    _table = Services.Get<ServiceHeader>("kiln.players", 1);
                }
                return _table != null;
            }
        }
    }

    // the same, with a static constructor: the kit reaches it only through its own noted miss, not as another type of
    // an assembly whose miss was noted
    private static class RemembersUnderPlaceholder
    {
        private static ServiceHeader* _table;
        private static bool _looked;

        static RemembersUnderPlaceholder() { }

        public static bool Here
        {
            get
            {
                if (_table == null && !_looked)
                {
                    _looked = true;
                    _table = Services.Get<ServiceHeader>("kiln.players", 1);
                }
                return _table != null;
            }
        }
    }
}
