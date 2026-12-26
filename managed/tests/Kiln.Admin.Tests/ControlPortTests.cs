// SPDX-License-Identifier: MIT
// KAP/1's port 0 leaves the control port alone (control-port.md section 7): the daemon holds KILN_CONTROL_PORT on TCP
// 0.0.0.0, which a 127.0.0.1 listener on the same number cannot share (EADDRINUSE either way round), so Kiln.Admin's
// candidates skip it and land on query port + 1000. A fixed tcp.port is used as it is.
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace Kiln.Admin.Tests;

public sealed class ControlPortTests : AdminTest
{
    [Fact]
    public void The_control_port_is_read_from_its_variable_and_anything_else_is_no_port()
    {
        Assert.Equal(15637, AdminMod.ControlPort("15637"));
        Assert.Equal(15637, AdminMod.ControlPort(" 15637\n"));
        Assert.Equal(1, AdminMod.ControlPort("1"));
        Assert.Equal(65535, AdminMod.ControlPort("65535"));
        foreach (var bad in new[] { null, "", " ", "0", "65536", "-1", "+15637", "15637x", "0x3d15", "1e4", "15 637" })
            Assert.Null(AdminMod.ControlPort(bad));
    }

    [Fact]
    public void Port_zero_candidates_skip_the_control_port_and_keep_the_others_in_order()
    {
        Assert.Equal([15637, 16637, 17637, 18637, 19637, 20637, 21637, 22637, 23637, 24637], AdminMod.PortCandidates(15637, null));
        Assert.Equal([16637, 17637, 18637, 19637, 20637, 21637, 22637, 23637, 24637], AdminMod.PortCandidates(15637, 15637));
        Assert.Equal([15637, 16637, 18637, 19637, 20637, 21637, 22637, 23637, 24637], AdminMod.PortCandidates(15637, 17637));
        Assert.Equal(AdminMod.PortCandidates(15637, null), AdminMod.PortCandidates(15637, 15638));
    }

    [Fact]
    public void With_the_daemon_on_the_query_port_number_kap_takes_another_port()
    {
        // The control port's daemon (KILN_CONTROL_PORT) is on the query port number. It is not started here: held, the
        // port would refuse KAP's bind and hide a KAP that tried it (and a daemon on 0.0.0.0, as the real one listens,
        // makes Windows ask to let the test through its firewall). Free, a KAP that tried it would get it.
        var q = FreePort();
        using var bridge = new Bridge(Path.Combine(Dir, "bridge"), Log);
        using var tcp = new TcpAdmin(bridge, Log, Dir, () => ("srv-test", "Test"), "test", "test");
        Assert.True(tcp.Start(0, AdminMod.PortCandidates(q, q)));
        Assert.NotEqual(q, tcp.Port);
        if (q + 1000 < 65536)
        {
            // + 1000 is normally free; when something else holds it, a later candidate or any free port is fine
            Assert.True(tcp.Port == q + 1000 || !PortFree(q + 1000), $"KAP took {tcp.Port}, query port {q}");
        }
        Assert.False(Backend.Logged($"port {q} is not free"), Backend.All());
    }

    [Fact]
    public void A_fixed_port_is_used_as_it_is_even_when_it_is_the_control_ports_number()
    {
        var port = FreePort();
        using var bridge = new Bridge(Path.Combine(Dir, "bridge"), Log);
        using var tcp = new TcpAdmin(bridge, Log, Dir, () => ("srv-test", "Test"), "test", "test");
        // StartTcp passes the fixed tcp.port with no candidates of its own; the skip only shapes port 0's list
        Assert.True(tcp.Start(port, AdminMod.PortCandidates(port, port)));
        Assert.Equal(port, tcp.Port);
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private static bool PortFree(int port)
    {
        try
        {
            var l = new TcpListener(IPAddress.Loopback, port);
            l.Start();
            l.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
