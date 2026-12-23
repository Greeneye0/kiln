// SPDX-License-Identifier: MIT
using System.Reflection;
using Xunit;

namespace Kiln.Network.Tests;

/// <summary>What happens around a handshake in parts: updates of players in the game (one after the other, from another thread, from a
/// peer that never stops), retries and lost offers, a join's one deadline, and a world that changes while a WELCOME is on its way. The
/// other players meanwhile: <see cref="AdmissionTests"/>.</summary>
public sealed partial class HandshakeLimitTests
{
    private byte[] MarkedHello(params string[] channels) =>
        Wire.EncodeHello(HelloWith(new Dictionary<string, string> { [HandshakeParts.Mark] = HandshakeParts.MarkValue },
            channels: channels.Select(c => new Wire.ChannelEntry(0, c, "1", false)).ToList()));

    /// <summary>Time goes on, a second at a time, and everything sent arrives.</summary>
    private void Settle(uint peer, int seconds = 6)
    {
        for (var i = 0; i < seconds; i++)
        {
            Deliver(peer);
            _clock = _clock.AddSeconds(1);
            ServerStep();
            ClientStep();
        }
        Deliver(peer);
    }

    // ------------------------------------------------------------------------------------------------ channels opened in the game

    [Fact]
    public void A_WELCOME_the_player_does_not_fetch_is_said_in_those_words()
    {
        Clock();
        BigPack();
        Join(P, MarkedHello());
        _clock = _clock.AddSeconds(21);
        ServerStep();
        Assert.Equal(1, Logged($"(0x{P:x}): it did not take this server's Kiln handshake whole in 20 s (0 of "));
    }
}
