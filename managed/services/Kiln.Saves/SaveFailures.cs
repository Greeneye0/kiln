// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Mod data that could not be saved: the memory warning when the heap or the machine ran out, and one sentence on
/// screen (Kiln.Ui draws it; a dedicated server has no screen), once until saves work again. Never throws: it is called
/// from the save paths' own catch blocks.</summary>
internal static class SaveFailures
{
    private static int _shown;
    private static volatile bool _sinceLastSave;

    internal static void Failed(Exception? why = null)
    {
        _sinceLastSave = true;
        try
        {
            if (MemoryWarning.Thrown(why) is { } line) SavesRuntime.Log(LogLevel.Warn, line);
            if (Interlocked.Exchange(ref _shown, 1) == 0) PackageFileNotices.Pending.Enqueue(KilnText.T("saves.not_saved"));
        }
        catch (Exception)  // whatever it is: one caller is an unmanaged callback, where an exception ends the game
        {
            Volatile.Write(ref _shown, 0);  // not said: the next failure says it
        }
    }

    /// <summary>A world save went through. With no failure since the one before, the next failure is said again.</summary>
    internal static void Saved()
    {
        if (!_sinceLastSave) Volatile.Write(ref _shown, 0);
        _sinceLastSave = false;
    }

    internal static void Reset() => (_shown, _sinceLastSave) = (0, false);
}
