// SPDX-License-Identifier: MIT
// Compile against the public kit. No mod or private host project is a reference.
using System.IO.Compression;
using Kiln.TestKit;

var packages = Path.GetFullPath(args.Single());
string Package(string id, string? root = null) =>
    Directory.EnumerateFiles(root ?? packages, id + "-*.kiln").Single();
static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

foreach (var side in new[] { HarnessSide.DedicatedServer, HarnessSide.HostingClient })
{
    // These five archives are the files actually placed by profile activation.
    var installed = Path.Combine(packages, "installed");
    using (var kit = new KilnHarness(new() { CommunityLibraries = true, Side = side, WaitForWorldRunning = true }))
    {
        foreach (var id in new[] { "shop", "ledger", "guild", "loyalty", "market" })
            kit.LoadLibraryPackage(Package(id, installed));
        kit.Step(2);
        Check(!kit.HasLog("Shop quote =") && !kit.HasLog("Guild saw"), "A quote escaped before the world");
        kit.ReportWorldRunning();
        kit.Step(3);
        foreach (var message in new[] { "Shop quote = 85 gold", "Ledger saw 85 gold", "Guild saw 85 gold" })
            Check(kit.FindLogs(message).Count == 1, "Missing or duplicated " + message);
        kit.Reload(kit.Mod("market"));
        kit.Step(3);
        Check(kit.FindLogs("Shop quote = 85 gold").Count == 2, "Missing single provider cascade");
        Console.WriteLine($"PASS {side} placed archives, ordered price, final listeners and cascade");
    }

    using (var kit = new KilnHarness(new() { CommunityLibraries = true, Side = side }))
    {
        kit.LoadLibraryPackage(Package("firstquote"));
        kit.LoadLibraryPackage(Package("ledger"));
        kit.LoadLibraryPackage(Package("shop"));
        kit.LoadLibraryPackage(Package("market"));
        kit.Step(3);
        var guild = kit.LoadLibraryPackage(Package("guild"));
        kit.Step(2);
        var loyalty = kit.LoadLibraryPackage(Package("loyalty"));
        kit.Step(2);
        kit.Reload(kit.Mod("firstquote"));
        kit.Step(2);
        kit.Unload(guild);
        kit.Step(2);
        kit.Unload(loyalty);
        kit.Step(16);
        Check(kit.FindLogs("First quote =").Select(l => l.Text).SequenceEqual(["First quote = 100 gold", "First quote = 85 gold"]),
            "Disposing a listener must affect exactly its generation");
        Check(kit.FindLogs("Ledger saw").Select(l => l.Text).SequenceEqual(new[] { 100, 95, 85, 90, 100 }.Select(n => $"Ledger saw {n} gold")),
            "Incorrect update sequence or stale watcher resurrection");
        Console.WriteLine($"PASS {side} one-shot and persistent listeners across hot joins and unloads");
    }

    using (var kit = new KilnHarness(new() { CommunityLibraries = true, Side = side }))
    {
        var extracted = Path.Combine(kit.KilnDirectory, "travel-folder");
        ZipFile.ExtractToDirectory(Package("travel"), extracted);
        kit.LoadLibraryPackage(Package("timetable"));
        kit.LoadLibraryPackage(Package("dungeon"));
        kit.LoadFolder(extracted);
        kit.Step(5);
        Check(kit.HasLog("Ferry board. Delver denied"), "Decision did not reject the delver");
        Check(kit.FindLogs("Ferry arrived at").Single().Text == "Ferry arrived at travel:harbor",
            "An ineligible passenger arrived, or a deferred fact was lost");
        Console.WriteLine($"PASS {side} mixed folder and archive, decision and next-turn notice");
    }
}

foreach (var side in new[] { HarnessSide.JoinedClient, HarnessSide.HostingClient })
{
    using var kit = new KilnHarness(new() { CommunityLibraries = true, Side = side });
    kit.LoadLibraryPackage(Package("chime"));
    kit.LoadLibraryPackage(Package("clockbook"));
    kit.Step(4);
    Check(kit.FindLogs("Joined client clock reads").Count == (side == HarnessSide.JoinedClient ? 1 : 0),
        "Client-only clock ran in the wrong role");
    Console.WriteLine($"PASS {side} client clock role");
}

using (var kit = new KilnHarness(new() { CommunityLibraries = true }))
{
    kit.LoadLibraryPackage(Package("ledger"));
    kit.Step(3);
    Check(kit.HasLog("Ledger works without prices") && kit.HasLog("Ledger tick active"), "Lost the optional base");
    Console.WriteLine("PASS optional provider absent");
}

using (var kit = new KilnHarness())
{
    var folder = Path.Combine(kit.KilnDirectory, "disabled");
    ZipFile.ExtractToDirectory(Package("market"), folder);
    kit.LoadFolder(folder);
    try { kit.Step(); throw new InvalidOperationException("Disabled host accepted a package"); }
    catch (ModLoadException) { Console.WriteLine("PASS unqualified host refused the provider"); }
}
