// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class QuoteReminderMod : Mod
{
    private LibrarySubscription? _quotes;

    public override void OnLoad()
    {
        _quotes = Context.Libraries.Subscribe(Market.Api.Quoted, OnQuoted);
    }

    private void OnQuoted(long price)
    {
        var status = Context.Libraries.Post(Context.Libraries.World, _ =>
        {
            Log.Info($"Reminder = {price} gold");
            _quotes?.Dispose();
        });
        if (status == LibraryStatus.Success) Log.Info($"Queued quote of {price} gold");
        else Log.Info($"Could not queue the reminder. {status}");
    }
}
