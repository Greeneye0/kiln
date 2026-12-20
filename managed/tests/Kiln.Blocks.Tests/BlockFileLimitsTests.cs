// SPDX-License-Identifier: MIT
// A mod's blocks/ folder is input from the internet: the managed reader has the bounds of kiln.vfx's boot reader for the
// same files; folder-mod links are followed, but package-cache links are refused.
using Xunit;

namespace Kiln.Blocks.Tests;

public sealed class BlockFileLimitsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"kiln-block-limits-{Guid.NewGuid():N}");

    public BlockFileLimitsTests() => Directory.CreateDirectory(Path.Combine(_dir, "blocks"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private const string OneStatus = """{ "statuses": { "NAME": { "name": "Chilled", "seconds": 5 } } }""";

    private void Write(string name, string json) => File.WriteAllText(Path.Combine(_dir, "blocks", name), json);

    private (ModBlocks Mod, List<string> Names) Read()
    {
        var mod = new ModBlocks("limits-test", 1);
        BlockJson.Read(mod, _dir);
        return (mod, mod.Data!.Entries.Select(e => e.Name).ToList());
    }

    [Fact]
    public void A_block_file_may_start_with_a_byte_order_mark()
    {
        var json = """{ "statuses": { "marked": { "name": "Chilled", "seconds": 5 } }, "materials": { "steel": { "kind": "metal" } } }""";
        File.WriteAllText(Path.Combine(_dir, "blocks", "marked.json"), json, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Assert.Equal(0xEF, File.ReadAllBytes(Path.Combine(_dir, "blocks", "marked.json"))[0]);
        var (mod, names) = Read();
        Assert.Empty(mod.Errors);
        Assert.Equal(["marked", "steel"], names);
        Assert.Equal(2UL, BlockJson.CountEntries(_dir));
    }

    [Theory]
    [InlineData("""{ "statuses": ! }""", "LineNumber: 0 | BytePositionInLine: 14")]
    [InlineData("{\n  \"statuses\": {\n    !\n} }", "LineNumber: 2 | BytePositionInLine: 4")]
    public void A_byte_order_mark_does_not_move_the_place_an_error_names(string json, string place)
    {
        Write("broken.json", json);
        var plain = Assert.Single(Read().Mod.Errors);
        Assert.Contains(place, plain);
        Write("broken.json", '\uFEFF' + json);
        Assert.Equal(plain, Assert.Single(Read().Mod.Errors));
    }

    [Fact]
    public void Package_blocks_refuse_a_linked_directory_before_listing_it()
    {
        var blocks = Path.Combine(_dir, "blocks");
        Directory.Move(blocks, blocks + ".real");
        Directory.CreateSymbolicLink(blocks, blocks + ".real");
        var files = new ModFiles(_dir + ".kiln", "Package", _ => Stream.Null) { PhysicalDirectory = _dir };
        files.Register();
        var mod = new ModBlocks("package-list", 1);
        BlockJson.Read(mod, _dir);
        Assert.Contains(mod.Errors, e => e.Contains("blocks/ could not be listed"));
        Assert.Equal(0UL, BlockJson.CountEntries(_dir));
        GC.KeepAlive(files);
    }

    [Fact]
    public void Package_content_view_reads_the_same_block_files()
    {
        Write("packed.json", OneStatus.Replace("NAME", "packed"));
        var source = _dir + ".kiln";
        var files = new ModFiles(source, "Package", _ => throw new NotSupportedException(), _ => false, () => [])
            { PhysicalDirectory = _dir };
        files.Register();
        var mod = new ModBlocks("package-reader", 1);
        BlockJson.Read(mod, source);
        Assert.Equal(["packed"], mod.Data!.Entries.Select(e => e.Name));
        Assert.Empty(mod.Errors);
        GC.KeepAlive(files);
    }

    [Fact]
    public void Package_content_still_refuses_linked_block_files()
    {
        var target = Path.Combine(_dir, "outside.json");
        File.WriteAllText(target, OneStatus.Replace("NAME", "outside"));
        try { File.CreateSymbolicLink(Path.Combine(_dir, "blocks", "linked.json"), target); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        { Assert.Skip("this platform or account cannot create links: " + e.Message); }
        var source = _dir + ".kiln";
        var files = new ModFiles(source, "Package", _ => throw new NotSupportedException(), _ => false, () => [])
            { PhysicalDirectory = _dir };
        files.Register();
        var mod = new ModBlocks("package-reader", 1);
        BlockJson.Read(mod, source);
        Assert.Empty(mod.Data!.Entries);
        Assert.Contains(mod.Errors, e => e.Contains("blocks/linked.json is not read"));
        GC.KeepAlive(files);
    }

    [Fact]
    public void OrdinaryFilesAreReadAsBefore()
    {
        Write("a.json", OneStatus.Replace("NAME", "one"));
        Write("b.json", OneStatus.Replace("NAME", "two"));
        var (mod, names) = Read();
        Assert.Equal(["one", "two"], names);
        Assert.Empty(mod.Errors);
    }

    [Fact]
    public void AFileOverTheSizeLimitIsLeftOutAndTheOthersAreRead()
    {
        Write("a.json", OneStatus.Replace("NAME", "one"));
        // valid JSON, one byte over the limit
        Write("big.json", "{ \"comment\": \"" + new string('x', BlockJson.MaxFileBytes) + "\" }");
        Write("c.json", OneStatus.Replace("NAME", "three"));
        var (mod, names) = Read();
        Assert.Equal(["one", "three"], names);
        Assert.Contains(mod.Errors, e => e.Contains("blocks/big.json is not read"));
    }

    [Fact]
    public void AFolderWithTooManyFilesOrEntriesIsNotReadAtAll()
    {
        for (var i = 0; i <= BlockJson.MaxFiles; i++) Write($"f{i:0000}.json", OneStatus.Replace("NAME", $"s{i}"));
        var (mod, names) = Read();
        Assert.Empty(names);
        Assert.Contains(mod.Errors, e => e.Contains($"more than {BlockJson.MaxFiles}"));
        // and the listing itself stops: other entries count too
        foreach (var f in Directory.GetFiles(Path.Combine(_dir, "blocks"))) File.Delete(f);
        Write("a.json", OneStatus.Replace("NAME", "one"));
        for (var i = 0; i < BlockJson.MaxEntries; i++) File.WriteAllBytes(Path.Combine(_dir, "blocks", $"n{i:00000}.txt"), []);
        (mod, names) = Read();
        Assert.Empty(names);
        Assert.Contains(mod.Errors, e => e.Contains($"more than {BlockJson.MaxEntries} entries"));
    }

    [Fact]
    public void AFolderModsFileOrFolderReachedThroughALinkIsRead()
    {
        var outside = Path.Combine(Path.GetTempPath(), $"kiln-block-limits-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        try
        {
            File.WriteAllText(Path.Combine(outside, "secret.json"), OneStatus.Replace("NAME", "outside"));
            Write("a.json", OneStatus.Replace("NAME", "one"));
            try { File.CreateSymbolicLink(Path.Combine(_dir, "blocks", "link.json"), Path.Combine(outside, "secret.json")); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            { Assert.Skip("this platform or account cannot create links: " + e.Message); }
            var (mod, names) = Read();
            Assert.Equal(["one", "outside"], names);
            Assert.Empty(mod.Errors);
            // the whole blocks folder may also point outside the mod's folder
            Directory.Delete(Path.Combine(_dir, "blocks"), recursive: true);
            Directory.CreateSymbolicLink(Path.Combine(_dir, "blocks"), outside);
            (mod, names) = Read();
            Assert.Equal(["outside"], names);
            Assert.Empty(mod.Errors);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }
}
