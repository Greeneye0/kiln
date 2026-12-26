// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class AudioFakeTests
{
    [Fact]
    public void Audio_is_scoped_to_the_test_and_can_refuse_one_layer()
    {
        using var h = new KilnHarness();
        h.Step();
        using var audio = new FakeAudio();
        h.Run(() =>
        {
            var first = new SoundId(Guid.NewGuid());
            var second = new SoundId(Guid.NewGuid());
            using var hold = Audio.HoldGameMusic(.2f);
            Assert.Equal(.2f, Audio.GameMusic.Volume);
            audio.Refused = second;
            using var group = Audio.PlayGroup([new(first), new(second)]);
            Assert.Equal(group.Layers[1], group.Failure!.Handle);
            Assert.Equal(SoundEndReason.Refused, group.Failure.Reason);
            Assert.False(Sound.IsPlaying(group.Layers[0]));
        });
        Assert.False(Audio.GameMusic.Held);
    }
}
