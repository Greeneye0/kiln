// SPDX-License-Identifier: MIT
using System.Reflection;
using Kiln;
using Xunit;

namespace ModValuesTests;

// One offer goes out for each stream. While another program held the character's file (a virus scan, a sync), that one was
// empty: the values the character carries stayed out of the visit.
public sealed class HeldFileOfferTests
{
    [Fact]
    public void The_carried_values_are_offered_once_the_held_file_can_be_read()
    {
        var root = KilnPaths.Root;
        var rootOf = typeof(KilnPaths).GetProperty("Root")!;
        var mine = Path.Combine(AppContext.BaseDirectory, "held-offer", Guid.NewGuid().ToString("N"));
        var toServer = typeof(ModValuesStream).GetField("ToLocalServer", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        int Sent() => ((System.Collections.IEnumerable)toServer).OfType<ModValuesWire.CarryOfferPart>().Count();
        try
        {
            rootOf.SetValue(null, mine);
            var character = new CharacterKey(1, Guid.NewGuid());
            var path = CharacterSidecar.PathOf(character.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, """
                {"format":1,"revision":3,"mods":{"fish":{"mod-values.carried.v1":{"schema":1,"partitionRevision":"3","entries":{"cx":{"raw":"40","valueRevision":"3","definitionVersion":1,"kind":"experience","scale":0,"carryEpoch":1}}}}}}
                """);
            var before = Sent();
            var hello = new ServerSession(character, Guid.NewGuid(), DateTime.UtcNow).Hello();
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                ModValuesClient.OnHello(hello, null);
                ModValuesClient.OfferHeld();
                Assert.Equal(before, Sent());
            }
            Assert.True(SpinWait.SpinUntil(() => { ModValuesClient.OfferHeld(); return Sent() > before; }, TimeSpan.FromSeconds(10)));
            ModValuesClient.OfferHeld();
            Assert.Equal(before + 1, Sent());  // once
        }
        finally
        {
            ModValuesClient.Clear();
            rootOf.SetValue(null, root);
            if (Directory.Exists(mine)) Directory.Delete(mine, true);
        }
    }
}
