// SPDX-License-Identifier: MIT
// The player's switch "Show Kiln in the game's menus and notices" makes Kiln quiet about being there (its Mods entry, its
// footer line, its What's new window) and never about a problem the player has to act on (KilnQuiet.cs). The line between
// the two is a table (KilnNotice), the footer and What's new ask it, and the notices that stay never do (a scan of Kiln's
// managed and native code holds every reader of the switch to a short list). No game.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.KilnMenuEntryTests;

[Collection(UiSerial.Name)]
public sealed unsafe class KilnQuietTests : KilnMenuEntryFixture
{
    private static readonly KilnNotice[] Quieted = [KilnNotice.MainMenuEntry, KilnNotice.FooterLine, KilnNotice.WhatsNew];

    [Fact]
    public void The_switch_quiets_only_what_tells_the_player_nothing_to_act_on()
    {
        foreach (var notice in Enum.GetValues<KilnNotice>())
            Assert.Equal(Quieted.Contains(notice), KilnQuiet.Quiets(notice));
    }

    [Fact]
    public void The_notices_that_ask_something_of_the_player_are_all_in_the_table_and_never_quiet()
    {
        // a mod that did not start, a server's refusal, the do-not-save warning, a feature a crash turned off, a joined world's edit, one key for two things
        KilnNotice[] stay = [KilnNotice.ModsDidNotStart, KilnNotice.ServerRefusal, KilnNotice.DoNotSave, KilnNotice.MenuScrollOff, KilnNotice.JoinedWorldEdit, KilnNotice.SharedKey];
        Assert.Equal(Enum.GetValues<KilnNotice>().Length, Quieted.Length + stay.Length);
        PlayerLook.Use(LookSettings.Default with { KilnMenusAndNotices = false });
        Assert.True(KilnQuiet.Active);
        foreach (var n in stay) Assert.True(KilnQuiet.Shown(n), n.ToString());
        foreach (var n in Quieted) Assert.False(KilnQuiet.Shown(n), n.ToString());
        PlayerLook.Use(LookSettings.Default);
        Assert.False(KilnQuiet.Active);
        foreach (var n in Enum.GetValues<KilnNotice>()) Assert.True(KilnQuiet.Shown(n), n.ToString());
    }

    [Fact]
    public void The_footer_line_flag_needs_Kiln_s_setting_and_the_player_s_switch()
    {
        Assert.Equal(UiNative.FooterShown, MainMenuFooter.FlagsFor(true));
        Assert.Equal(0u, MainMenuFooter.FlagsFor(false));
        PlayerLook.Use(LookSettings.Default with { KilnMenusAndNotices = false });
        Assert.Equal(0u, MainMenuFooter.FlagsFor(true));
        Assert.Equal(0u, MainMenuFooter.FlagsFor(false));
    }

    private static readonly List<(int Mods, uint Flags)> Footer = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void RecordFooter(int mods, uint flags)
    {
        lock (Footer) Footer.Add((mods, flags));
    }

    private static (int Mods, uint Flags) LastFooter()
    {
        lock (Footer) return Footer[^1];
    }

    [Fact]
    public void Turning_the_switch_off_takes_Kiln_s_footer_line_away_and_on_again_brings_it_back()
    {
        var old = FakeUiTable.Table;
        var t = (UiNative.TableFooter*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.TableFooter));
        try
        {
            ((UiNative.Table*)t)->Header.Size = (uint)sizeof(UiNative.TableConstraints);
            ((UiNative.Table*)t)->Header.Version = 7;
            t->MenuFooter = &RecordFooter;
            FakeUiTable.Table = (UiNative.Table4*)t;
            UiNative.ResetForTests();
            UiNative.T->Header.Size = (uint)sizeof(UiNative.TableFooter);
            lock (Footer) Footer.Clear();
            MainMenuFooter.ResetForTests();
            MainMenuFooter.SnapshotSource = static () => new CatalogSnapshot
            {
                Mods = [new CatalogMod { Engine = "kiln", Id = "a", Name = "a", State = ModRunState.Loaded }],
            };
            MainMenuFooter.Start();
            MainMenuFooter.Push();
            Assert.Equal((1, UiNative.FooterShown), LastFooter());

            PlayerLook.Use(LookSettings.Default with { KilnMenusAndNotices = false });   // the setting changed: no push of the footer's own
            Assert.Equal((1, 0u), LastFooter());                                            // kiln.ui is told the line is off
            PlayerLook.Use(LookSettings.Default);
            Assert.Equal((1, UiNative.FooterShown), LastFooter());
        }
        finally
        {
            MainMenuFooter.ResetForTests();
            FakeUiTable.Table = old;
            UiNative.ResetForTests();
            NativeMemory.Free(t);
        }
    }

    [Fact]
    public void What_s_new_waits_only_while_the_switch_is_off()
    {
        Assert.False(ModChangelogNotice.Quieted());
        PlayerLook.Use(LookSettings.Default with { KilnMenusAndNotices = false });
        Assert.True(ModChangelogNotice.Quieted());
        PlayerLook.Use(LookSettings.Default);
        Assert.False(ModChangelogNotice.Quieted());
    }

    [Fact]
    public void Nothing_but_the_switch_and_the_quiet_surfaces_reads_it_in_Kiln_s_code()
    {
        // the whole of Kiln's own code, managed and native, not only Kiln.Ui's top folder, and the setting itself as well as
        // KilnQuiet: a notice that stays reading PlayerLook.Current.KilnMenusAndNotices, or a native part reading the kiln.json key,
        // is a new reader too. Allowed: the switch (its setting and kiln.json key, the Settings > Kiln row, the Mods entry's player
        // flag), the table, and the two surfaces that ask it.
        var root = RepoRoot();
        string[] allowed =
        [
            "managed/services/Kiln.Ui/GameUi.cs", "managed/services/Kiln.Ui/KilnQuiet.cs", "managed/services/Kiln.Ui/KilnSettingsPage.cs",
            "managed/services/Kiln.Ui/MainMenuFooter.cs", "managed/services/Kiln.Ui/ModChangelog.cs", "managed/services/Kiln.Ui/UiPlayerLook.cs",
        ];
        string[] skip = ["bin", "obj", "target", "node_modules", "tests"];
        string[] kinds = [".cs", ".c", ".cc", ".cpp", ".h", ".hpp", ".inl", ".rs"];
        IEnumerable<string> Sources(string dir) =>
            !Directory.Exists(dir) ? [] :
            Directory.EnumerateFiles(dir).Where(f => kinds.Contains(Path.GetExtension(f)))
                .Concat(Directory.EnumerateDirectories(dir).Where(d => !skip.Contains(Path.GetFileName(d))).SelectMany(Sources));
        var readers = new[] { "managed", "native", "crates" }.SelectMany(d => Sources(Path.Combine(root, d)))
            .Where(f =>
            {
                var text = File.ReadAllText(f);
                return text.Contains("KilnQuiet", StringComparison.Ordinal) || text.Contains("kilnMenusAndNotices", StringComparison.OrdinalIgnoreCase);
            })
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(allowed, readers);
    }

    private static string RepoRoot([CallerFilePath] string source = "")
    {
        var d = Path.GetDirectoryName(source);
        while (d is not null && !File.Exists(Path.Combine(d, "VERSION"))) d = Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("no repository above " + source);
    }
}
