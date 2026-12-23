// SPDX-License-Identifier: MIT
// KAP/1 data topics ("spawners", "raids"; Ops.Spawners.cs, Ops.Raids.cs) over a real loopback socket: listed in
// ready.topics, wanted only while someone is subscribed, pushed to subscribers only with their own seq.
using Xunit;

namespace Kiln.Admin.Tests;

public sealed class DataTopicTests : AdminTest
{
    private readonly Bridge _bridge;
    private readonly TcpAdmin _tcp;
    private readonly string _data;

    public DataTopicTests()
    {
        _data = Path.Combine(Dir, "kiln", "data", "kiln-admin");
        Directory.CreateDirectory(_data);
        Ops.DataDirectory = _data;
        _bridge = new Bridge(Path.Combine(Dir, "bridge"), Log);
        _bridge.EnsureDirectories();
        _tcp = new TcpAdmin(_bridge, Log, _data, () => ("srv-test", "Test"), "0.2.0-test", "0.2.0");
        Assert.True(_tcp.Start(0, []));
    }

    public override void Dispose()
    {
        _tcp.Stop("unload");
        _bridge.Dispose();
        base.Dispose();
    }

    private KapClient Connect(string name) => new(_tcp.Port, Path.Combine(_data, AdminToken.FileName), name);

    [Fact]
    public void Spawners_and_raids_are_topics_pushed_to_their_subscribers_only()
    {
        using var a = Connect("a");
        using var b = Connect("b");
        var topics = a.Ready["topics"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Contains("spawners", topics);
        Assert.Contains("raids", topics);
        Assert.False(_tcp.Wants("spawners"));
        Assert.True(a.Sub("spawners")["ok"]!.GetValue<bool>());
        Assert.True(b.Sub("raids")["ok"]!.GetValue<bool>());
        Assert.True(Eventually(() => _tcp.Wants("spawners") && _tcp.Wants("raids")));
        _tcp.PushTopic("spawners", """{"alive":3,"spawners":[]}""");
        _tcp.PushTopic("spawners", """{"alive":4,"spawners":[]}""");
        _tcp.PushTopic("raids", """{"alive":0,"active":[]}""");
        var first = a.Next(f => f["t"]?.GetValue<string>() == "push" && f["topic"]?.GetValue<string>() == "spawners");
        Assert.Equal(1, first["seq"]!.GetValue<int>());
        Assert.Equal(3, first["data"]!["alive"]!.GetValue<int>());
        Assert.Equal(4, a.Next(f => f["topic"]?.GetValue<string>() == "spawners" && f["seq"]?.GetValue<int>() == 2)["data"]!["alive"]!.GetValue<int>());
        Assert.Equal(1, b.Next(f => f["topic"]?.GetValue<string>() == "raids")["seq"]!.GetValue<int>());
        Thread.Sleep(300);
        Assert.Empty(a.Seen(f => f["topic"]?.GetValue<string>() == "raids"));
        Assert.Empty(b.Seen(f => f["topic"]?.GetValue<string>() == "spawners"));

        Assert.True(a.Sub("spawners", on: false)["ok"]!.GetValue<bool>());
        Assert.True(Eventually(() => !_tcp.Wants("spawners")));
        b.Dispose();  // a subscriber that goes away
        Assert.True(Eventually(() => !_tcp.Wants("raids")));
    }

    [Fact]
    public void An_unknown_topic_is_still_refused()
    {
        using var a = Connect("a");
        var r = a.Sub("no-such-topic");
        Assert.False(r["ok"]!.GetValue<bool>());
        Assert.Equal("unknown_topic", r["code"]!.GetValue<string>());
    }
}
