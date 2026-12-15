// SPDX-License-Identifier: MIT
using Kiln;

namespace Community;

// A separate, optional client overlay for a locally hosted ferry. The server
// projects need no service references. This mod takes no authority from a message.
public sealed class FerryBoardMod : Mod
{
    public override void OnLoad() => Context.Messages.On("timetable.arrived", Show);

    private void Show(ImcMessage message)
    {
        if (message.Sender != "timetable") return;
        string? destination = message.Payload switch
        {
            "travel:harbor" => "the harbor",
            "travel:cavern" => "the cavern",
            _ => null,
        };
        if (destination == null) return;
        var text = $"The ferry reached {destination}.";
        Hud.Toast(text, ToastKind.Success);
        Log.Info($"Queued arrival toast. {text}");
    }
}
