// SPDX-License-Identifier: MIT
// Kiln's own services in a mod with a libraries contract (0.2.0-dev.33.27): an effect library, its user, the warning about
// an older Kiln (KILN044), and another mod's DLL, which stays refused.
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.SdkTests;

public sealed partial class LibraryGameFunctionTests
{
    private const string PlayShape = """
        "kind": "call", "role": "authority", "thread": "serverTick", "scope": "world", "effect": "query",
        "input": { "fields": [ { "name": "effect", "type": "text", "maxBytes": 64 }, { "name": "x", "type": "f32" },
          { "name": "y", "type": "f32" }, { "name": "z", "type": "f32" }, { "name": "look", "type": "text", "maxBytes": 256 } ] },
        "output": "bool", "units": "played"
        """;

    private static string SparksJson(string? kiln) => $$"""
        {
          "id": "sparks", "version": "1.0.0", "apiVersion": "0.2.63", "side": "both", "clients": "mod", "gate": 1, "entryAssembly": "Sparks.dll",
          {{(kiln is null ? "" : $"\"dependencies\": {{ \"kiln\": \"{kiln}\" }},")}}
          "libraries": { "format": 1, "binding": 1, "provides": [ { "name": "api.play", "version": "1.0.0", {{PlayShape}} } ] }
        }
        """;

    private static string SparksUserJson(string? kiln) => $$"""
        {
          "id": "sparks-user", "version": "1.0.0", "apiVersion": "0.2.63", "side": "server", "clients": "none", "gate": 1, "entryAssembly": "SparksUser.dll",
          "dependencies": { {{(kiln is null ? "" : $"\"kiln\": \"{kiln}\", ")}}"sparks": "^1.0" },
          "libraries": { "format": 1, "binding": 1, "uses": [ { "id": "sparks:api.play", "major": 1, "range": "^1.0", {{PlayShape}} } ] }
        }
        """;

    private const string SparksCode = """
        using Kiln;
        using Kiln.Contracts;

        public sealed class SparksMod : Mod
        {
            public override void OnLoad() => Context.Libraries.Provide(Sparks.Api.Play, ask =>
            {
                Vfx.PlayAt(VfxId.Named(Context, ask.effect), new WorldPosition(ask.x, ask.y, ask.z));
                return LibraryAnswer<bool>.Accept(true);
            });
        }
        """;

    private const string SparksUserCode = """
        using Kiln;
        using Kiln.Contracts;

        public sealed class SparksUserMod : Mod
        {
            public override void OnLoad()
            {
                var play = Context.Libraries.Bind(Sparks.Api.Play);
                Context.Tick.Pre += (in TickInfo _) =>
                {
                    if (!Hooks.Available || World.Transform(Players.All[0].Entity) is not { } at) return;
                    Vfx.PlayAt(VfxId.Named("sparks", "burst"), at.Position);
                    play.TryCall(Context.Libraries.World, ("burst", 1f, 2f, 3f, "size=2"));
                };
            }
        }
        """;

    private static string Service(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, name + ".dll");
        Assert.True(File.Exists(path), path);
        return path;
    }

    private string BuildMod(string subDir, string id, string assembly, string json, string code, string? contract, params string[] references)
    {
        var (exit, output) = Generate(json, id, contract, subDir);
        Assert.True(exit == 0, output);
        var dir = Path.Combine(_dir, subDir);
        var source = Path.Combine(dir, assembly + "Mod.cs");
        File.WriteAllText(source, code);
        (exit, output) = CompileAssembly(dir, assembly, [Path.Combine(dir, id + ".g.cs"), source], references);
        Assert.True(exit == 0, output);
        return Path.Combine(dir, "bin", "Debug", "net10.0", assembly + ".dll");
    }

    [Fact]
    public void AnEffectLibraryAndItsUserBuildPackAndPassTheChecker()
    {
        var library = BuildMod("sparks", "sparks", "Sparks", SparksJson(">=0.2.0-dev.33.27"), SparksCode, null, Service("Kiln.Vfx"));
        Assert.Contains("Kiln.Vfx", AssemblyReferencesOf(library));
        Assert.DoesNotContain("KILN04", RunManifestAndPackCheck(Path.Combine(_dir, "sparks"), "sparks", library, expectSuccess: true));

        string[] services = ["Kiln.Vfx", "Kiln.World", "Kiln.Players", "Kiln.Hooks"];
        var user = BuildMod("sparks-user", "sparks-user", "SparksUser", SparksUserJson(">=0.2.0-dev.33.27"), SparksUserCode,
            Path.Combine(_dir, "sparks", "sparks.contract.json"), [.. services.Select(Service)]);
        Assert.Empty(services.Except(AssemblyReferencesOf(user)));
        Assert.DoesNotContain("KILN04", RunManifestAndPackCheck(Path.Combine(_dir, "sparks-user"), "sparks-user", user, expectSuccess: true));

        // The checker the launcher runs before it installs a set. It is not part of this project's build: without it here the
        // pair is checked by Kiln.Host.Tests (LibraryKilnServicesTests) only.
        if (FindLibraryCheckDll() is not { } checker) return;
        var pack = new[] { "sparks", "sparks-user" }.ToDictionary(id => id, id =>
        {
            // the tree's own version is below 33.27 until that release is made, so the packages checked here ask for none
            var stage = Path.Combine(_dir, id, "stage");
            var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(stage, "kiln.mod.json")))!;
            manifest["dependencies"]!.AsObject().Remove("kiln");
            File.WriteAllText(Path.Combine(stage, "kiln.mod.json"), manifest.ToJsonString());
            return PackKiln(stage, Path.Combine(_dir, id + "-1.0.0.kiln"));
        });
        var (exit, output) = RunChecker(checker, null, JsonSerializer.Serialize(new
        {
            format = 1, mode = "server", order = pack.Keys,
            files = pack.Select(p => new { id = p.Key, version = "1.0.0", path = p.Value, archiveSha256 = Sha256File(p.Value) }),
        }));
        Assert.True(exit == 0, output);
        Assert.True(JsonNode.Parse(output)!["accepted"]!.GetValue<bool>(), output);
    }

    [Fact]
    public void TheOlderKilnWarningNamesTheLineToAddAndGoesWithIt()
    {
        var library = BuildMod("old", "sparks", "Sparks", SparksJson(null), SparksCode, null, Service("Kiln.Vfx"));
        var dir = Path.Combine(_dir, "old");
        string Check(string? kiln)
        {
            File.WriteAllText(Path.Combine(dir, "kiln.mod.json"), SparksJson(kiln));
            return RunManifestAndPackCheck(dir, "sparks", library, expectSuccess: true);
        }
        const string line = "Set this in \"dependencies\" in kiln.mod.json: \"kiln\": \">=0.2.0-dev.33.27\"";
        var none = Check(null);
        Assert.Contains("warning KILN044: sparks has a libraries contract and uses Kiln.Vfx. Kiln before 0.2.0-dev.33.27 refuses to load such a mod.", none);
        Assert.Contains(line, none);
        foreach (var admits in new[] { ">=0.2.0-dev.33.26", ">=0.2.0", "^0.2", "*", ">=0.2.0-dev.33.27 || 0.2.0-dev.32" })
        {
            var output = Check(admits);
            Assert.Contains($"\"kiln\": \"{admits}\" still allows one", output);
            Assert.Contains(line, output);
        }
        foreach (var enough in new[] { ">=0.2.0-dev.33.27", ">=0.2.0-dev.33.28 <2", ">=1.0" })
            Assert.DoesNotContain("KILN044", Check(enough));
    }

    [Fact]
    public void AnotherModsAssemblyStaysRefusedByTheBuild()
    {
        var other = Path.Combine(_dir, "acme");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "Acme.cs"), "public static class Acme { public static int Price => 1; }");
        var (exit, output) = CompileAssembly(other, "AcmeMarket", [Path.Combine(other, "Acme.cs")]);
        Assert.True(exit == 0, output);

        var code = SparksCode.Replace("LibraryAnswer<bool>.Accept(true)", "LibraryAnswer<bool>.Accept(Acme.Price > 0)");
        var library = BuildMod("clr", "sparks", "Sparks", SparksJson(">=0.2.0-dev.33.27"), code, null, Service("Kiln.Vfx"),
            Path.Combine(other, "bin", "Debug", "net10.0", "AcmeMarket.dll"));
        output = RunManifestAndPackCheck(Path.Combine(_dir, "clr"), "sparks", library, expectSuccess: false);
        Assert.Contains("KILN042", output);
        Assert.Contains("cannot reference CLR assembly AcmeMarket. Use generated keys or a separate required adapter.", output);
    }
}
