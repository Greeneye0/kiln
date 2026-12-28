// SPDX-License-Identifier: MIT
// Kiln.Ui's composed rows on a dedicated server (0.2.0-dev.32.17): kiln-ui.dll does not start there, and the core reports
// kiln.ui, kiln.render and kiln.preview wrong-side from the DLL's manifest. The rows Kiln.Ui composes from those services
// follow (wrong-side, "needs <service>: ..."), so the launcher does not count them as off; with the services missing for
// another reason they stay service-missing, in the words they had.
using Xunit;
using Kiln;
using FakeUi = Kiln.FakeUi;

namespace ServerSideRowsTestSuite;

[Collection(FakeUi.UiSerial.Name)]
public sealed class ServerSideRowsTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;

    private sealed class NoTables : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    private static readonly string[] Composed =
    [
        "ui.text_styles", Ui.World.ThroughWallsCapability, Render.TextureCapability, Render.WorldImageCapability,
        Render.FacesCapability, Ui.CharacterPreviewCapability, Ui.CharacterPreviewEntityCapability,
    ];

    public ServerSideRowsTests()
    {
        Backend.Current = new NoTables();
        Reset();
    }

    public void Dispose()
    {
        Backend.Current = _previous;
        Reset();
    }

    private static void Reset()
    {
        Capabilities.Reset();
        UiNative.ResetForTests();
        RenderNative.ResetForTests();
        PreviewNative.ResetForTests();
    }

    private static string Text(string name) => Capabilities.Get(name).ReasonText;

    [Fact]
    public void DedicatedServerHasNoOutlineControlsOrShapeWorker()
    {
        UiCaps.ServerForTests = true;
        try
        {
            UiCaps.Rows.Refresh();
            foreach (var name in new[] { Ui.World.OutlineColorsCapability, Ui.World.LiveSilhouetteCapability, Ui.World.ShapeOutlineCapability })
                Assert.Equal(CapabilityReason.WrongSide, Capabilities.Get(name).Reason);
            Assert.False(Ui.World.LiveSilhouettesAvailable);
            Assert.False(Ui.World.ShapeOutlinesAvailable);
            Assert.Equal(0, Ui.World.OutlineColors.Room);
            using var absent = Ui.World.OutlineShape(GameModelRef.Model(Guid.NewGuid()), default);
            Assert.False(absent.Active);
            Assert.False(ShapeOutlines.Drawing);
        }
        finally { UiCaps.ServerForTests = null; }
    }

    [Fact]
    public void RowsOnClientOnlyServicesAreWrongSideWhereTheServicesAre()
    {
        const string Dll = "which serves the game client only: not here on a dedicated server";
        Capabilities.Report("kiln.ui", CapabilityState.Unavailable, CapabilityReason.WrongSide,
            "kiln-ui.dll serves the game client only (its manifest): not started on a dedicated server");
        foreach (var s in (string[])["kiln.render", "kiln.preview"])
            Capabilities.Report(s, CapabilityState.Unavailable, CapabilityReason.WrongSide, $"{s} comes from kiln-ui.dll, {Dll}");
        UiCaps.Rows.Refresh();
        foreach (var name in Composed)
        {
            var row = Capabilities.Get(name);
            Assert.True(row is { State: CapabilityState.Unavailable, Reason: CapabilityReason.WrongSide }, Capabilities.Why(name));
            Assert.StartsWith("needs kiln.", row.ReasonText);
        }
        Assert.Equal("needs kiln.render: kiln.render comes from kiln-ui.dll, " + Dll, Text("ui.text_styles"));
        Assert.StartsWith("needs kiln.ui: kiln-ui.dll serves the game client only", Text(Ui.World.ThroughWallsCapability));
        Assert.StartsWith("needs kiln.ui: ", Text(Render.FacesCapability));
        Assert.Equal("needs kiln.preview: kiln.preview comes from kiln-ui.dll, " + Dll, Text(Ui.CharacterPreviewCapability));
        Assert.Equal(Text(Ui.CharacterPreviewCapability), Text(Ui.CharacterPreviewEntityCapability));
    }

    [Fact]
    public void RowsOnMissingServicesStayServiceMissing()
    {
        Capabilities.Report("kiln.ui", CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "kiln-ui.dll is not loaded");
        foreach (var s in (string[])["kiln.render", "kiln.preview"])
            Capabilities.Report(s, CapabilityState.Unavailable, CapabilityReason.ServiceMissing, $"{s} is not here");
        UiCaps.Rows.Refresh();
        foreach (var name in Composed)
            Assert.True(Capabilities.Get(name) is { State: CapabilityState.Unavailable, Reason: CapabilityReason.ServiceMissing },
                Capabilities.Why(name));
        Assert.Equal("kiln.render is not here", Text("ui.text_styles"));
        Assert.Equal("kiln.ui (Kiln's overlay) is not here", Text(Ui.World.ThroughWallsCapability));
        Assert.Equal("kiln.ui (Kiln's overlay) is not here", Text(Render.TextureCapability));
        Assert.Equal("kiln.preview is missing or incomplete", Text(Ui.CharacterPreviewCapability));
        Assert.Equal(Text(Ui.CharacterPreviewCapability), Text(Ui.CharacterPreviewEntityCapability));
    }
}
