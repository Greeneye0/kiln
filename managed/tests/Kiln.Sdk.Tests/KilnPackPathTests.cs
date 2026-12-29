// SPDX-License-Identifier: MIT
// KilnPack's zip folder (0.2.0-dev.32.17, Kiln Shaper's M8 report): KilnPackageOutputPath's default was made from the relative
// OutDir while the project was evaluated, so it resolved against the shell's folder: `dotnet build -t:KilnPack /abs/Mod.csproj`
// from anywhere but the project folder wrote <shell folder>/bin/Release/<id>-<version>.zip. The zip now goes next to the
// project's own output folder, and a relative KilnPackageOutputPath is relative to the project folder, wherever the build runs
// from. Kiln.Mod.targets runs on a stub project (its Build and KilnManifest stand in for the compiler and the manifest task).
using System.IO.Compression;
using Xunit;

namespace Kiln.SdkTests;

public sealed class KilnPackPathTests
{
    private static string Targets => Path.Combine(AppContext.BaseDirectory, "Kiln.Mod.targets");

    /// <summary>A mod project in <c>&lt;root&gt;/mod</c> with a built output folder (relative OutDir, as Microsoft.NET.Sdk sets
    /// it), packed from <c>&lt;root&gt;/elsewhere</c> by its absolute path. Returns every zip under the root afterwards.</summary>
    private static (int Code, string Output, string Mod, string Elsewhere, string[] Zips) Pack(string root, params string[] args) =>
        PackWith(root, "", "<Target Name=\"Build\" />", args);

    /// <summary><see cref="Pack"/> with <paramref name="items"/> before the SDK's targets and <paramref name="build"/> as the
    /// stub's Build target.</summary>
    private static (int Code, string Output, string Mod, string Elsewhere, string[] Zips) PackWith(string root, string items, string build,
        params string[] args)
    {
        var mod = Path.Combine(root, "mod");
        var elsewhere = Path.Combine(root, "elsewhere");
        Directory.CreateDirectory(Path.Combine(mod, "bin", "Release", "net10.0"));
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(mod, "bin", "Release", "net10.0", "PackStub.dll"), "stub");
        var output = Path.Combine(mod, "bin", "Release", "net10.0");
        File.WriteAllText(Path.Combine(output, "kiln.mod.json"), "{}");
        Directory.CreateDirectory(Path.Combine(output, "blocks", "generated"));
        File.WriteAllText(Path.Combine(output, "blocks", "generated", "pack-stub.json"), "baked");
        Directory.CreateDirectory(Path.Combine(output, "assets", "cooked"));
        File.WriteAllText(Path.Combine(output, "assets", "cooked", "private.bin"), "local game data");
        File.WriteAllText(Path.Combine(mod, "stub.proj"), $"""
            <Project>
              <PropertyGroup>
                <AssemblyName>PackStub</AssemblyName>
                <KilnRepoMode>true</KilnRepoMode>
                <KilnRepoRoot>{root}/</KilnRepoRoot>
                <OutDir>bin/Release/net10.0/</OutDir>
                <IntermediateOutputPath>obj/Release/net10.0/</IntermediateOutputPath>
                <KilnModApiVersion>0.2</KilnModApiVersion>
                <KilnWrites>false</KilnWrites>
                <KilnPrograms>false</KilnPrograms>
              </PropertyGroup>
              {items}
              <Import Project="{Targets}" />
              {build}
              <Target Name="KilnManifest">
                <PropertyGroup>
                  <KilnResolvedModId>pack-stub</KilnResolvedModId>
                  <KilnResolvedModVersion>1.2.3</KilnResolvedModVersion>
                </PropertyGroup>
              </Target>
            </Project>
            """);
        // KilnDeploy runs the SDK's KilnReplaceFile task: the built Kiln.Sdk.Tasks.dll beside this test
        var (code, text) = StubMsBuild.RunIn(elsewhere, Path.Combine(mod, "stub.proj"), ["-t:KilnPack", $"-p:_KilnTasksDir={AppContext.BaseDirectory}", .. args]);
        return (code, text, mod, elsewhere, Directory.GetFiles(root, "*.kiln", SearchOption.AllDirectories).Select(Path.GetFullPath).ToArray());
    }

    private static void InRoot(Action<string> body)
    {
        var root = Directory.CreateTempSubdirectory("kiln-pack-path-").FullName;
        try
        {
            body(root);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Only_the_command_line_lint_pass_keeps_the_staged_files()
    {
        InRoot(root =>
        {
            var stage = Path.Combine(root, "mod", "obj", "Release", "net10.0", "kilnpack");
            var regular = Pack(root);
            Assert.True(regular.Code == 0, regular.Output);
            Assert.False(Directory.Exists(stage));
            var lint = Pack(root, "-p:_KilnKeepStageForLint=true");
            Assert.True(lint.Code == 0, lint.Output);
            Assert.True(File.Exists(Path.Combine(stage, "kiln.mod.json")));
        });
    }

    [Fact]
    public void A_retry_recovers_the_previous_release_if_the_process_stopped_before_the_package_move()
    {
        InRoot(root =>
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, "mod", "bin", "Release")).FullName;
            var previous = Path.Combine(dir, "pack-stub-1.2.3.zip");
            var package = Path.ChangeExtension(previous, ".kiln");
            Directory.CreateDirectory(package); // force the retry to fail too
            File.WriteAllText(previous, "new wrapper with no matching package");
            var scratch = Directory.CreateDirectory(Path.Combine(dir, ".kiln-pack")).FullName;
            var token = Guid.NewGuid().ToString("N");
            File.WriteAllText(Path.Combine(scratch, Path.GetFileName(package) + ".lock"), token);
            var temp = Path.Combine(scratch, token);
            File.WriteAllText(temp + ".tmp", "new package");
            File.WriteAllText(temp + ".old", "previous wrapper");
            File.WriteAllText(Path.Combine(scratch, "unrelated.tmp"), "keep");
            Assert.NotEqual(0, Pack(root).Code);
            Assert.Equal("previous wrapper", File.ReadAllText(previous));
            Assert.False(File.Exists(temp + ".old"));
            Assert.False(File.Exists(temp + ".tmp"));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(scratch, "unrelated.tmp")));
        });
    }

    [Fact]
    public void A_small_package_and_release_use_plain_zip_headers()
    {
        InRoot(root =>
        {
            var (code, output, _, _, files) = Pack(root);
            Assert.True(code == 0, output);
            var package = Assert.Single(files);
            foreach (var path in new[] { package, Path.ChangeExtension(package, ".zip") })
            {
                var data = File.ReadAllBytes(path);
                Assert.Equal(0, BitConverter.ToUInt16(data, 28));
                Assert.Equal(-1, data.AsSpan().IndexOf("PK\x06\x06"u8));
                Assert.Equal(-1, data.AsSpan().IndexOf("PK\x06\x07"u8));
            }
        });
    }

    [Fact]
    public void A_failed_release_zip_does_not_replace_the_previous_package_or_leave_a_copy()
    {
        InRoot(root =>
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, "mod", "bin", "Release")).FullName;
            var previous = Path.Combine(dir, "pack-stub-1.2.3.kiln");
            File.WriteAllText(previous, "last good package");
            Directory.CreateDirectory(Path.ChangeExtension(previous, ".zip"));
            var result = Pack(root);
            Assert.NotEqual(0, result.Code);
            Assert.Equal("last good package", File.ReadAllText(previous));
            Assert.Equal([previous], result.Zips);
            Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp"));
        });
    }

    [Fact]
    public void A_failed_package_publish_restores_the_release_zip()
    {
        InRoot(root =>
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, "mod", "bin", "Release")).FullName;
            var previous = Path.Combine(dir, "pack-stub-1.2.3.zip");
            File.WriteAllText(previous, "last good zip");
            Directory.CreateDirectory(Path.ChangeExtension(previous, ".kiln"));
            var result = Pack(root);
            Assert.NotEqual(0, result.Code);
            Assert.Equal("last good zip", File.ReadAllText(previous));
            Assert.Equal([previous], Directory.GetFiles(dir));
        });
    }

    [Fact]
    public void A_service_consumer_omits_host_service_dependencies_but_keeps_its_own_files()
    {
        InRoot(root =>
        {
            string service = Path.Combine(root, "managed", "services", "Kiln.SharedService");
            Directory.CreateDirectory(service);
            File.WriteAllText(Path.Combine(service, "Kiln.SharedService.csproj"), "<Project />");
            string bin = Path.Combine(root, "mod", "bin", "Release", "net10.0");
            Directory.CreateDirectory(Path.Combine(bin, "assets"));
            foreach (var file in new[] { "Kiln.SharedService.dll", "Kiln.SharedService.xml", "Kiln.SharedService.pdb",
                "Kiln.SharedService.json", "Kiln.Custom.dll", "Kiln.Ui.dll", "assets/Kiln.SharedService.xml" })
                File.WriteAllText(Path.Combine(bin, file), "fixture");
            var (code, output, _, _, zips) = Pack(root, "-p:KilnServices=Ui");
            Assert.True(code == 0, output);
            using var pack = ZipFile.OpenRead(Assert.Single(zips));
            var names = pack.Entries.Select(e => e.FullName).ToArray();
            Assert.DoesNotContain("Kiln.Ui.dll", names);
            Assert.DoesNotContain("Kiln.SharedService.dll", names);
            Assert.DoesNotContain("Kiln.SharedService.xml", names);
            Assert.DoesNotContain("Kiln.SharedService.pdb", names);
            Assert.Contains("Kiln.SharedService.json", names);
            Assert.Contains("Kiln.Custom.dll", names);
            Assert.Contains("assets/Kiln.SharedService.xml", names);
        });
    }

    [Fact]
    public void The_zip_goes_next_to_the_projects_output_folder_whatever_folder_the_build_runs_from()
    {
        InRoot(root =>
        {
            var (code, output, mod, _, zips) = Pack(root);
            Assert.True(code == 0, output);
            var expected = Path.GetFullPath(Path.Combine(mod, "bin", "Release", "pack-stub-1.2.3.kiln"));
            Assert.Equal([expected], zips);  // nothing under the shell's folder
            using var zip = ZipFile.OpenRead(expected);
            Assert.Contains(zip.Entries, e => e.FullName.Replace('\\', '/') == "PackStub.dll");
            Assert.Contains(zip.Entries, e => e.FullName == "kiln.mod.json");
            Assert.Contains(zip.Entries, e => e.FullName == "blocks/generated/pack-stub.json");
            Assert.DoesNotContain(zip.Entries, e => e.FullName.StartsWith("assets/cooked/", StringComparison.Ordinal));
            using var release = ZipFile.OpenRead(Path.ChangeExtension(expected, ".zip"));
            var package = Assert.Single(release.Entries);
            Assert.Equal(Path.GetFileName(expected), package.FullName);
            using var contents = new MemoryStream();
            using (var input = package.Open()) input.CopyTo(contents);
            Assert.Equal(File.ReadAllBytes(expected), contents.ToArray());
            Assert.Contains(expected, output);  // the build's last line names where it went

            // kiln pack queries this evaluated property, then appends <id>-<version>.zip (kiln-cli/src/build.rs).
            var (propCode, propOutput) = StubMsBuild.RunIn(Path.Combine(root, "elsewhere"), Path.Combine(mod, "stub.proj"),
                "-getProperty:KilnPackageOutputPath");
            Assert.True(propCode == 0, propOutput);
            Assert.Equal(expected, Path.GetFullPath(Path.Combine(propOutput.Trim(), "pack-stub-1.2.3.kiln")));
        });
    }

    [Fact]
    public void A_launcher_icon_beside_the_project_is_packed_with_the_menu_icon()
    {
        InRoot(root =>
        {
            var mod = Directory.CreateDirectory(Path.Combine(root, "mod")).FullName;
            foreach (var name in new[] { "mod-icon.png", "launcher-icon.png", "other.png" })
                File.WriteAllText(Path.Combine(mod, name), name);
            // Microsoft.NET.Sdk's default None items and its copy of the ones marked CopyToOutputDirectory, for the stub
            var (code, output, _, _, zips) = PackWith(root, """<ItemGroup><None Include="*.png" /></ItemGroup>""",
                """<Target Name="Build"><Copy SourceFiles="@(None)" DestinationFolder="$(OutDir)" Condition="'%(None.CopyToOutputDirectory)' != ''" /></Target>""");
            Assert.True(code == 0, output);
            using var zip = ZipFile.OpenRead(Assert.Single(zips));
            var names = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToArray();
            Assert.Contains("mod-icon.png", names);
            Assert.Contains("launcher-icon.png", names);  // launcher-only art (kiln#345) ships in the .kiln
            Assert.DoesNotContain("other.png", names);
            using var art = new StreamReader(zip.GetEntry("launcher-icon.png")!.Open());
            Assert.Equal("launcher-icon.png", art.ReadToEnd());
        });
    }

    [Fact]
    public void An_absolute_OutDir_keeps_the_default_zip_next_to_that_output_folder()
    {
        InRoot(root =>
        {
            var outDir = Path.Combine(root, "mod", "bin", "Release", "net10.0") + Path.DirectorySeparatorChar;
            var (code, output, mod, _, zips) = Pack(root, $"-p:OutDir={outDir}");
            Assert.True(code == 0, output);
            Assert.Equal([Path.GetFullPath(Path.Combine(mod, "bin", "Release", "pack-stub-1.2.3.kiln"))], zips);
        });
    }

    [Theory]
    [InlineData("dist")]
    [InlineData("dist/")]
    [InlineData(@"dist\")]
    [InlineData(@"dist\nested\..\")]
    public void A_relative_KilnPackageOutputPath_is_relative_to_the_project_folder(string path)
    {
        InRoot(root =>
        {
            var (code, output, mod, _, zips) = Pack(root, $"-p:KilnPackageOutputPath={path}");
            Assert.True(code == 0, output);
            Assert.Equal([Path.GetFullPath(Path.Combine(mod, "dist", "pack-stub-1.2.3.kiln"))], zips);
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData(@"\")]
    public void An_absolute_KilnPackageOutputPath_is_used_as_given(string suffix)
    {
        InRoot(root =>
        {
            var target = Path.Combine(root, "packages with spaces");
            var (code, output, _, _, zips) = Pack(root, $"-p:KilnPackageOutputPath={target}{suffix}");
            Assert.True(code == 0, output);
            Assert.Equal([Path.GetFullPath(Path.Combine(target, "pack-stub-1.2.3.kiln"))], zips);
        });
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Deploy_keeps_folders_by_default_and_can_replace_one_package(bool package)
    {
        InRoot(root =>
        {
            var mods = Directory.CreateDirectory(Path.Combine(root, "server", "kiln", "mods")).FullName;
            var folder = Directory.CreateDirectory(Path.Combine(mods, "pack-stub")).FullName;
            File.WriteAllText(Path.Combine(folder, "keep.txt"), "dev folder");
            File.WriteAllText(Path.Combine(folder, "kiln.mod.json"), "{}");
            var installed = Path.Combine(mods, "pack-stub.kiln");
            File.WriteAllText(installed, "previous package");
            using var previous = new StreamReader(new FileStream(installed, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            var (code, output, mod, _, _) = Pack(root, "-v:diag", "-t:KilnDeploy", $"-p:KilnModsDir={mods}",
                $"-p:KilnDeployPackage={package.ToString().ToLowerInvariant()}", "-p:KilnReload=true");
            Assert.True(code == 0, output);
            Assert.Equal("dev folder", File.ReadAllText(Path.Combine(folder, "keep.txt")));
            Assert.Equal("reload pack-stub" + Environment.NewLine,
                File.ReadAllText(Path.Combine(mods, "..", "control", "deploy-pack-stub.cmd")));
            if (package)
            {
                Assert.Contains("Task \"KilnReplaceFile\"", output); // publish only after the staging copy has finished, by a replacing rename
                Assert.Equal("previous package", previous.ReadToEnd()); // readers see one complete generation
                using var zip = ZipFile.OpenRead(installed);
                Assert.Contains(zip.Entries, e => e.FullName == "kiln.mod.json");
                Assert.Contains(zip.Entries, e => e.FullName == "blocks/generated/pack-stub.json");
                Assert.False(File.Exists(Path.Combine(folder, "PackStub.dll")));
                Assert.Contains("folder wins", output);
            }
            else
            {
                Assert.True(File.Exists(Path.Combine(folder, "PackStub.dll")));
                Assert.Equal("previous package", File.ReadAllText(installed));
            }
        });
    }

}
