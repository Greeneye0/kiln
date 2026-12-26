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

    public override bool Execute()
    {
        try
        {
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

    public override bool Execute()
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(Package))!;
        var temp = Path.Combine(dir, "." + Guid.NewGuid().ToString("N"));
        var package = temp + ".tmp";
        var release = temp + ".zip.tmp";
        var backup = temp + ".old";
        try
        {
            Directory.CreateDirectory(dir);
            ZipFile.CreateFromDirectory(Stage, package, CompressionLevel.Optimal, includeBaseDirectory: false);
            using (var archive = ZipFile.Open(release, ZipArchiveMode.Create))
                archive.CreateEntryFromFile(package, Path.GetFileName(Package), CompressionLevel.NoCompression);

            // Publish the wrapper first. The .kiln changes by a single replacing rename, so a
            // watching host never sees it missing. Roll back the wrapper if that rename fails.
            if (File.Exists(Release)) File.Replace(release, Release, backup);
            else File.Move(release, Release);
            try { File.Move(package, Package, overwrite: true); }
            catch
            {
                if (File.Exists(backup)) File.Move(backup, Release, overwrite: true);
                else File.Delete(Release);
                throw;
            }
            Clean(backup);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Log.LogError(e.Message);
            if (File.Exists(backup)) Log.LogError($"The previous release zip is at {backup}.");
            return false;
        }
        finally
        {
            Clean(package);
            Clean(release);
        }
    }

    private void Clean(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.LogWarning(e.Message); }
    }
}
