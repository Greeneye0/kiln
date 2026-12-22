// SPDX-License-Identifier: MIT
// This trusted companion runs the same package reader and resolver as the host.
// No mod assembly is loaded, no author is constructed, and nothing is published.
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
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

    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--identity") return Identity();
        if (args.Length != 0)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                format = 1,
                digest = (string?)null,
                accepted = false,
                reason = "Unsupported library check arguments.",
            }));
            return 1;
        }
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
            if (Check(request) is { } order)
            {
                // Built from checked mod ids only, and longer than Sanitize keeps: both orders must arrive whole.
                Console.WriteLine(JsonSerializer.Serialize(new { format = 1, digest, accepted = false, reason = order }));
                return 1;
            }
            Console.WriteLine(JsonSerializer.Serialize(new { format = 1, digest, accepted = true }));
            return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            var reason = error is InvalidDataException
                ? Sanitize(error.Message)
                : "The checker could not read the full selection. Restore the original packages and retry.";
            Console.WriteLine(JsonSerializer.Serialize(new { format = 1, digest, accepted = false, reason }));
            return 1;
        }
    }

    private static string Sanitize(string message) =>
        new(message.Where(c => !char.IsControl(c)).Take(512).ToArray());

    private static SemVersion ReadVersion(Assembly component)
    {
        var version = component.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var raw = version?.Split('+')[0];
        if (string.IsNullOrEmpty(raw) || !SemVersion.TryParse(raw, out var parsed) || parsed.ToString() != raw)
            throw new InvalidDataException("Restore the matching Kiln CLI and library checker.");
        return parsed;
    }

    private static SemVersion InstalledKilnVersion()
    {
        var checker = ReadVersion(typeof(Program).Assembly);
        var host = ReadVersion(typeof(Resolver).Assembly);
        var api = ReadVersion(typeof(Kiln.Mods).Assembly);
        if (checker.ToString() != host.ToString() || checker.ToString() != api.ToString())
            throw new InvalidDataException("Restore a checker with matching Kiln, host and API versions.");
        return checker;
    }

    private static Assembly? ResolveMatchingBlocks(SemVersion kiln, out bool versionMismatch)
    {
        versionMismatch = false;
        var blocks = LibraryBlocksService.ResolveInstalled();
        if (blocks is null) return null;
        if (ReadVersion(blocks).ToString() != kiln.ToString())
        {
            versionMismatch = true;
            return null;
        }
        return blocks;
    }

    private static int Identity()
    {
        try
        {
            var kiln = InstalledKilnVersion();
            var target = LibraryInstallation.Installed ??
                throw new InvalidDataException("Restore a checker with matching host and API library components.");
            var hooks = target.HooksService;
            if (hooks is not null && ReadVersion(hooks).ToString() != kiln.ToString())
                throw new InvalidDataException("Restore a checker with a matching Kiln.Hooks service version.");
            var blocks = ResolveMatchingBlocks(kiln, out var blocksVersionMismatch);
            if (blocksVersionMismatch)
                throw new InvalidDataException("Restore a checker with a matching Kiln.Blocks service version.");
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                format = 1,
                kiln = kiln.ToString(),
                api = target.Api.ToString(),
                bindingPin = target.BindingPin,
                blocksAvailable = blocks is not null,
                hooksAvailable = hooks is not null,
            }));
            return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            var reason = error is InvalidDataException
                ? Sanitize(error.Message)
                : "Restore the matching Kiln CLI and library checker.";
            Console.WriteLine(JsonSerializer.Serialize(new { format = 1, accepted = false, reason }));
            return 1;
        }
    }

    // The CLI reads at most 8 KiB of the reply. Each order gets 1500 characters; a longer one is shown from the first
    // place where the two part.
    private const int OrderChars = 1500;

    private static string ShowOrder(string[] ids, int same)
    {
        var from = ids.Sum(id => id.Length + 2) <= OrderChars ? 0 : same;
        var text = new StringBuilder(from == 0 ? "" : $"(the first {from} are the same) ");
        for (var i = from; i < ids.Length; i++)
        {
            if (i > from && text.Length + ids[i].Length > OrderChars) return $"{text} and {ids.Length - i} more";
            text.Append(i > from ? ", " : "").Append(ids[i]);
        }
        return text.ToString();
    }

    /// <summary>Null when the selection is accepted; the refusal when the loader has the same packages in another order.
    /// Every other refusal is an <see cref="InvalidDataException"/>.</summary>
    private static string? Check(Request request)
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
            candidates.Add(new ModCandidate
            {
                Directory = file.Path, Manifest = manifest,
                RequiredBlocks = read.LibraryImage?.BlocksVersion,
                RequiredHooks = read.LibraryImage?.HooksVersion,
            });
        }
        LibraryImage.VerifyRegistryContributors(candidates, id => request.Files.Single(f => f.Id == id).ArchiveSha256);
        // Both tools derive this version from the same tree's build stamp.
        var kiln = InstalledKilnVersion();
        var local = !candidates.Any(c => c.Manifest?.Libraries is not null) ||
            candidates.Any(c => c.Manifest?.Libraries?.BindingPin is not null);
        var target = local ? LibraryInstallation.Installed ??
            throw new InvalidDataException("Restore a checker with matching host and API library components.") : LibraryTarget.Fixture;
        if (local && candidates.Any(c => c.RequiredBlocks is not null))
        {
            var blocks = ResolveMatchingBlocks(kiln, out _);
            if (blocks is not null) target = target with { BlockService = blocks };
        }
        if (local && candidates.Any(c => c.RequiredHooks is not null) &&
            (target.HooksService is not { } hooks || ReadVersion(hooks).ToString() != kiln.ToString()))
            throw new InvalidDataException("Restore a checker with a matching Kiln.Hooks service version.");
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
        var loader = resolved.Order.Select(c => c.Id).ToArray();
        if (loader.SequenceEqual(request.Order, StringComparer.Ordinal)) return null;
        if (!loader.Order(StringComparer.Ordinal).SequenceEqual(request.Order.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw new InvalidDataException("The loader selected different packages. Check the target role and dependencies.");
        var same = loader.Zip(request.Order).TakeWhile(p => p.First == p.Second).Count();
        return "The loader selected the same packages in a different order. " +
            $"Loader order: {ShowOrder(loader, same)}. Requested order: {ShowOrder(request.Order, same)}.";
    }
}
