// SPDX-License-Identifier: MIT
using System.IO.Compression;
using Microsoft.Build.Framework;

namespace Kiln.Sdk;

/// <summary>Before copying anything, allow for the staging tree and two output archives. The
/// compression ratio is unknown, so plan for incompressible inputs. Deployment copies one package.</summary>
public sealed class KilnPackSpace : Microsoft.Build.Utilities.Task
{
    [Required] public ITaskItem[] Files { get; set; } = [];
    [Required] public string Output { get; set; } = "";
    public string? Stage { get; set; }
    public string? Package { get; set; }

    public override bool Execute()
    {
        try
        {
            // Reclaim interrupted outputs before measuring available space on a retry.
            if (!string.IsNullOrEmpty(Package) && File.Exists(KilnPackArchives.LockPath(Package)))
            {
                using var lease = KilnPackArchives.Open(Package, out var temp);
                KilnPackArchives.Recover(temp, Path.ChangeExtension(Package, ".zip"));
            }
            decimal bytes = 0;
            foreach (var file in Files) bytes += new FileInfo(file.GetMetadata("FullPath")).Length;
            if (string.IsNullOrEmpty(Stage)) PackageSpace.Require(Output, bytes, Files.LongLength);
            else if (PackageSpace.Volume(Stage) is { } drive && drive == PackageSpace.Volume(Output)) PackageSpace.Require(Output, bytes * 3, Files.LongLength + 2);
            else
            {
                PackageSpace.Require(Stage, bytes, Files.LongLength);
                PackageSpace.Require(Output, bytes * 2, 2);
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.LogError(e.Message);
            return false;
        }
    }
}

/// <summary>Both zip writers stream, including ZIP64. The outer zip can store the finished package
/// directly. Keep both old outputs until both new files are closed and ready for publication.</summary>
public sealed class KilnPackArchives : Microsoft.Build.Utilities.Task
{
    [Required] public string Stage { get; set; } = "";
    [Required] public string Package { get; set; } = "";
    [Required] public string Release { get; set; } = "";

    internal static string LockPath(string package) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(package))!, ".kiln-pack", Path.GetFileName(package) + ".lock");

    // Hold this output's lock until both renames (or rollback) are complete. The small
    // persistent token names only our own files, even if the process died during packing.
    internal static FileStream Open(string package, out string temp)
    {
        var path = LockPath(package);
        var dir = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException($"Cannot stage archives through a link at {dir}.");
        if (new FileInfo(path).LinkTarget != null) throw new IOException($"Cannot lock a link at {path}.");
        var lease = File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            string token;
            if (lease.Length == 0)
            {
                token = Guid.NewGuid().ToString("N");
                lease.Write(System.Text.Encoding.ASCII.GetBytes(token));
                lease.Flush(true);
            }
            else
            {
                if (lease.Length != 32) throw new IOException($"Unrecognized packing lock at {path}.");
                Span<byte> bytes = stackalloc byte[32];
                lease.ReadExactly(bytes);
                token = System.Text.Encoding.ASCII.GetString(bytes);
                if (!Guid.TryParseExact(token, "N", out _)) throw new IOException($"Unrecognized packing lock at {path}.");
            }
            temp = Path.Combine(dir.FullName, token);
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    internal static void Recover(string temp, string release)
    {
        // A successful atomic package move consumes .tmp. If it still exists, the
        // wrapper must roll back before we can discard the interrupted attempt.
        if (File.Exists(temp + ".tmp"))
        {
            if (File.Exists(temp + ".old")) File.Move(temp + ".old", release, overwrite: true);
            else if (File.Exists(temp + ".first") && !File.Exists(temp + ".zip.tmp")) File.Delete(release);
        }
        File.Delete(temp + ".first");
        File.Delete(temp + ".tmp");
        File.Delete(temp + ".zip.tmp");
        File.Delete(temp + ".old");
    }

    // Read back both closed archives against their inputs. The ZIP reader alone need not
    // check the CRC. Resolve each entry through the input list, never as a path from the zip.
    private static void Verify(string archive, Dictionary<string, string> inputs)
    {
        using var zip = ZipFile.OpenRead(archive);
        var data = new byte[128 * 1024];
        var source = new byte[data.Length];
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/') && entry.Length == 0) continue;
            if (!inputs.Remove(entry.FullName, out var path))
                throw new InvalidDataException($"Unexpected or duplicate file in archive: {entry.FullName}.");
            using var file = File.OpenRead(path);
            using var content = entry.Open();
            if (entry.Length != file.Length) throw new InvalidDataException($"Wrong size in archive: {path}.");
            int n;
            while ((n = file.Read(source)) != 0)
            {
                content.ReadExactly(data.AsSpan(0, n));
                if (!source.AsSpan(0, n).SequenceEqual(data.AsSpan(0, n)))
                    throw new InvalidDataException($"File changed while packing: {path}.");
            }
            if (content.ReadByte() != -1 || file.Position != entry.Length)
                throw new InvalidDataException($"Wrong size in archive: {path}.");
        }
        if (inputs.Count != 0) throw new InvalidDataException("Files are missing from the archive.");
    }

    public override bool Execute()
    {
        try
        {
            using var lease = Open(Package, out var temp);
            Recover(temp, Release);
            var package = temp + ".tmp";
            var release = temp + ".zip.tmp";
            try
            {
                ZipFile.CreateFromDirectory(Stage, package, CompressionLevel.Optimal, includeBaseDirectory: false);
                using (var file = File.Open(package, FileMode.Open, FileAccess.Write)) file.Flush(true);
                using (var archive = ZipFile.Open(release, ZipArchiveMode.Create))
                    archive.CreateEntryFromFile(package, Path.GetFileName(Package), CompressionLevel.NoCompression);
                using (var file = File.Open(release, FileMode.Open, FileAccess.Write)) file.Flush(true);

                var inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var path in Directory.EnumerateFiles(Stage, "*", SearchOption.AllDirectories))
                    if (!inputs.TryAdd(Path.GetRelativePath(Stage, path).Replace(Path.DirectorySeparatorChar, '/'), path))
                        throw new InvalidDataException($"Duplicate file in archive: {path}.");
                Verify(package, inputs);
                Verify(release, new() { [Path.GetFileName(Package)] = package });

                if (File.Exists(Release)) File.Replace(release, Release, temp + ".old");
                else
                {
                    using (File.Create(temp + ".first")) { }
                    File.Move(release, Release);
                }
                File.Move(package, Package, overwrite: true);
                return true;
            }
            finally { Recover(temp, Release); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            var code = e.HResult & 0xffff;
            if (e is IOException && (OperatingSystem.IsWindows() ? code is 223 or 39 or 112 : code is 27 or 28))
                Log.LogError("The drive is full or cannot hold this file. FAT32 files must be smaller than 4 GiB. Free some space or choose another drive.");
            else Log.LogError(e.Message);
            return false;
        }
    }
}
