// SPDX-License-Identifier: MIT
using System.IO.Compression;
using Kiln.TestKit;

// This project deliberately has no reference to any provider or consumer assembly.
var root = args.Single();
static void Check(bool ok, string failure)
{
    if (!ok) throw new InvalidOperationException(failure);
}

foreach (var side in new[] { HarnessSide.DedicatedServer, HarnessSide.HostingClient })
foreach (var variant in new[] { "answer", "empty" })
{
    using var kiln = new KilnHarness(new KilnHarnessOptions
    {
        CommunityLibraries = true, Side = side, WaitForWorldRunning = true,
    });
    kiln.LoadLibraryPackage(Path.Combine(root, "shop-1.0.0.kiln"));
    kiln.LoadLibraryPackage(Path.Combine(root, "guild-1.0.0.kiln"));
    kiln.LoadFolder(Path.Combine(root, variant));
    kiln.Step(2);
    Check(kiln.HasLog("Shop cannot quote") && !kiln.HasLog("Shop quote ="), "Called before world confirmation");
    kiln.ReportWorldRunning();
    kiln.Step();
    Check(!kiln.World.Loaded && !kiln.HasLog("Guild saw"), "Ran before the game callback completed");
    kiln.Step(2);
    Check(kiln.World.Loaded, "World did not open");
    if (variant == "answer")
    {
        Check(kiln.FindLogs("Shop quote = 45 gold").Count == 1, "Missing modified test answer");
        Check(kiln.FindLogs("Guild saw 45 gold").Count == 1, "Missing final test notice");
    }
    else
    {
        Check(kiln.HasLog("Shop cannot quote. The provider declined this request."), "A missing reply must reject");
        Check(!kiln.HasLog("Shop quote =") && !kiln.HasLog("Guild saw"), "Fabricated success");
    }
    Console.WriteLine($"PASS {side} {variant}");
}

using (var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true }))
{
    var shop = kiln.LoadLibraryPackage(Path.Combine(root, "shop-1.0.0.kiln"));
    kiln.LoadFolder(Path.Combine(root, "old"));
    try { kiln.Step(); throw new InvalidOperationException("Ignored the simulated package version"); }
    catch (ModLoadException)
    {
        Check(shop.Error?.Contains("needs market ^2.3, found market 1.9.0", StringComparison.Ordinal) == true,
            "Expected a version conflict, got " + shop.Error);
        Check(!kiln.HasLog("Shop quote ="), "Shop got a reply despite the version mismatch");
        Console.WriteLine("PASS simulated package version checked separately from public member version");
    }
}

var path = Path.Combine(root, "answer");
using (var kiln = new KilnHarness())
{
    kiln.LoadFolder(path);
    try { kiln.Step(); throw new InvalidOperationException("Loaded a test provider without opt-in"); }
    catch (ModLoadException) { Console.WriteLine("PASS ordinary harness refused test provider"); }
}

using (var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true }))
{
    var zip = Path.Combine(root, "negative-control.kiln");
    ZipFile.CreateFromDirectory(path, zip);
    try { kiln.LoadLibraryPackage(zip); throw new InvalidOperationException("Accepted a repackaged test provider"); }
    catch (InvalidDataException e) when (e.Message.Contains("loose TestKit folder", StringComparison.Ordinal))
    {
        Console.WriteLine("PASS repackaged test provider refused");
    }
    finally { File.Delete(zip); }
}
