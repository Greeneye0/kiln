// SPDX-License-Identifier: MIT
// Ui.OpenSettings (UiMenuSections.cs): the request to the menu's Settings section — the directory with no mod named, a mod's
// settings form with one — the refusal of a mod without settings, and the render thread's navigation to the owner's form.
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the experimental surface under test (AddSettingsActions)

namespace Kiln.UiOpenSettingsTests;

// The test assembly's namespace Kiln.Ui hides the class Kiln.Ui here: its public methods through reflection.
internal static class UiApi
{
    private static readonly Type UiType = typeof(UiSettingsActions).Assembly.GetType("Kiln.Ui")!;

    private static object? Call(string name, object?[] args)
    {
        try { return UiType.GetMethod(name)!.Invoke(null, args); }
        catch (System.Reflection.TargetInvocationException e) when (e.InnerException is { } inner)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(inner);
            throw;
        }
    }

    public static bool OpenSettings(string? modId = null) => (bool)Call("OpenSettings", [modId])!;

    public static IDisposable AddSettingsActions(string modId, UiSettingsActions actions) =>
        (IDisposable)Call("AddSettingsActions", [modId, actions])!;
}

[Collection(UiSerial.Name)]
public sealed class OpenSettingsTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly FakeUiTable.Backend _backend = new();

    public OpenSettingsTests()
    {
        FakeUiTable.Install();
        Backend.Current = _backend;
        UiNative.ResetForTests();
        KilnShell.ResetForTests();
    }

    public void Dispose()
    {
        KilnShell.ResetForTests();
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
    }

    [Fact]
    public void OpenSettingsWithoutAModIdRequestsTheSettingsDirectory()
    {
        Assert.True(UiApi.OpenSettings());
        Assert.Equal(ShellSection.Settings, KilnShell.PendingForTests?.Section);
        Assert.Null(KilnShell.PendingForTests?.Target);
        Assert.True(UiApi.OpenSettings(" "));  // a blank id is none: the directory
        Assert.Equal(ShellSection.Settings, KilnShell.PendingForTests?.Section);
        Assert.Null(KilnShell.PendingForTests?.Target);
        KilnShell.TakeRequestsForTests();  // taken: the request does not leak into the next test
    }

    [Fact]
    public void OpenSettingsRefusesAModWithoutSettingsAndQueuesNothing()
    {
        Assert.False(UiApi.OpenSettings("unknown-mod"));
        Assert.Null(KilnShell.PendingForTests);
        Assert.False(UiApi.OpenSettings("open-settings-mod"));  // nothing registered for it yet
        Assert.Null(KilnShell.PendingForTests);
    }

    [Fact]
    public void OpenSettingsRequestsTheModsFormAndTheRenderThreadOpensIt()
    {
        using var row = UiApi.AddSettingsActions("open-settings-mod", new UiSettingsActions { Buttons = [new("Apply", () => { })] });
        Assert.True(UiApi.OpenSettings("open-settings-mod"));
        Assert.Equal(ShellSection.Settings, KilnShell.PendingForTests?.Section);
        Assert.Equal("owner:open-settings-mod", KilnShell.PendingForTests?.Target);
        // the menu open on Mods: the request takes the shell to the owner's form
        KilnShell.SetForTests(open: true, section: ShellSection.Mods);
        KilnShell.TakeRequestsForTests();
        Assert.Equal(ShellSection.Settings, KilnShell.Nav.Section);
        Assert.Equal("owner:open-settings-mod", KilnShell.Nav.Route);
    }

    [Fact]
    public void AnOwnersIdIsTheModsOwnUnlessItCollidesWithKilns()
    {
        // The Settings directory's owner ids: a mod's own id; the "mod:" prefix only for the two collisions with
        // Kiln's own owners (SettingsOwners.IdOf, as the Mods page's Settings button uses it).
        Assert.True(UiApi.OpenSettings("kiln"));
        Assert.Equal("owner:mod:kiln", KilnShell.PendingForTests?.Target);
        KilnShell.TakeRequestsForTests();  // taken: the request does not leak into the next test
    }
}