// SPDX-License-Identifier: MIT
// The camera lease protocol's rules on every ordering of a small world (ProtocolExplorer says what a run may do):
//   - one holder: the client shows a lease only for an Apply of its present binding, each lease at most once;
//   - naming: a heartbeat never names a lease the server itself let go of;
//   - at most 3 s on its own: with no more word for it, the client lets a lease go within 3 s of the last heartbeat that
//     spoke for it, and a heartbeat about another lease is no word for it;
//   - every withdrawal is sent: the server sends an End for each lease it gives up and the client may show;
//   - no false end: neither end drops a lease the other still stands behind while heartbeats come less than 3 s apart;
//   - one honest answer to each request: ok only for a lease that was shown, "not applied" only for one that never is;
//   - a closed binding holds nothing, and once the link works both ends hold the same lease and take a new one, also after
//     a silence of 3 s or more, when the client starts over and what was sent before cannot act any more.
// Longer runs, and the same rules on older revisions of the bindings, are a lane script's work: these take seconds.
using Kiln.CameraTransport;
using Xunit;

namespace Kiln.CameraTests.Transport;

public sealed class ProtocolExplorerTests
{
    private static void Holds(ProtocolExplorer.Bound bound)
    {
        var outcome = ProtocolExplorer.Run(bound);
        TestContext.Current.SendDiagnosticMessage("{0}: {1}", bound, outcome);
        Assert.True(outcome.Broken.Count == 0, outcome.ToString());
        Assert.True(outcome.Complete, "the run did not finish: " + outcome);
    }

    [Fact]
    public void Two_mods_and_one_fault_keep_every_rule() => Holds(new() { Ops = 3, Faults = 1 });

    [Fact]
    public void A_mod_that_never_stops_asking_keeps_every_rule() => Holds(new() { Ops = 2, Faults = 1, Retries = 3, Updates = false });

    [Fact]
    public void Ends_and_refusals_of_the_client_keep_every_rule() => Holds(new() { Ops = 1, Faults = 1, ClientEnds = 1, Refusals = 1 });

    [Fact]
    public void A_client_that_stops_stepping_keeps_every_rule() => Holds(new() { Ops = 2, Suspends = 1 });

    [Fact]
    public void A_server_that_stops_stepping_keeps_every_rule() => Holds(new() { Ops = 2, Stalls = 1 });

    [Fact]
    public void New_client_worlds_and_a_late_Hello_keep_every_rule() => Holds(new() { Ops = 1, Faults = 1, Worlds = 2, Updates = false });

    [Fact]
    public void A_disconnect_and_rejoin_keeps_every_rule() => Holds(new() { Ops = 2, Faults = 1, Rejoins = 1, Updates = false });

    [Fact]
    public void Leases_that_run_out_keep_every_rule() => Holds(new() { Ops = 1, Faults = 1, DurationMs = 2000, CheckItself = true });

    [Fact]
    public void An_outage_keeps_every_rule() => Holds(new() { Ops = 2, Outages = 1, OutageSteps = 1, Updates = false });

    // The rules notice the defects they are there for: without these a green run would prove nothing.

    [Fact]
    public void A_missing_End_for_a_cancelled_Apply_is_noticed()
    {
        // the End a request of another lease brings along is the first of two in one batch
        var ends = 0;
        var outcome = ProtocolExplorer.Run(new()
        {
            Ops = 3, Shortest = true,
            Planted = (id, body) => id != CameraMessage.End ? (ends = 0) == 0 ? body : null : ends++ == 0 && Header(body).OwnerToken == 2 ? null : body,
        });
        Assert.Equal("every withdrawal is sent", Assert.Single(outcome.Broken).Rule);
    }

    [Fact]
    public void A_heartbeat_for_a_lease_the_server_let_go_is_noticed()
    {
        var named = Run("naming");
        Assert.Equal("naming", Assert.Single(named.Broken).Rule);
        // and what it does to the client, with the naming itself out of sight
        var kept = Run("at most 3 s on its own");
        Assert.Equal("at most 3 s on its own", Assert.Single(kept.Broken).Rule);

        static ProtocolExplorer.Outcome Run(string rule) => ProtocolExplorer.Run(new()
        {
            Ops = 2, Faults = 1, Shortest = true, Only = rule,
            Planted = (id, body) => id == CameraMessage.Heartbeat && CameraWire.TryHeartbeat(body, out var hb) && hb is { Lease: 0, HighestSerial: > 1 }
                ? CameraWire.Heartbeat(hb with { Lease = 1, Revision = 1 }) : body,
        });
    }

    private static WireHeader Header(byte[] body) => CameraWire.TryHeaderOnly(body, CameraWireAbi.MaxBody, out var h) ? h : default;
}
