// SPDX-License-Identifier: MIT
using System.Text.Json;
using Xunit;

namespace Kiln;

// A character's own file that could not be read for a moment (a virus scan or a sync holding it) was taken as empty and
// kept as what the file holds: the next change was merged onto nothing and written, and the write after it put that over
// the .prev copy too, so every other mod's data of the character was gone.
public sealed class CharacterSidecarUnreadableTests
{
    private static Dictionary<string, Dictionary<string, JsonElement?>> Change(string mod, string key, string json) =>
        new(StringComparer.Ordinal) { [mod] = new(StringComparer.Ordinal) { [key] = JsonDocument.Parse(json).RootElement.Clone() } };

    [Fact]
    public void A_character_file_held_by_another_program_is_not_written_over_with_the_change_alone()
    {
        using var h = new InstanceHarness();
        var id = Guid.NewGuid();
        var path = CharacterSidecar.PathOf(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{"format":1,"revision":3,"mods":{"other-mod":{"level":12}}}""");

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => CharacterSidecar.Apply(id, 4, Change("kiln-gives", "given", "[]"), null));
        CharacterSidecar.Apply(id, 5, Change("kiln-gives", "given", "[\"a\"]"), null);
        CharacterSidecar.Apply(id, 6, Change("kiln-gives", "given", "[\"b\"]"), null);

        var mods = CharacterSidecar.Load(id).Mods;
        Assert.Equal("12", mods["other-mod"]["level"]);
        Assert.Equal("[\"b\"]", mods["kiln-gives"]["given"]);
    }

    // A scan holds a file for a moment only: the visit does not start without the character's data.
    [Fact]
    public void A_character_file_held_for_a_moment_is_waited_for()
    {
        using var h = new InstanceHarness();
        var id = Guid.NewGuid();
        var path = CharacterSidecar.PathOf(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{"format":1,"revision":3,"mods":{"other-mod":{"level":12}}}""");

        var scan = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var ends = new Thread(() => { Thread.Sleep(100); scan.Dispose(); });
        ends.Start();
        var read = CharacterSidecar.Load(id);
        ends.Join();

        Assert.Equal(3, read.Revision);
        Assert.Equal("12", read.Mods["other-mod"]["level"]);
    }
}
