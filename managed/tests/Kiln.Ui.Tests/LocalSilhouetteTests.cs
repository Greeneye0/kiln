// SPDX-License-Identifier: MIT
// The local silhouette (api-appearance S): held with no public surface. A faint copy of the local player's animated pose drawn while the
// body is hidden needs the hidden body's evaluated pose and skin palette, a material-independent mask drawn from them, a per-frame match of
// the local body and scene occlusion, and none of these is proved. A call that could only throw would be permanent API debt, so this
// release has no Ui.World.LocalSilhouette, no capability constant and no ui.local_silhouette row; ui.self_invisible is unchanged.
using Xunit;
using Kiln;

namespace LocalSilhouetteTestSuite;

public sealed class LocalSilhouetteTests
{
    [Fact]
    public void The_local_silhouette_is_not_in_the_api()
    {
        Assert.Null(typeof(Ui.World).GetMethod("LocalSilhouette"));
        Assert.Null(typeof(Ui.World).GetField("LocalSilhouetteCapability"));
        Assert.Null(typeof(Ui).Assembly.GetType("Kiln.LocalSilhouettes"));
    }
}
