// SPDX-License-Identifier: MIT
// A server window opened while the world stands still: the pause menu of a world hosted offline stops the worlds, and with
// them the client's pump (Client.Tick) and the server's half (docs/kiln/services/server-ui.md "While the game is paused").
// Nobody pumps here while "paused", as in the game. The window then says why it is empty, and what the player did goes out
// once when the world goes on.
using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;

namespace Kiln.BlockTests;

[Collection("ui blocks")]
public sealed class ServerUiPausedTests
{
    private const string Key = "camp/settings";
    private long _now = 1_000_000;
    private bool _stopped;
    private int _pages;
    private ServerUiHost _host = null!;
    private readonly ServerUiClient _client;
    private readonly List<object> _out = [];  // every message the game sent, in order
    private readonly List<string> _ran = [];
    private Func<ValueTask<ServerUiReply>>? _onSubmit;
    private bool _lostReplies;

    public ServerUiPausedTests()
    {
        var link = new object();
        _client = new ServerUiClient { Clock = () => _now, OwnSteamId = static () => 1 };
        _client.Send = m =>
        {
            _out.Add(m);
            var b = ServerUiWire.Encode(m);
            switch (m)
            {
                case ServerUiWire.HelloAck: _host.OnHelloAck(link, ServerUiWire.Decode<ServerUiWire.HelloAck>(b)); break;
                case ServerUiWire.ListAck: _host.OnListAck(link, ServerUiWire.Decode<ServerUiWire.ListAck>(b)); break;
                case ServerUiWire.ReplyAck: _host.OnReplyAck(link, ServerUiWire.Decode<ServerUiWire.ReplyAck>(b)); break;
                case ServerUiWire.Open: _host.OnOpen(link, ServerUiWire.Decode<ServerUiWire.Open>(b)); break;
                case ServerUiWire.Close: _host.OnClose(link, ServerUiWire.Decode<ServerUiWire.Close>(b)); break;
                case ServerUiWire.Submit: _host.OnSubmit(link, ServerUiWire.Decode<ServerUiWire.Submit>(b)); break;
            }
            return true;
        };
        _host = new ServerUiHost(new byte[32].Select((_, i) => (byte)(i + 1)).ToArray())
        {
            Clock = () => _now,
            CurrentPlayer = _ => new EntityId(1),
            ViewerOf = static (_, p) => new ServerUiViewer(p, "Host", 1, 1, true),
            Send = (_, m) =>
            {
                var b = ServerUiWire.Encode(m);
                switch (m)
                {
                    case ServerUiWire.Hello: _client.OnHello(ServerUiWire.Decode<ServerUiWire.Hello>(b)); break;
                    case ServerUiWire.List: _client.OnList(ServerUiWire.Decode<ServerUiWire.List>(b)); break;
                    case ServerUiWire.Page: _client.OnPage(ServerUiWire.Decode<ServerUiWire.Page>(b)); break;
                    case ServerUiWire.Reply when !_lostReplies: _client.OnReply(ServerUiWire.Decode<ServerUiWire.Reply>(b)); break;
                }
                return true;
            },
        };
        _host.Add("camp", null, new ServerWindow
        {
            Id = "settings",
            Title = "Camp settings",
            Visible = static _ => true,
            Page = _ =>
            {
                _pages++;
                return new([new ServerTextRow { Id = "t", Text = "Settings" }, new ServerButtonRow { Id = "save", Label = "Save", Sends = [] }]);
            },
            Submit = s =>
            {
                _ran.Add(s.Button);
                return _onSubmit?.Invoke() ?? ValueTask.FromResult(ServerUiReply.Done("Saved."));
            },
        });
        _host.Associate(link, new EntityId(1));
        for (var i = 0; i < 4; i++) Step();
        Assert.Single(_client.Windows);
        _out.Clear();
    }

    /// <summary>One step of both worlds; while paused there is none.</summary>
    private void Step(long ms = 16)
    {
        Assert.False(_stopped);
        _now += ms;
        _client.Pump();
        _host.Drain();
    }

    private void Press() =>
        Assert.True(_client.Submit(Key, "save", new Dictionary<string, string>(), new Dictionary<string, bool>(), new Dictionary<string, ReadOnlyMemory<byte>>(), out _));

    private string? Wait() => _client.Get(Key) is { } s ? ServerUiView.WaitKey(s, _stopped, _now) : null;

    [Fact]
    public void A_window_opened_while_the_world_makes_no_step_says_why_it_is_empty_and_fills_when_the_world_goes_on()
    {
        _stopped = true;
        _client.Open(Key);
        Assert.Empty(_client.Get(Key)!.Rows);
        Assert.Equal("server_windows.paused", Wait());
        _now += 60_000;  // a long pause, no step
        Assert.Equal((0ul, 0), (_client.Get(Key)!.Revision, _pages));  // the cause: nothing went out, no page was built
        Assert.Empty(_out);
        Assert.Equal("server_windows.paused", Wait());

        _stopped = false;
        Step();
        Assert.Equal(2, _client.Get(Key)!.Rows.Length);
        Assert.Null(Wait());
    }

    [Fact]
    public void A_window_opened_during_a_long_pause_is_asked_for_once_when_the_world_goes_on()
    {
        _stopped = true;
        _client.Open(Key);
        _now += 60_000;
        _stopped = false;
        Step();
        Assert.Single(_out.OfType<ServerUiWire.Open>());
        Assert.Equal(1, _pages);
    }

    [Fact]
    public void Opened_closed_and_opened_again_during_a_pause_is_one_page_and_closed_again_is_none()
    {
        _stopped = true;
        _client.Open(Key);
        _client.Close(Key);
        _client.Open(Key);
        _stopped = false;
        Step();
        Assert.Equal(1, _pages);
        _client.Close(Key);
        Step();

        _stopped = true;
        _client.Open(Key);
        _client.Close(Key);
        _stopped = false;
        Step();
        Assert.Equal(1, _pages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]  // the player closes the window (or the menu) before the world goes on
    public void A_button_pressed_during_a_pause_runs_once_when_the_world_goes_on(bool closed)
    {
        _client.Open(Key);
        Step();
        _stopped = true;
        Press();
        Assert.Equal("server_windows.paused_sent", Wait());
        if (closed) _client.Close(Key);
        _now += 60_000;
        Assert.Empty(_ran);
        _stopped = false;
        for (var i = 0; i < 4; i++) Step();
        Assert.Equal(["save"], _ran);
        for (var i = 0; i < 10; i++) Step(5_000);
        Assert.Equal(["save"], _ran);
        Assert.Equal(closed ? 1 : 0, _out.OfType<ServerUiWire.Close>().Count());  // the server hears of the close, after the answer
    }

    [Fact]
    public void A_close_that_waits_for_an_answer_goes_after_ten_seconds_without_one()
    {
        _client.Open(Key);
        Step();
        _lostReplies = true;
        Press();
        _client.Close(Key);
        Step();
        Assert.Empty(_out.OfType<ServerUiWire.Close>());
        Step(9_000);
        Assert.Empty(_out.OfType<ServerUiWire.Close>());
        Step(1_000);
        Assert.Single(_out.OfType<ServerUiWire.Close>());
    }

    [Fact]
    public void A_window_opened_again_before_the_waiting_close_went_stays_open()
    {
        _client.Open(Key);
        Step();
        Press();
        _client.Close(Key);
        Step();
        _client.Open(Key);
        for (var i = 0; i < 4; i++) Step(5_000);
        Assert.Empty(_out.OfType<ServerUiWire.Close>());
        Assert.Equal(2, _client.Get(Key)!.Rows.Length);
    }

    [Fact]
    public void A_server_that_does_not_answer_is_named_after_two_seconds_for_a_page_and_for_a_button()
    {
        var send = _client.Send;
        _client.Send = static _ => true;  // it goes out and nobody answers
        _client.Open(Key);
        _client.Pump();
        Assert.Equal("server_windows.opening", Wait());
        _now += 1_999;
        Assert.Equal("server_windows.opening", Wait());
        _now += 1;
        Assert.Equal("server_windows.no_answer", Wait());
        _now += 60_000;
        _client.Pump();  // asking again does not start the wait anew
        Assert.Equal("server_windows.no_answer", Wait());

        _client.Send = send;
        Step(60_000);
        Assert.Null(Wait());
        _client.Send = static _ => true;
        Press();
        Assert.Equal("server_windows.sending", Wait());
        _now += 2_000;
        Assert.Equal("server_windows.no_answer", Wait());
    }

    [Fact]
    public void A_world_counts_as_paused_only_for_the_game_that_hosts_it_after_a_second_without_a_step()
    {
        Assert.False(ServerUiChannel.PausedAt(hosting: true, lastStep: 1_000, now: 1_999, held: false));
        Assert.True(ServerUiChannel.PausedAt(hosting: true, lastStep: 1_000, now: 2_000, held: false));
        Assert.False(ServerUiChannel.PausedAt(hosting: true, lastStep: 1_000, now: 9_000, held: true));   // Kiln's or a mod's own work holds the step
        Assert.False(ServerUiChannel.PausedAt(hosting: false, lastStep: 1_000, now: 9_000, held: false));  // another world's old step
        Assert.False(ServerUiChannel.PausedAt(hosting: true, lastStep: 0, now: 9_000, held: false));       // no step seen yet
    }

    private static string Repo([CallerFilePath] string self = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "../../.."));

    [Fact]
    public void A_window_without_a_page_draws_what_it_waits_for()
    {
        // it drew nothing at all: the view knew "Opening..." only for a window that is not open
        var code = File.ReadAllText(Path.Combine(Repo(), "managed/services/Kiln.Blocks/ServerUi/ServerUiView.cs"));
        Assert.Matches(@"var wait = WaitKey\(shown, ServerUiChannel\.WorldPaused, client\.Clock\(\)\);\s+if \(shown\.Revision == 0\)\s+\{\s+if \(wait is not null\) SayWait\(ui, wait\);", code);
    }

    [Fact]
    public void Every_language_has_the_words_and_the_players_key_in_the_paused_one()
    {
        var files = Directory.GetFiles(Path.Combine(Repo(), "runtime/locales"), "*.json");
        Assert.True(files.Length >= 11);
        foreach (var f in files)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(f));
            var words = doc.RootElement.GetProperty("server_windows");
            Assert.Contains("{key}", words.GetProperty("paused").GetString());
            Assert.DoesNotContain("{", words.GetProperty("paused_sent").GetString());
            Assert.DoesNotContain("{", words.GetProperty("no_answer").GetString());
        }
    }
}
