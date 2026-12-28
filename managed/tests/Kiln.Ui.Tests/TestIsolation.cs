// SPDX-License-Identifier: MIT
// What the whole Kiln.Ui.Tests process owes each test: the tables Kiln.Ui read from a fake backend are read again, never
// carried over, and the icon cache loads on the asking thread. The tests share Kiln.Ui's process-wide state (see FakeUiTable.cs),
// and many of them fake kiln.ui with a table they free in Dispose without telling UiNative: the table stayed cached, and the
// next test that asked UiNative.T before it had reset it (a plain constructor, a default backend) read freed memory and
// called a slot of garbage: a segfault of the test host (exit code 139) every now and then, in a test that had done nothing
// wrong (GameHudTests.DisplayNamesAreNeverNull, through UiNative.ReadPopups). The same per-test reset keeps ThemeNative,
// WidgetsNative and PreviewNative from carrying a table (or its absence) from one test to the next. The Back a game-look
// widget took (UiWidgets.HeldBack) and the letter board in use belong to overlay frame numbers: every test's own UiDraw counts
// from frame 0 again, so a frame-0 press an earlier test left noted swallowed the next test's Escape (PanelFocusTests,
// MouseBackTests, in a full run only, by the order the runner happened to take). A "press a key" capture (UiEngine's box or
// rebind) a test started or ended is the same: a press that ends one keeps UiEngine.CaptureJustEnded true for 300 ms, and a
// click of the next test inside them was swallowed (a Keys row after KeysPageCaptureTests); every test ends without one.
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit.v3;

#pragma warning disable KILNX033 // UiWidgets and UiLetterBoard, experimental, reset between the tests

[assembly: Kiln.TestIsolation]

namespace Kiln;

internal static class TestIsolation
{
    /// <summary>ItemIcons loads on the asking thread for the whole process: its worker thread, once started by one test that drew
    /// an item icon, outlived it, took queued icons from the next test's own drain and called the seams that test had set.
    /// And numbers look as in the game, whatever language the machine speaks: Kiln.Host runs without cultures
    /// (InvariantGlobalization), so a page there writes 0.25 on a German Windows too, and so do the fakes' notes here
    /// (GitHub issue 440: nine tests read 0,25). A test that wants a culture sets it for itself.</summary>
    [ModuleInitializer]
    internal static void Start()
    {
        // Each fixture can replace KilnPaths.Config and delete it on disposal. Keep the permissions
        // poll on the simulated tick so it cannot write into the next fixture's temporary profile.
        OffTickPoller.InlineForTests = true;
        ItemIcons.Synchronous = true;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
    }

    /// <summary>Forgets every native table the tests' fakes can have handed out; the next use reads the current backend again.
    /// Overrides and the other test seams a test set up itself stay as they are.</summary>
    internal static void Between()
    {
        UiNative.ForgetTables();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        PreviewNative.ResetForTests();
        UiWidgets.ResetBackForTests();
        UiLetterBoard.ResetForTests();
    }
}

/// <summary>Runs <see cref="TestIsolation.Between"/> before and after every test of the assembly: before, so a table an earlier
/// class left cached is gone when this test's first read comes; after, so this test does not hand its own to the next. After
/// each test it also ends the test's "press a key" capture and forgets one that just ended.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class TestIsolationAttribute : BeforeAfterTestAttribute
{
    public override void Before(MethodInfo methodUnderTest, IXunitTest test) => TestIsolation.Between();

    public override void After(MethodInfo methodUnderTest, IXunitTest test)
    {
        TestIsolation.Between();
        // not before: Before runs after the test class's constructor, which may set up a capture its tests read
        UiEngine.ResetCaptureForTests();
    }
}
