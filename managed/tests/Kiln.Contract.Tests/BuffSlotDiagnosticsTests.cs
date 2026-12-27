// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>Tests for <see cref="BuffSlotDiagnostics"/> (kiln.log refusal lines, >16 saved warning, label escaping,
/// continuation splitting, rate limiting) and <see cref="BuffSlotCommand"/> (<c>/kiln.buffs</c>).</summary>
public sealed unsafe class BuffSlotDiagnosticsTests : FakeTableTest
{
    private static readonly List<BuffRoomNative.Refusal> s_queue = [];
    private static long s_session = 1;

    private readonly List<(LogLevel Level, string Text)> _logs = [];

    public BuffSlotDiagnosticsTests()
    {
        s_queue.Clear();
        s_session = 1;
        BuffSlotDiagnostics.ResetForTests();
        BuffSlotCommand.ResetForTests();
        BuffSlotBudgetReader.ResetForTests();
        BuffSlotDiagnostics.SessionOverride = () => s_session;
        BuffSlotDiagnostics.LogOverride = (lvl, txt) => _logs.Add((lvl, txt));
    }

    public override void Dispose()
    {
        s_queue.Clear();
        BuffSlotDiagnostics.ResetForTests();
        BuffSlotCommand.ResetForTests();
        BuffSlotBudgetReader.ResetForTests();
        base.Dispose();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeTakeRefusals(BuffRoomNative.Refusal* outBuf, uint cap, uint* count)
    {
        if (count == null) return BuffRoomNative.InvalidArgument;
        var take = Math.Min((int)cap, s_queue.Count);
        for (var i = 0; i < take; i++) outBuf[i] = s_queue[i];
        s_queue.RemoveRange(0, take);
        *count = (uint)take;
        return BuffRoomNative.Ok;
    }

    private void ServeRoom()
    {
        var room = Alloc<BuffRoomNative.RoomTable>();
        room->Header = new ServiceHeader { Size = (uint)sizeof(BuffRoomNative.RoomTable), Version = BuffRoomNative.RoomVersion };
        room->TakeRefusals = &FakeTakeRefusals;
        Backend.Tables[BuffRoomNative.RoomService] = (nint)room;
        BuffRoomNative.ResetCaches();
    }

    private static BuffSlotBudgetResult MakeBudget(int windowCount, int bankCount, int savedCount, int cap = 128)
    {
        var holders = new List<BuffSlotHolder>(windowCount + bankCount);
        for (var i = 0; i < windowCount; i++)
            holders.Add(new BuffSlotHolder(i, 0x2000u + (uint)i, $"BRL_Hid_{i:D2}", $"Lab Hidden {i:D2}",
                new EntityId(100u + (uint)i), false, true, true, i < savedCount, i == 0 ? true : null, TimeSpan.FromMinutes(10), 1));
        for (var i = 0; i < bankCount; i++)
            holders.Add(new BuffSlotHolder(16 + i, 0x3000u + (uint)i, $"BRL_Sav_{i:D2}", $"Lab Saved {i:D2}",
                new EntityId(200u + (uint)i), false, false, false, (windowCount + i) < savedCount, null, TimeSpan.FromMinutes(10), 1));
        return new BuffSlotBudgetResult
        {
            Ok = true,
            Status = BuffSlotBudgetStatus.Ready,
            Authoritative = true,
            Complete = true,
            Target = new EntityId(1),
            Expanded = cap == 128,
            ExpansionReason = cap == 128 ? BuffSlotRoomReason.None : BuffSlotRoomReason.DisabledByConfig,
            ExpansionDetail = cap == 128 ? null : "\"expandedRoom\": false",
            Capacity = cap,
            Used = windowCount + bankCount,
            WindowCapacity = 16,
            WindowUsed = windowCount,
            BankCapacity = cap == 128 ? 112 : 0,
            BankUsed = bankCount,
            SavedCount = savedCount,
            SavedCapacity = 16,
            Holders = holders,
        };
    }

    [Fact]
    public void Full_refusal_splits_long_holder_list_escapes_labels_and_rate_limits_per_item()
    {
        ServeRoom();
        long now = 0;
        BuffSlotDiagnostics.ClockOverride = () => now;
        var budget = MakeBudget(16, 112, 10);
        BuffSlotDiagnostics.BudgetOverride = _ => budget;
        BuffSlotDiagnostics.PlayerNameOverride = _ => "Ada\r\nFAKE\x07" + new string('x', 80);
        BuffSlotDiagnostics.ItemNameOverride = _ => "Flask\tOf\nFog";
        BuffSlotBudgetReader.MetaOverride = id => new BuffSlotBudgetReader.BuffMeta($"k_{id:x}", "Requested Elixir", false, false, true, null);

        s_queue.Add(new BuffRoomNative.Refusal { Step = 10, Player = 1, Item = 0xff24634f, Type = 0x5555, What = BuffRoomNative.RefusedFull });
        BuffSlotDiagnostics.Tick(10);

        Assert.True(_logs.Count > 1, "128 holders must split into numbered continuations");
        Assert.All(_logs, l =>
        {
            Assert.Equal(LogLevel.Warn, l.Level);
            Assert.DoesNotContain('\n', l.Text);
            Assert.DoesNotContain('\r', l.Text);
            Assert.True(l.Text.Length <= BuffSlotDiagnostics.MaxLineChars + 64, $"line length {l.Text.Length} exceeded bound");
        });
        // Line 1 matches both Lane C's refusal_logged matcher and names the refused item + sanitized player.
        var first = _logs[0].Text;
        Assert.Contains("(1/", first);
        Assert.Contains("buff slots full 128/128", first);
        Assert.Contains("Lab Hidden 00", first);
        Assert.Contains("Flask Of Fog", first);
        Assert.Contains("Ada  FAKE?", first);
        Assert.Contains("...", first);  // bounded label

        // Duplicate refusal with identical holders within cooldown is suppressed.
        var countBefore = _logs.Count;
        s_queue.Add(new BuffRoomNative.Refusal { Step = 20, Player = 1, Item = 0xff24634f, Type = 0x5555, What = BuffRoomNative.RefusedFull });
        BuffSlotDiagnostics.Tick(20);
        Assert.Equal(countBefore, _logs.Count);

        // Frame rate, a second effect on the same consumable and different holders
        // cannot bypass the one-minute limit. Suppression must precede holder reads.
        now = 59_999;
        int reads = 0;
        budget = MakeBudget(16, 111, 10);
        BuffSlotDiagnostics.BudgetOverride = _ => { reads++; return budget; };
        s_queue.Add(new BuffRoomNative.Refusal { Step = 5000, Player = 1, Item = 0xff24634f, Type = 0x5556, What = BuffRoomNative.RefusedFull });
        BuffSlotDiagnostics.Tick(5000);
        Assert.Equal(0, reads);
        Assert.Equal(countBefore, _logs.Count);

        now = 60_000;
        s_queue.Add(new BuffRoomNative.Refusal { Step = 5001, Player = 1, Item = 0xff24634f, Type = 0x5555, What = BuffRoomNative.RefusedFull });
        BuffSlotDiagnostics.Tick(5001);
        Assert.Equal(1, reads);
        Assert.True(_logs.Count > countBefore);
        countBefore = _logs.Count;

        // Unknown-item events have a distinct key and never invent an item.
        s_queue.Add(new BuffRoomNative.Refusal { Step = 25, Player = 1, Item = 0, Type = 0x5555, What = BuffRoomNative.RefusedFull });
        BuffSlotDiagnostics.Tick(25);
        Assert.True(_logs.Count > countBefore);
        Assert.DoesNotContain("item ", _logs[countBefore].Text);
        Assert.DoesNotContain("refused", _logs[countBefore].Text);
    }

    [Fact]
    public void Window_full_refusal_never_invents_item_or_type_and_lists_only_window_holders()
    {
        ServeRoom();
        BuffSlotDiagnostics.BudgetOverride = _ => MakeBudget(16, 20, 5);
        BuffSlotDiagnostics.PlayerNameOverride = _ => "Ben";

        s_queue.Add(new BuffRoomNative.Refusal { Step = 50, Player = 2, Item = 0, Type = 0, What = BuffRoomNative.RefusedWindow });
        BuffSlotDiagnostics.Tick(50);

        Assert.NotEmpty(_logs);
        var joined = string.Join("\n", _logs.Select(l => l.Text));
        Assert.Contains("buff window full 16/16 (36/128 total)", joined);
        Assert.Contains("player Ben (entity 2)", joined);
        Assert.Contains("Lab Hidden 00", joined);
        Assert.DoesNotContain("Lab Saved 00", joined);  // bank holders omitted from window-only line
        Assert.DoesNotContain("item ", joined);
        Assert.DoesNotContain("requested ", joined);
    }

    [Fact]
    public void Saved_over_16_warns_once_per_player_per_session_and_resets_on_new_session()
    {
        ServeRoom();
        BuffSlotDiagnostics.BudgetOverride = _ => MakeBudget(16, 24, 40);
        BuffSlotDiagnostics.PlayerNameOverride = _ => "Ada";
        BuffSlotBudgetReader.MetaOverride = id => new BuffSlotBudgetReader.BuffMeta($"k_{id:x}", "Lab Saved 16", false, false, true, null);

        s_queue.Add(new BuffRoomNative.Refusal { Step = 100, Player = 1, Item = 0, Type = 0x3010, What = BuffRoomNative.RefusedSaved });
        s_queue.Add(new BuffRoomNative.Refusal { Step = 101, Player = 1, Item = 0, Type = 0x3011, What = BuffRoomNative.RefusedSaved });
        BuffSlotDiagnostics.Tick(100);

        var firstBatch = _logs.Count;
        Assert.True(firstBatch >= 1);
        // Matches Lane C's saved_overflow_logged matcher.
        var line0 = _logs[0].Text;
        Assert.Matches(new Regex("saved", RegexOptions.IgnoreCase), line0);
        Assert.Matches(new Regex(@"\b16\b"), line0);
        Assert.Contains("40/16", line0);
        Assert.Contains("at least 24 will end on leaving", line0);
        Assert.Contains("missing from the save table", line0);
        Assert.Contains("first beyond 16 flagged Lab Saved 16", line0);

        // Same player later in the same session: suppressed.
        s_queue.Add(new BuffRoomNative.Refusal { Step = 5000, Player = 1, Item = 0, Type = 0x3012, What = BuffRoomNative.RefusedSaved });
        BuffSlotDiagnostics.Tick(5000);
        Assert.Equal(firstBatch, _logs.Count);

        // A new connection can reuse the very same entity before the world restarts.
        BuffSlotDiagnostics.PlayerNameOverride = _ => "Ben";
        s_queue.Add(new BuffRoomNative.Refusal { Step = 5001, Player = 1, Type = 0x3012, What = BuffRoomNative.RefusedSaved });
        BuffSlotDiagnostics.Tick(5001);
        Assert.Contains(_logs.Skip(firstBatch), l => l.Text.Contains("Ben"));
        firstBatch = _logs.Count;

        // New server session: warns once again.
        s_session = 2;
        s_queue.Add(new BuffRoomNative.Refusal { Step = 10, Player = 1, Item = 0, Type = 0x3010, What = BuffRoomNative.RefusedSaved });
        BuffSlotDiagnostics.Tick(10);
        Assert.True(_logs.Count > firstBatch);
    }

    [Fact]
    public void Kiln_buffs_command_formats_single_target_console_roster_and_errors()
    {
        var b1 = MakeBudget(16, 5, 18);
        var b2 = MakeBudget(2, 0, 0, cap: 16);
        BuffSlotCommand.BudgetOverride = e => e.Value == 1 ? b1 : b2;
        BuffSlotCommand.FindPlayerOverride = name => name.Equals("Ada", StringComparison.OrdinalIgnoreCase) ? (new EntityId(1), "Ada") : null;
        BuffSlotCommand.OnlinePlayersOverride = () => [(new EntityId(1), "Ada"), (new EntityId(2), "Ben")];

        // Console with no args lists summary for every online player.
        var lines = new List<string>();
        BuffSlotCommand.Execute([], EntityId.None, lines.Add);
        Assert.Equal(2, lines.Count);
        Assert.Contains("buffs (Ada (entity 1)): 21/128 (107 free)", lines[0]);
        Assert.Contains("[expanded]", lines[0]);
        Assert.Contains("buffs (Ben (entity 2)): 2/16 (14 free)", lines[1]);
        Assert.Contains("[stock 16: DisabledByConfig", lines[1]);

        // Specific player prints summary, window saturation note, saved > 16 note, and every holder.
        lines.Clear();
        BuffSlotCommand.Execute(["Ada"], EntityId.None, lines.Add);
        Assert.Contains("window 16/16, bank 5/112, saved 18/16", lines[0]);
        Assert.Contains(lines, l => l.Contains("replicated window is full"));
        Assert.Contains(lines, l => l.Contains("2 over the 16-effect character save limit"));
        Assert.Contains(lines, l => l.Contains("[  0] win  Lab Hidden 00"));
        Assert.Contains(lines, l => l.Contains("[ 16] bank Lab Saved 00"));

        // Numeric entity id works too.
        lines.Clear();
        BuffSlotCommand.Execute(["2"], EntityId.None, lines.Add);
        Assert.Contains("buffs (Ben (entity 2)): 2/16", lines[0]);

        // Player calling with no args inspects themselves.
        lines.Clear();
        BuffSlotCommand.Execute([], new EntityId(1), lines.Add);
        Assert.Contains("Ada (entity 1)", lines[0]);

        // Bad usage / unknown player throws.
        Assert.ThrowsAny<Exception>(() => BuffSlotCommand.Execute(["nobody"], EntityId.None, _ => { }));
        Assert.ThrowsAny<Exception>(() => BuffSlotCommand.Execute(["a", "b"], EntityId.None, _ => { }));
    }

    [Fact]
    public void Steady_tick_with_no_refusals_allocates_nothing()
    {
        ServeRoom();
        BuffSlotDiagnostics.Tick(1);  // warm cache & session
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (ulong step = 2; step <= 1001; step++) BuffSlotDiagnostics.Tick(step);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Empty(_logs);
    }
}
