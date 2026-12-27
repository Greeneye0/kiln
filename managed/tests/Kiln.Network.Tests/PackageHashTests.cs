// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Kiln.Host;
using Xunit;

namespace Kiln.Network.Tests;

public sealed class PackageHashTests
{
    private static string Fixture([CallerFilePath] string self = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "../../../schema/fixtures/mod-package/logical-hash.json"));

    [Fact]
    public void Package_and_folder_advertise_the_shared_logical_mod_identity()
    {
        using var vectors = JsonDocument.Parse(File.ReadAllText(Fixture()));
        foreach (var vector in vectors.RootElement.GetProperty("cases").EnumerateArray().Prepend(vectors.RootElement))
        {
            var root = Directory.CreateTempSubdirectory("kiln-package-hash-").FullName;
            try
            {
                var cache = Directory.CreateDirectory(Path.Combine(root, "cache")).FullName;
                var source = Path.Combine(root, "source.kiln");
                using (var zip = ZipFile.Open(source, ZipArchiveMode.Create))
                {
                    void Add(string name, Action<FileStream> write)
                    {
                        // A case-insensitive cache can materialize only one spelling of a common parent directory.
                        var path = Path.Combine(cache, name.StartsWith("Assets/", StringComparison.Ordinal) ? "assets/" + name[7..] : name);
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        using var file = File.Create(path);
                        write(file);
                        file.Position = 0;
                        using var entry = zip.CreateEntry(name).Open();
                        file.CopyTo(entry);
                    }
                    foreach (var f in vector.GetProperty("files").EnumerateObject())
                        Add(f.Name, s => s.Write(System.Text.Encoding.UTF8.GetBytes(f.Value.GetString()!)));
                    if (vector.TryGetProperty("zeroBytes", out var zeroBytes))
                        foreach (var f in zeroBytes.EnumerateObject()) Add(f.Name, s => s.SetLength(f.Value.GetInt64()));
                }
                if (vector.TryGetProperty("zipHex", out var raw)) File.WriteAllBytes(source, Convert.FromHexString(raw.GetString()!));
                var expected = vector.GetProperty("hash").GetString();
                if (!vector.TryGetProperty("name", out var name) || name.GetString() != "case-and-exclusions")
                    Assert.Equal(expected, DirHash.ModIdentity(cache));
                if (name.ValueKind == JsonValueKind.String && name.GetString() == "empty")
                {
                    Assert.Throws<InvalidDataException>(() => ModPackage.Read(source));
                    continue;
                }
                var files = ModPackage.Read(source).CreateFiles(source, "Package");
                files.PhysicalDirectory = cache;
                files.Register();
                Assert.True(NetAdvertise.Counts(ModState.Loaded, null, source), "a file inside an active package cannot disable its advertisement");
                Assert.Equal(expected, DirHash.ModIdentity(source));
                GC.KeepAlive(files);

                // unpacked, the identity still comes from the package's record: no file is read, none needs to be there
                var released = ModPackage.Read(source);
                released.ReadFrom(Path.Combine(root, "gone"));
                var view = released.CreateFiles(source, "Package");
                view.PhysicalDirectory = Path.Combine(root, "gone");
                view.Register();
                Assert.Equal(expected, DirHash.ModIdentity(source));
                GC.KeepAlive(view);
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
