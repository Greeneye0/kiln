// SPDX-License-Identifier: MIT
// The panel Kiln shows beside the game's Gem Forge screen while a mod has recipes there (GemForgeStation), as shell scenes
// (preview.sh --shell-scene gem-forge...; ShellScenes.cs lists them). The game's own screen is not drawn.
namespace Kiln.UiPreview;

internal static unsafe class GemForgeScenes
{
    public static void Scene(PlateRun r)
    {
        var at = GameScreen.None with { State = GameUiState.Play, Hud = HudScreen.ShroudForge, StationWorkshop = GemForgeRecipes.WorkshopId, Target = new EntityId(12205) };
        UiNative.ScreenTargetOverride = static () => 12205;
        Plates.MenuStatus(false);  // over the game's screen, not Kiln's menu
        GemForgeStation.ClientHook = static () => true;
        GemForgeStation.Start();
        GemForgeRecipes.Read($$"""[{"kind":"recipe","guid":"{{Guid.NewGuid()}}","state":"registered","definition":{"station":"{{GemForgeRecipes.Workshop}}"} }]""");
        Ui.Crafting.ScreenChanged(GameScreen.None, at);
        r.Owned.Add(new Undo(() =>
        {
            Ui.Crafting.ScreenChanged(at, GameScreen.None);
            GemForgeStation.ResetForTests();
            GemForgeRecipes.ResetForTests();
            UiNative.ScreenTargetOverride = null;
            Plates.MenuStatus(true);
        }));
        Plates.Mouse(-1000, -1000, 0);
        r.Settle(2);
        if (!GemForgeStation.Active.Panel) r.Notes.Add("no panel");
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
