// SPDX-License-Identifier: MIT
using Kiln;

namespace UiSample;

/// <summary>
/// Kiln.Ui in three parts:
///  - a HUD line (top right): overlay frames per second and the client state;
///  - a window (F8, remappable in the Kiln menu's Keys tab) with a checkbox, a slider, a text field, a button, a
///    sortable table and, optionally, the game's own status icons, listed by the paths UiGameLook.ArtPaths discovers
///    (experimental);
///  - a toast when the window's button is pressed.
/// </summary>
public sealed class UiSampleMod : Mod
{
    private UiWindow? _window;
    private HudLine? _hud;
    private int _frames;
    private double _fps, _acc;
    private bool _showHud = true;
    private bool _showIcons;
    private IReadOnlyList<string> _iconPaths = [];
    private float _size = 1.0f;
    private string _name = "Kiln";
    private int _clicks;
    private bool _showTable;
    private (string Name, int Count)[] _tableRows =
    [
        ("Slider", 3), ("Text field", 64), ("Button", 1), ("Toast", 2), ("HUD line", 1), ("Table", 1),
    ];
    private bool _tableSorted;

    public override void OnLoad()
    {
        if (!Ui.Available)
        {
            Log.Info("uisample: no overlay here (dedicated server or no kiln.ui): nothing to do");
            return;
        }
        // frame counter on the render thread
        Ui.Frame += ui =>
        {
            _frames++;
            _acc += ui.DeltaSeconds;
            if (_acc >= 1)
            {
                _fps = _frames / _acc;
                _frames = 0;
                _acc = 0;
            }
        };
        _hud = Hud.Show("uisample.fps", () => _showHud ? $"overlay {_fps:F0} fps | {Describe()}" : "", HudAnchor.TopRight, Color.Orange);
        _window = Ui.Window("UI sample", Draw, new UiWindowOptions { StartOpen = false, Width = 380, Height = 260, Position = (0.75f, 0.4f), AutoResize = true });
        KeyBindings.Register("uisample.window", "F8", () => _window.Toggle(), "Toggle the sample window");
        Log.Info("uisample: HUD line and window ready; F8 toggles the window, Insert opens the Kiln menu");
    }

    private static string Describe()
    {
        try
        {
            return Client.Available ? $"{Client.State}{(Client.HasLocalPlayer ? $", player {Client.LocalPlayer}" : "")}" : "client ?";
        }
        catch (Exception)
        {
            return "client ?";
        }
    }

    private void Draw(UiDraw ui)
    {
        ui.Text("Hello from a Kiln mod.");
        ui.TextDisabled($"{ui.Width:F0}x{ui.Height:F0}, scale {ui.Scale:F2}");
        ui.Separator();
        ui.Checkbox("Show the HUD line", ref _showHud);
        ui.Slider("Size", ref _size, 0.5f, 3f);
        ui.InputText("Name", ref _name, 64);
        if (ui.Button($"Greet {_name}"))
        {
            _clicks++;
            Hud.Toast($"Hello, {_name}! ({_clicks})", ToastKind.Success);
        }
        ui.SameLine();
        if (ui.Button("Close")) _window!.Hide();
        ui.Progress(_size / 3f, $"{_size:F2}");
        ui.Separator();
        ui.Checkbox("List the game's status icons", ref _showIcons);
        if (_showIcons)
        {
            // UiGameLook.ArtPaths (experimental) lists the UI-config texture fields this game build declares; ArtAt
            // resolves each path. A hardcoded name turns into a Missing picture silently when a game update
            // renames the field; this list is what the build the player runs actually has. It holds for the
            // process, so it is asked once (again only while it is empty) rather than every frame.
            if (_iconPaths.Count == 0) _iconPaths = UiGameLook.ArtPaths("icons.statusIcons.");
            var paths = _iconPaths;
            ui.TextDisabled(paths.Count == 0
                ? "No UI config here (a dedicated server, or no keen::FbUiBundle in this build)."
                : $"{paths.Count} icons.statusIcons.* paths this build declares:");
            foreach (var path in paths)
            {
                if (UiGameLook.ArtAt(path) is { Image: { } icon }) ui.Image(icon, 16, 16);
                else ui.Space(16, 16);  // still loading or missing: keep the row's place
                ui.SameLine();
                ui.Text(path);
            }
        }
        ui.Separator();
        ui.Checkbox("Show a sortable table", ref _showTable);
        if (_showTable)
        {
            // UiTableOptions.Sortable gives the headers Dear ImGui's sort arrows: the player clicks one to sort the
            // table by it and clicks it again to reverse the direction. The rows are the mod's to sort: TableSort
            // answers the current sort (from the first frame: the player's last one, else the first column, ascending),
            // and the rows are ordered by it when it changed, or when they are new: after a hot reload the table still
            // has its sort, unchanged. Sorting uses Dear ImGui's header row, so every header is left.
            if (ui.BeginTableWith("sample", new UiTableOptions { Sortable = true },
                    new UiTableColumn("Widget"), new UiTableColumn("Count", 56, UiColumnSizing.Fixed)))
            {
                if (ui.TableSort() is { } s && (s.Changed || !_tableSorted))
                {
                    var rows = s.Column == 0
                        ? _tableRows.OrderBy(r => r.Name, StringComparer.Ordinal)
                        : _tableRows.OrderBy(r => r.Count);
                    _tableRows = (s.Direction == UiSortDirection.Descending ? rows.Reverse() : rows).ToArray();
                    _tableSorted = true;
                }
                foreach (var (name, count) in _tableRows)
                {
                    ui.NextRow();
                    ui.NextColumn();
                    ui.Text(name);
                    ui.NextColumn();
                    ui.Text(count.ToString());
                }
                ui.EndTable();
            }
        }
    }

    public override void OnUnload() => Log.Info("uisample: unloaded");
}
