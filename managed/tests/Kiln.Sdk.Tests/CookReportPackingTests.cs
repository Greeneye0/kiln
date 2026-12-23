// SPDX-License-Identifier: MIT
// A mod that ships its cooked files ships the cook's reports with them. A report written before 0.2.0-dev.33.28 names folders of
// the computer that cooked it, the account's name among them: KilnPack takes them out of the packed copy.
using System.IO.Compression;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.SdkTests;

public sealed class CookReportPackingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("kiln-report-pack-").FullName;

    public void Dispose()
    {
        // Windows deletes no file that is marked read-only.
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, true);
    }

    private void Write(string file, string text)
    {
        var path = Path.Combine(_root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private Dictionary<string, string> Pack()
    {
        foreach (var name in new[] { "Kiln.Api", "Kiln.Sdk" })
            Write($"managed/{name}/{name}.csproj",
                """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        Write("mod/Mod.csproj", $"""
            <Project>
              <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <AssemblyName>PackStub</AssemblyName>
                <KilnRepoMode>true</KilnRepoMode>
                <KilnRepoRoot>{_root}/</KilnRepoRoot>
                <KilnModApiVersion>0.2</KilnModApiVersion>
                <KilnWrites>false</KilnWrites>
                <KilnPrograms>false</KilnPrograms>
                <KilnPackExclude>art/**</KilnPackExclude>
              </PropertyGroup>
              <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
              <Import Project="{Path.Combine(AppContext.BaseDirectory, "Kiln.Mod.targets")}" />
              <Target Name="KilnManifest">
                <PropertyGroup>
                  <KilnResolvedModId>pack-stub</KilnResolvedModId>
                  <KilnResolvedModVersion>1.2.3</KilnResolvedModVersion>
                </PropertyGroup>
              </Target>
            </Project>
            """);
        var (code, output) = StubMsBuild.Run(Path.Combine(_root, "mod", "Mod.csproj"), "-restore", "-t:KilnPack",
            $"-p:_KilnTasksDir={AppContext.BaseDirectory}");
        Assert.True(code == 0, output);
        using var zip = ZipFile.OpenRead(Assert.Single(Directory.GetFiles(_root, "*.kiln", SearchOption.AllDirectories)));
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in zip.Entries)
        {
            using var reader = new StreamReader(e.Open());
            files[e.FullName.Replace('\\', '/')] = reader.ReadToEnd();
        }
        return files;
    }

    private const string OldLinux = """
        {
          "recipe": "/home/somebody/mods/My Horse/assets/cook.json",
          "recipe_sha256": "abc",
          "ok": true,
          "game": { "kfc": "/home/somebody/.steam/steamapps/common/Enshrouded/enshrouded.kfc", "version": "1" },
          "native": { "path": "/home/somebody/.cache/kiln/cook-tools/1f/kiln-soundcook", "version": "1" },
          "sources": { "../audio/a.wav": "def" },
          "outputs": [ { "file": "cooked/a.bin", "size": 3, "sha256": "123" } ],
          "manifest": { "file": "/home/somebody/mods/My Horse/assets/assets.json", "missing": [] },
          "steps": [ { "warnings": [ "clip a: it will pop", "[Errno 2] No such file: '/home/somebody/art/a.png'" ] } ]
        }
        """;

    private const string OldWindows = """
        { "recipe": "C:\\Users\\Some Body\\mods\\horse\\impact\\cook.json", "game": { "kfc": "D:\\Steam\\Enshrouded\\enshrouded.kfc" },
          "warnings": [ "not in C:\\Users\\Some Body\\AppData\\Local\\x" ], "ok": true }
        """;

    // folders that are no home folder and still say who or where: a drive, a share, a disk mounted under the account's name
    private const string OldDrive = """
        { "recipe": "D:\\Clients\\Secret\\horse\\assets\\cook.json", "game": { "kfc": "\\\\nas\\games\\Enshrouded\\enshrouded.kfc" },
          "warnings": [ "No such file: 'd:\\\\Clients\\\\Secret\\\\horse\\\\models\\\\a.glb'", "not in \\\\nas\\games\\Enshrouded\\enshrouded.kfc", "D:\\Clients\\Secret\\horse-art\\x" ] }
        """;

    private const string OldDisk = """
        { "recipe": "/run/media/somebody/disk/horse/assets/cook.json", "warnings": [ "/run/media/somebody/disk/horse/models/a.glb: too big" ] }
        """;

    private const string Clean = """{ "recipe": "assets/cook.json",   "game": { "kfc": "enshrouded.kfc" }, "ok": true }""";

    [Fact]
    public void The_packed_reports_name_no_folder_of_a_computer()
    {
        Write("mod/assets/cooked/cook-report.json", OldLinux);
        Write("mod/assets/cooked/impact/cook-report.json", OldWindows);
        Write("mod/assets/cooked/cook-report.looks.json", Clean);
        Write("mod/assets/cooked/cook-report.soundcook.json", OldDrive);
        Write("mod/assets/cooked/cook-report.modelcook.json", OldDisk);
        File.SetAttributes(Path.Combine(_root, "mod/assets/cooked/cook-report.modelcook.json"), FileAttributes.ReadOnly);
        Write("mod/assets/cooked/a.report.json", """{ "bin": "cooked/a.bin", "warnings": [ "/home/somebody/art/a.glb: too big" ] }""");
        Write("mod/assets/cooked/a.bin", "abc");
        Write("mod/content/notes.json", """{ "from": "/home/somebody/x" }""");

        var files = Pack();

        var linux = JsonNode.Parse(files["assets/cooked/cook-report.json"])!;
        Assert.Equal("assets/cook.json", (string?)linux["recipe"]);
        Assert.Equal("enshrouded.kfc", (string?)linux["game"]!["kfc"]);
        Assert.Equal("kiln-soundcook", (string?)linux["native"]!["path"]);
        Assert.Equal("assets/assets.json", (string?)linux["manifest"]!["file"]);
        Assert.Equal("[Errno 2] No such file: '~/art/a.png'", (string?)linux["steps"]![0]!["warnings"]![1]);
        Assert.Equal("clip a: it will pop", (string?)linux["steps"]![0]!["warnings"]![0]);
        // what a cook reads again to know whether it is due stays as it was
        Assert.Equal(("abc", "def", "123"), ((string?)linux["recipe_sha256"], (string?)linux["sources"]!["../audio/a.wav"], (string?)linux["outputs"]![0]!["sha256"]));
        var windows = JsonNode.Parse(files["assets/cooked/impact/cook-report.json"])!;
        Assert.Equal(("impact/cook.json", "enshrouded.kfc"), ((string?)windows["recipe"], (string?)windows["game"]!["kfc"]));
        Assert.Equal("not in ~\\AppData\\Local\\x", (string?)windows["warnings"]![0]);
        Assert.DoesNotContain("somebody", files["assets/cooked/cook-report.json"]);
        Assert.DoesNotContain("somebody", files["assets/cooked/a.report.json"]);
        Assert.DoesNotContain("Some Body", files["assets/cooked/impact/cook-report.json"]);
        var drive = JsonNode.Parse(files["assets/cooked/cook-report.soundcook.json"])!;
        Assert.Equal(("assets/cook.json", "enshrouded.kfc"), ((string?)drive["recipe"], (string?)drive["game"]!["kfc"]));
        Assert.Equal(new[] { @"No such file: 'models\\a.glb'", "not in <game>/enshrouded.kfc", @"D:\Clients\Secret\horse-art\x" },
            drive["warnings"]!.AsArray().Select(w => (string?)w));
        Assert.Equal("models/a.glb: too big", (string?)JsonNode.Parse(files["assets/cooked/cook-report.modelcook.json"])!["warnings"]![0]);
        // a clean report and every other file are packed byte for byte, and the author's own files are not written
        Assert.Equal(Clean, files["assets/cooked/cook-report.looks.json"]);
        Assert.Equal("""{ "from": "/home/somebody/x" }""", files["content/notes.json"]);
        Assert.Equal(OldLinux, File.ReadAllText(Path.Combine(_root, "mod/assets/cooked/cook-report.json")));
    }

    [Fact]
    public void A_report_that_does_not_read_is_packed_as_it_is_with_a_warning()
    {
        Write("mod/assets/cooked/cook-report.json", "not json /home/somebody");
        Assert.Equal("not json /home/somebody", Pack()["assets/cooked/cook-report.json"]);
    }
}
