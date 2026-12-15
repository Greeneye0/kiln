// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

public sealed class LateFailure : Mod
{
    public override void OnLoad()
    {
        Context.Libraries.Subscribe(Market.Api.Quoted, OnPrice);
        Log.Info("Final participant staging");
        if (Context.Info.Version == "1.0.1")
            throw new InvalidOperationException("fixture-private-user-data");
    }

    private void OnPrice(long price) => Log.Info($"Final participant observed {price}");
}
