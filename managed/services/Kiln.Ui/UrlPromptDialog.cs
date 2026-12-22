// SPDX-License-Identifier: MIT
// Client.OpenUrl's dialog (docs/kiln/client.md "Opening a link"): a Kiln window that names the full host (ASCII, so a
// look-alike name shows as what it is) and offers Open, Copy and Cancel; Escape is Cancel. One link at a time, at most 4
// waiting; the window is Kiln's own (no mod owns it, no mod's unload removes it) and takes mouse and keyboard while open.
namespace Kiln;

internal static class UrlPromptDialog
{
    private sealed record Ask(string Host, TaskCompletionSource<UrlPromptAnswer> Done);

    private const int MaxWaiting = 4;
    private static readonly object Lock = new();
    private static readonly Queue<Ask> Waiting = new();
    private static UiWindow? _window;
    private static int _started;

    /// <summary>Kiln.Ui's start (a game client with the overlay): Client.OpenUrl asks through this dialog from now on.</summary>
    internal static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        UrlOpener.Prompt = Prompt;
    }

    internal static Task<UrlPromptAnswer> Prompt(string url, string host)
    {
        if (!UiNative.Available || UiNative.DrawingOffReason != null) return Task.FromResult(UrlPromptAnswer.Unavailable);
        var ask = new Ask(host, new TaskCompletionSource<UrlPromptAnswer>(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (Lock)
        {
            if (Waiting.Count >= MaxWaiting) return Task.FromResult(UrlPromptAnswer.Unavailable);
            Waiting.Enqueue(ask);
        }
        var w = Window();
        w.MoveTo(0.5f, 0.4f);
        w.Open = true;
        return ask.Done.Task;
    }

    private static UiWindow Window()
    {
        lock (Lock)
        {
            if (_window is { } w) return w;
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = null;  // Kiln's own window
            try
            {
                using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
                return _window = Ui.Window(KilnText.T("link.prompt.window") + "###kiln.link.prompt", Draw,
                    new UiWindowOptions { Interactive = true, AutoResize = true, TitleBar = false, StartOpen = false });
            }
            finally
            {
                ModContext.CurrentMod = outer;
            }
        }
    }

    private static void Draw(UiDraw ui)
    {
        Ask? head;
        lock (Lock) head = Waiting.Count > 0 ? Waiting.Peek() : null;
        if (head is null)
        {
            if (_window is { } w) w.Open = false;
            return;
        }
        ui.Text(KilnText.T("link.prompt.title"));
        ui.Text(Color.Yellow, head.Host);
        ui.TextDisabled(KilnText.T("link.prompt.check"));
        ui.Spacing();
        if (ui.Button(KilnText.T("link.prompt.open") + "###kiln.link.open")) Answer(UrlPromptAnswer.Open);
        ui.SameLine();
        if (ui.Button(KilnText.T("link.prompt.copy") + "###kiln.link.copy")) Answer(UrlPromptAnswer.Copy);
        ui.SameLine();
        if (ui.Button(KilnText.T("link.prompt.cancel") + "###kiln.link.cancel") || ui.KeyPressed(UiKey.Escape, claim: true) ||
            ui.MouseBackPressed())
            Answer(UrlPromptAnswer.Cancel);
    }

    private static void Answer(UrlPromptAnswer answer)
    {
        Ask? head;
        lock (Lock) head = Waiting.Count > 0 ? Waiting.Dequeue() : null;
        head?.Done.TrySetResult(answer);
    }

    /// <summary>Tests: the waiting links' hosts, and an answer for the first.</summary>
    internal static IReadOnlyList<string> WaitingHosts()
    {
        lock (Lock) return Waiting.Select(a => a.Host).ToList();
    }

    internal static void AnswerForTests(UrlPromptAnswer answer) => Answer(answer);
}
