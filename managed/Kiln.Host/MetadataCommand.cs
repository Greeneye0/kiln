// SPDX-License-Identifier: MIT
namespace Kiln.Host;

// A local control file may request a fresh read while the menu is closed. Keep the work off the step and
// coalesce ordinary page refreshes in the existing reader. A second explicit request receives its own reply.
internal sealed class MetadataCommand
{
    private int _busy;

    internal void Start(string[] args, Func<string?, Task<MetadataRefreshResult>>? reader, Action<bool, string, object?> reply)
    {
        if (args.Length != 2 || args[1].Length == 0 || args[1] != "--all" &&
            (args[1].StartsWith('-') || args[1].Any(c => char.IsWhiteSpace(c) || char.IsControl(c))))
        {
            reply(false, "Use refresh-metadata <id> or refresh-metadata --all.", null);
            return;
        }
        if (reader is null)
        {
            reply(false, "Installed Mods metadata is unavailable on this host.", null);
            return;
        }
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            reply(false, "An Installed Mods refresh is already running. Try again when it finishes.", null);
            return;
        }

        var id = args[1] == "--all" ? null : args[1];
        _ = Task.Run(async () =>
        {
            MetadataRefreshResult? result = null;
            string message;
            try
            {
                result = await reader(id).ConfigureAwait(false);
                message = result.Summary;
            }
            catch (Exception e) { message = $"Installed Mods refresh failed ({e.GetType().Name})."; }
            finally { Volatile.Write(ref _busy, 0); }
            reply(result?.Ok == true, message, result);
        });
    }
}
