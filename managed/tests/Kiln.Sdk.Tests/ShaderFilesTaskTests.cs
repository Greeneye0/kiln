// SPDX-License-Identifier: MIT
// KILN045: a block file of the mod folder names a particle's or a transparent material's shader that does not ship with the mod. The KilnShaderFiles task
// runs through Kiln.Mod.targets' own target on a stub project, out of process. Always a warning, never an error.
using System.Text.Json;
using Xunit;

namespace Kiln.SdkTests;

public sealed class ShaderFilesTaskTests : IDisposable
{
    private readonly string _project = Directory.CreateTempSubdirectory("kiln-shader-files-").FullName;
    private string ModFolder => Path.Combine(_project, "out") + Path.DirectorySeparatorChar;

    public void Dispose() => Directory.Delete(_project, true);

    private static string Effect(string shader) => $$"""
        // as authors write them
        { "vfx": { "swirl": { "particles": [ { "rate": 1, "shader": {{shader}}, }, ] } } }
        """;

    private static void Write(string folder, string file, string text)
    {
        var path = Path.Combine(folder, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private string Build()
    {
        var stub = Path.Combine(_project, "stub.proj");
        File.WriteAllText(stub, $"""
            <Project>
              <Import Project="{Path.Combine(AppContext.BaseDirectory, "Kiln.Mod.targets")}" />
            </Project>
            """);
        var (code, output) = StubMsBuild.Run(stub, "-t:KilnShaderFiles", "-p:KilnRepoMode=true", $"-p:KilnRepoRoot={_project}/",
            $"-p:_KilnTasksDir={AppContext.BaseDirectory}", $"-p:TargetDir={ModFolder}");
        Assert.True(code == 0, output);
        return output;
    }

    [Theory]
    [InlineData("\"shaders/build/swirl.spv\"")]
    [InlineData("{ \"file\": \"shaders/build/swirl.spv\", \"constants\": [6, 0.8] }")]
    [InlineData("\"./shaders\\\\build/swirl.spv\"")]
    public void A_shader_in_the_mod_folder_is_quiet(string shader)
    {
        Write(ModFolder, "blocks/vfx.json", Effect(shader));
        Write(ModFolder, "shaders/build/swirl.spv", "module");
        Assert.DoesNotContain("KILN045", Build());
    }

    [Fact]
    public void A_missing_shader_names_the_block_file_the_path_and_what_to_do()
    {
        Write(_project, "blocks/vfx.json", Effect("\"shaders/build/swirl.spv\""));
        Write(ModFolder, "blocks/vfx.json", Effect("\"shaders/build/swirl.spv\""));
        var output = Build();
        Assert.Contains(Path.Combine(_project, "blocks/vfx.json"), output);  // the file to open is the project's
        Assert.Contains("warning KILN045: blocks/vfx.json names the shader \"shaders/build/swirl.spv\", which is not in the mod folder", output);
        Assert.Contains("kiln-vfxcook shader build", output);
    }

    [Fact]
    public void A_shader_the_build_did_not_copy_names_the_line_to_add()
    {
        Write(ModFolder, "blocks/vfx.json", Effect("{ \"file\": \"shaders/build/swirl.spv\" }"));
        Write(_project, "shaders/build/swirl.spv", "module");
        var output = Build();
        Assert.Contains("KILN045", output);
        Assert.Contains("<None Update=\"shaders/build/swirl.spv\" CopyToOutputDirectory=\"PreserveNewest\" />", output);
    }

    private const string Veil = """{ "materials": { "veil": { "kind": "transparent", "shader": "surfaces/build/veil.spv" } } }""";

    [Fact]
    public void A_transparent_materials_missing_shader_names_the_surface_command()
    {
        Write(ModFolder, "blocks/materials.json", Veil);
        var output = Build();
        Assert.Contains("warning KILN045: blocks/materials.json names the shader \"surfaces/build/veil.spv\", which is not in the mod folder", output);
        Assert.Contains("the game's grid pattern in its tint", output);
        Assert.Contains("kiln-vfxcook surface build --mod", output);
        Assert.Contains("docs/kiln/modding/materials.md", output);
        Assert.DoesNotContain("shader build", output);
        Assert.DoesNotContain("particle", output);
    }

    [Fact]
    public void A_transparent_materials_shader_the_build_did_not_copy_names_the_line_to_add()
    {
        Write(ModFolder, "blocks/materials.json", Veil);
        Write(_project, "surfaces/build/veil.spv", "module");
        Assert.Contains("<None Update=\"surfaces/build/veil.spv\" CopyToOutputDirectory=\"PreserveNewest\" />", Build());
        Write(ModFolder, "surfaces/build/veil.spv", "module");
        Assert.DoesNotContain("KILN045", Build());
    }

    [Fact]
    public void A_transparent_materials_path_outside_the_mod_folder_does_not_say_the_effect_is_refused()
    {
        Write(ModFolder, "blocks/materials.json", Veil.Replace("surfaces/", "../"));
        var output = Build();
        Assert.Contains("which is not a path inside the mod folder: the material shows the game's grid pattern", output);
        Assert.DoesNotContain("refuses the effect", output);
    }

    [Fact]
    public void An_effect_and_a_material_in_one_file_each_get_their_own_command()
    {
        // an effect may be called "materials": what counts is the section
        Write(ModFolder, "blocks/all.json", """
            { "vfx": { "materials": { "particles": [ { "shader": "both.spv" } ] } },
              "materials": { "veil": { "kind": "transparent", "shader": "both.spv" } } }
            """);
        var output = Build();
        Assert.Contains("kiln-vfxcook shader build", output);
        Assert.Contains("kiln-vfxcook surface build", output);
    }

    [Fact]
    public void Another_letter_case_is_quiet()  // the game finds it under Windows and under Wine
    {
        Write(ModFolder, "blocks/vfx.json", Effect("\"Shaders/build/Swirl.spv\""));
        Write(ModFolder, "shaders/build/swirl.spv", "module");
        Assert.DoesNotContain("KILN045", Build());
    }

    [Theory]
    [InlineData("../elsewhere.spv")]
    [InlineData("shaders/../../elsewhere.spv")]
    [InlineData("/tmp/elsewhere.spv")]
    [InlineData("C:/mods/elsewhere.spv")]
    [InlineData("\\\\elsewhere.spv")]
    public void A_path_outside_the_mod_folder_is_a_warning_even_when_the_file_is_there(string shader)
    {
        Write(_project, "elsewhere.spv", "module");  // beside out/: what "../elsewhere.spv" reaches
        Write(ModFolder, "blocks/vfx.json", Effect(JsonSerializer.Serialize(shader)));
        var output = Build();
        Assert.Contains("KILN045", output);
        Assert.Contains("which is not a path inside the mod folder", output);
    }

    [Fact]
    public void Every_block_file_is_read_and_what_is_no_compiled_shader_is_left_alone()
    {
        Write(ModFolder, "blocks/broken.json", "{ not json");
        Write(ModFolder, "blocks/notes.json", """{ "comment": { "shader": "a.spv" }, "materials": { "m": { "shader": "surface" } } }""");
        Write(ModFolder, "blocks/UPPER.JSON", Effect("\"upper.spv\""));
        Write(ModFolder, "blocks/generated/my-mod.json", Effect("\"baked.spv\""));  // a C# effect, as the bake writes it
        var output = Build();
        Assert.Contains("blocks/UPPER.JSON names the shader \"upper.spv\"", output);
        Assert.Contains("blocks/generated/my-mod.json names the shader \"baked.spv\"", output);
        Assert.DoesNotContain("a.spv", output);
        Assert.DoesNotContain("\"surface\"", output);
    }
}
