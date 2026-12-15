// SPDX-License-Identifier: MIT
// This trusted companion runs the same package reader and resolver as the host.
// No mod assembly is loaded, no author is constructed, and nothing is published.
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kiln;
using Kiln.Host;

internal static class Program
{
    private sealed record FilePin(string Id, string Version, string Path, string? ArchiveSha256);
    private sealed record Request(int Format, string Mode, string[] Order, FilePin[] Files);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private static int Main()
    {
        string? digest = null;
        try
        {
            const int max = 16 * 1024 * 1024;
            using var input = Console.OpenStandardInput();
            using var data = new MemoryStream();
            var buffer = new byte[8192];
            for (int n; (n = input.Read(buffer)) != 0;)
            {
                if (data.Length + n > max) throw new InvalidDataException("Profile request exceeds 16 MiB.");
                data.Write(buffer, 0, n);
            }
            var bytes = data.GetBuffer().AsSpan(0, (int)data.Length);
            digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var request = JsonSerializer.Deserialize<Request>(bytes, Json);
            if (request is not { Format: 1, Mode: "server" or "client" or "hosted", Files.Length: <= 4096, Order: not null })
                throw new InvalidDataException("Unsupported library check request.");
            Check(request);
            Console.WriteLine(JsonSerializer.Serialize(new { format = 1, digest, accepted = true }));
            return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            var reason = error is InvalidDataException
                ? new string(error.Message.Where(c => !char.IsControl(c)).Take(512).ToArray())
                : "The checker could not read the full selection. Restore the original packages and retry.";
            Console.WriteLine(JsonSerializer.Serialize(new { format = 1, digest, accepted = false, reason }));
            return 1;
        }
    }

    private static void Check(Request request)
    {
        var candidates = new List<ModCandidate>();
        foreach (var file in request.Files)
        {
            if (!Path.IsPathFullyQualified(file.Path) || (file.ArchiveSha256 is not null &&
                (!ModPackage.IsPackage(file.Path) || new FileInfo(file.Path).Length > 64 * 1024 * 1024)))
                throw new InvalidDataException($"{file.Id} has an unsupported package path or size.");
            var read = ModCandidate.Read(file.Path);
            if (read.Error is { } error) throw new InvalidDataException($"{file.Id} {file.Version} cannot load. {error}");
            if (read.Manifest is not { } manifest || read.Id != file.Id || manifest.Version != file.Version ||
                read.Package?.Hash != file.ArchiveSha256 || (manifest.Libraries is not null && read.LibraryImage is null))
                throw new InvalidDataException($"{file.Id} changed during approval. Review the new bytes.");
            // Keep only metadata for resolution. The reader checks one immutable archive at a time.
            candidates.Add(new ModCandidate { Directory = file.Path, Manifest = manifest, RequiredBlocks = read.LibraryImage?.BlocksVersion });
        }
        var local = !candidates.Any(c => c.Manifest?.Libraries is not null) ||
            candidates.Any(c => c.Manifest?.Libraries?.BindingPin is not null);
        var target = local ? LibraryInstallation.Installed ??
            throw new InvalidDataException("Restore a checker with matching host and API library components.") : LibraryTarget.Fixture;
        // Both tools derive this version from the same tree's build stamp.
        var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (version is null || !SemVersion.TryParse(version.Split('+')[0], out var kiln))
            throw new InvalidDataException("Restore the matching Kiln CLI and library checker.");
        var env = new ResolveEnvironment(kiln, target.Api,
            request.Mode == "server" ? ManifestSide.Server : ManifestSide.Client, _ => false, ResolveEnvironment.NoneLoaded)
            { Libraries = target, SelectingLibraryFiles = true, ShareHostedSources = request.Mode == "hosted" };
        ResolveResult Resolve(ResolveEnvironment current)
        {
            var result = Resolver.Resolve(candidates, current);
            if (result.Rejected.FirstOrDefault(r => r.State == ModState.Failed) is { } failed)
                throw new InvalidDataException($"{failed.Candidate.Id} cannot load. {failed.Reason}");
            return result;
        }
        var resolved = Resolve(env);
        if (env.ShareHostedSources) resolved = Resolve(env with { Hosting = true });
        if (!resolved.Order.Select(c => c.Id).SequenceEqual(request.Order, StringComparer.Ordinal))
            throw new InvalidDataException("The loader selected different packages. Check the target role and dependencies.");
    }
}
