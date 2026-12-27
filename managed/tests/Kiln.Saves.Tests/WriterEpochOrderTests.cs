// SPDX-License-Identifier: MIT
// The writer takes a queued staging before a queued confirmation (a save's next staging should not wait). Across a world
// change that let the next world's staging run before the last world's confirmation (its world closed while the disk was
// slow, past the drain's wait); SidecarFiles then met the older world again and forgot what it kept of the new one, so a
// staging whose write had failed was not written late by its confirmation.
using System.Reflection;
using Xunit;

namespace Kiln;

public class WriterEpochOrderTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;

    private static SaveWriter.StageJob Staging(int epoch) => new()
    {
        Epoch = epoch, Root = "root", WorldId = "w", Gen = 1, Reason = SaveReason.Autosave, Late = false, Snapshot = false,
        Bundles = [], CreatedUnixMs = 0, Kiln = "test",
    };

    private static SaveWriter.CommitJob Confirmation(int epoch) => new()
    {
        Epoch = epoch, Root = "root", WorldId = "w", Rev = 1, Unix = 1, Reason = SaveReason.Autosave, Prune = false,
    };

    private static SaveWriter.Job? TakeNext(SaveWriter w, SaveWriter.StageJob stage, SaveWriter.CommitJob commit)
    {
        ((List<SaveWriter.StageJob>)typeof(SaveWriter).GetField("_stages", Hidden)!.GetValue(w)!).Add(stage);
        ((Queue<SaveWriter.Job>)typeof(SaveWriter).GetField("_others", Hidden)!.GetValue(w)!).Enqueue(commit);
        return (SaveWriter.Job?)typeof(SaveWriter).GetMethod("TakeNext", Hidden)!.Invoke(w, [false]);
    }

    [Fact]
    public void The_last_worlds_confirmation_goes_before_the_next_worlds_staging()
    {
        var commit = Confirmation(1);
        Assert.Same(commit, TakeNext(new SaveWriter(), Staging(2), commit));
    }

    [Fact]
    public void Within_one_world_a_staging_still_goes_before_a_confirmation()
    {
        var stage = Staging(1);
        Assert.Same(stage, TakeNext(new SaveWriter(), stage, Confirmation(1)));
    }

    [Fact]
    public void A_file_written_in_between_does_not_hide_the_last_worlds_confirmation()
    {
        var w = new SaveWriter();
        var file = new SaveWriter.FileJob { Epoch = 0, Root = "", WorldId = "w", What = "character sidecar", Work = () => default };
        ((Queue<SaveWriter.Job>)typeof(SaveWriter).GetField("_others", Hidden)!.GetValue(w)!).Enqueue(file);
        var stage = Staging(2);
        var commit = Confirmation(1);
        Assert.Same(file, TakeNext(w, stage, commit));
        var next = typeof(SaveWriter).GetMethod("TakeNext", Hidden)!;
        Assert.Same(commit, next.Invoke(w, [false]));
        Assert.Same(stage, next.Invoke(w, [false]));
    }
}
