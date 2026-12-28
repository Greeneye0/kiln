// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kiln.Host;

/// <summary>Cook a private copy. Only after every tool succeeded and its receipts match do we publish
/// the new tree. A journal and the previous files survive a stopped server until the next preflight.
/// The caller holds the folder lock from recovery through publication.</summary>
internal sealed class ServerCookTransaction : IDisposable
{
    private readonly string _root;
    private readonly string _game;
    private readonly string _mod;
    private readonly string _journal;
    private FileStream? _publishing;
    internal const string PublicationBusy = "another server is reading these cooked files or the publication lock is unavailable";
    private FileStream StartPublication() => ServerCookPool.PlacesLock.OpenPublication(_mod, writer: true)
        ?? throw new IOException(PublicationBusy);
    public string Work => Path.Combine(_root, "mod");
    internal string Receipts => Path.Combine(_root, "receipts");
    internal string Replaced => Path.Combine(_root, "replaced");

    private sealed record Change(string Name, bool HadOriginal);
    internal static string Key(string folder) =>
        ServerCookHash.Sha256Hex(Encoding.UTF8.GetBytes(ServerCookHash.NormalizeFolderKey(folder)))[..24];

    internal ServerCookTransaction(string game, string folder)
    {
        _game = game;
        _mod = folder;
        _root = Path.Combine(game, "kiln", "state", "server-cook", Key(folder));
        _journal = Path.Combine(_root, "pending.json");
    }

    internal bool Pending => File.Exists(_journal);
    internal void CheckLocation()
    {
        RequirePlain(_game, _journal);
        Directory.CreateDirectory(Path.GetDirectoryName(_root)!);
    }

    internal void Begin(ServerCookJob job, CancellationToken ct)
    {
        Recover();
        decimal bytes = 0;
        long files = 0;
        foreach (var (path, _, directory) in Sources(ct))
        {
            if (directory) continue;
            bytes += new FileInfo(path).Length;
            files++;
        }
        // Loading the installed package only needs one tree. Cooking needs a separate copy and reserve.
        PackageSpace.Require(Path.Combine(_game, "kiln", "state"), bytes, files, reserve: true);
        Directory.CreateDirectory(Receipts);
        Directory.CreateDirectory(Replaced);
        Directory.CreateDirectory(Work);
        var copied = new ServerCookInputs();
        using var buffer = new OnCores.Buffer();
        foreach (var (path, rel, directory) in Sources(ct))
        {
            var dest = Path.Combine(Work, rel);
            if (directory) { Directory.CreateDirectory(dest); continue; }
            using var input = File.OpenRead(path);
            var length = input.Length;
            if (--files < 0 || (bytes -= length) < 0) throw new IOException("mod changed while preparing the cook");
            using var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            if (length <= ModPackage.Block)
            {
                input.CopyTo(output);
                continue;
            }
            // Hash the actual bytes being copied. The private copy's own stamp must still
            // match before its digest can be used in the identity check below.
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var piece = buffer.Piece;
            for (long left = length; left > 0;)
            {
                ct.ThrowIfCancellationRequested();
                var n = input.Read(piece[..(int)Math.Min(left, piece.Length)]);
                if (n == 0) throw new IOException("mod changed while preparing the cook");
                output.Write(piece[..n]);
                sha.AppendData(piece[..n]);
                left -= n;
            }
            copied.Copied(rel, output, sha.GetHashAndReset());
        }
        if (ServerCookHash.ModIdentity(Work, copied) != job.Identity)
            throw new IOException("mod changed while preparing the cook");
    }

    private IEnumerable<(string Path, string Rel, bool Directory)> Sources(CancellationToken ct)
    {
        var pending = new Stack<string>();
        pending.Push(_mod);
        while (pending.TryPop(out var folder))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                ct.ThrowIfCancellationRequested();
                var rel = Path.GetRelativePath(_mod, path);
                if (rel == Path.Combine("assets", "cooked")) continue;
                if (Path.GetFullPath(path) == Path.GetFullPath(_root)) throw new IOException("the mod contains its own work folder");
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"link in the mod at {rel}");
                var directory = (attrs & FileAttributes.Directory) != 0;
                if (directory) pending.Push(path);
                yield return (path, rel, directory);
            }
        }
    }

    // All names in the journal come from this closed set. Never treat a path in a recovered file as authority.
    private (string Live, string Staged, string Backup) Paths(string name)
    {
        string live, staged;
        if (name.StartsWith("receipts/", StringComparison.Ordinal))
        {
            var leaf = name["receipts/".Length..];
            if (leaf.Length != 29 || !leaf.EndsWith(".json", StringComparison.Ordinal) || !leaf[..24].All(Uri.IsHexDigit))
                throw new InvalidDataException("invalid cook receipt name");
            live = Path.Combine(ServerCookHash.ReceiptsDir(_game), leaf);
            staged = Path.Combine(Receipts, leaf);
            RequirePlain(_game, live);
        }
        else
        {
            if (name is not ("assets/cooked" or "assets/assets.json" or "assets/cook.json") &&
                !(name.StartsWith("blocks/", StringComparison.Ordinal) && name.EndsWith(".materials.json", StringComparison.Ordinal)
                  && name["blocks/".Length..].IndexOfAny(['/', '\\', ':']) < 0))
                throw new InvalidDataException("invalid cook output name");
            live = Path.Combine(_mod, name);
            staged = Path.Combine(Work, name);
            RequirePlain(_mod, live);
        }
        var backup = Path.Combine(_root, "before", name);
        RequirePlain(_root, staged);
        RequirePlain(_root, backup);
        return (live, staged, backup);
    }

    private static void RequirePlain(string root, string path)
    {
        if (!ServerCookHash.PlainPathUnder(root, path)) throw new IOException($"refused a link at {path}");
    }

    internal void Commit(ServerCookJob job, Action record)
    {
        if (ServerCookHash.ModIdentity(_mod, job.Inputs) != job.Identity)
            throw new IOException("mod changed during the cook");
        var fresh = ServerCookHash.ReceiptsOf(_game, _mod, Receipts);
        if (fresh.Count == 0 || !ServerCookAnalyzer.RecipesCovered(Work, ServerCookAnalyzer.FindRecipes(Work), fresh) ||
            fresh.Any(r => !ServerCookHash.AsMade(Work, r)) ||
            !fresh.Any(r => r.Files.Count > 0))
        {
            // Nothing the server needs was left: the tools' own words say more than the missing files.
            var why = ServerCookAnalyzer.LeftOut(Work).Select(b => $": {b.Key}: {b.Value}").FirstOrDefault();
            throw new IOException("the cook did not produce complete, verified files" + why);
        }
        var changes = new List<Change>();
        void Add(string name)
        {
            var (live, staged, backup) = Paths(name);
            bool tree = name == "assets/cooked";
            if (!tree && File.Exists(live) && File.Exists(staged) &&
                ServerCookHash.Sha256File(live) == ServerCookHash.Sha256File(staged)) return;
            if (job.PackagePath is not null && !tree && !name.StartsWith("receipts/", StringComparison.Ordinal))
                throw new IOException($"the cook changed {name} in a read-only package. Ask the author to include it as cooked");
            Directory.CreateDirectory(Path.GetDirectoryName(live)!);
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            if (tree && File.Exists(live)) throw new IOException("assets/cooked is a file");
            // Copy small metadata before touching live files. A full disk leaves all originals in place.
            if (!tree && File.Exists(live)) File.Copy(live, backup);
            changes.Add(new(name, tree ? Directory.Exists(live) : File.Exists(live)));
        }
        Add("assets/cooked");
        foreach (var file in new[] { "assets/assets.json", "assets/cook.json" })
            if (File.Exists(Path.Combine(Work, file))) Add(file);
        var blocks = Path.Combine(Work, "blocks");
        if (Directory.Exists(blocks))
            foreach (var file in Directory.EnumerateFiles(blocks, "*.materials.json")) Add("blocks/" + Path.GetFileName(file));
        foreach (var file in fresh.Concat(ServerCookHash.ReceiptsOf(_game, _mod)).Select(r => Path.GetFileName(r.FilePath)).Distinct())
            Add("receipts/" + file);
        using (var stream = new FileStream(_journal + ".tmp", FileMode.CreateNew, FileAccess.Write))
        {
            JsonSerializer.Serialize(stream, changes);
            stream.Flush(true);
        }
        _publishing = StartPublication();
        File.Move(_journal + ".tmp", _journal);
        foreach (var change in changes)
        {
            var (live, staged, backup) = Paths(change.Name);
            if (change.Name == "assets/cooked")
            {
                if (change.HadOriginal) Directory.Move(live, backup);
                Directory.Move(staged, live);
            }
            else if (File.Exists(staged)) File.Move(staged, live, overwrite: true);
            else File.Delete(live);
        }
        record();
        File.Delete(_journal);
    }

    private void Restore(Change change)
    {
        if (change?.Name is null) throw new InvalidDataException("missing cook recovery path");
        var (live, staged, backup) = Paths(change.Name);
        if (change.Name == "assets/cooked")
        {
            if (change.HadOriginal && !Directory.Exists(backup))
            {
                // No swap yet, or a previous recovery already put this tree back.
                if (!Directory.Exists(live)) throw new IOException("the previous cooked folder is unavailable");
                return;
            }
            var moved = Directory.Exists(live) && !Directory.Exists(staged);
            if (moved) Directory.Move(live, staged);
            if (!change.HadOriginal) return;
            try { Directory.Move(backup, live); }
            catch
            {
                // Keep a complete tree visible even when restoring the old directory is blocked.
                if (moved && !Directory.Exists(live)) Directory.Move(staged, live);
                throw;
            }
        }
        else if (change.HadOriginal)
        {
            if (File.Exists(backup)) File.Move(backup, live, overwrite: true);
            else if (!File.Exists(live)) throw new IOException($"the previous {change.Name} is unavailable");
        }
        else if (!File.Exists(staged) && File.Exists(live)) File.Move(live, staged);
    }

    internal void Recover(Action? invalidate = null)
    {
        RequirePlain(_game, _journal);
        if (File.Exists(_journal))
        {
            using var recovering = _publishing is null ? StartPublication() : null;
            var changes = JsonSerializer.Deserialize<List<Change>>(File.ReadAllBytes(_journal))
                ?? throw new InvalidDataException("unreadable cook recovery journal");
            // A locked receipt must not prevent restoration of the assets and generated metadata.
            // Restores are idempotent. Keep the journal and any remaining backups for another start.
            Exception? failure = null;
            foreach (var change in Enumerable.Reverse(changes))
            {
                try { Restore(change); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                {
                    failure ??= e;
                }
            }
            if (failure is not null)
                throw new IOException($"Cook recovery incomplete. Kept the journal for the next start. {failure.Message}", failure);
            invalidate?.Invoke();
            File.Delete(_journal);
        }
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    public void Dispose()
    {
        try { Recover(); }
        finally { _publishing?.Dispose(); }
    }
}
