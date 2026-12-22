// SPDX-License-Identifier: MIT
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>
/// The per-world sidecar of mod data: <c>kiln/data/worlds/&lt;world id&gt;/</c>.
/// </summary>
/// <remarks>
/// <para>Layout. <c>blobs/ab/&lt;sha256&gt;.json</c>: one bundle per scope (<c>world/&lt;mod&gt;</c>,
/// <c>player/&lt;steam id&gt;/&lt;mod&gt;</c>, <c>entity/&lt;mod&gt;</c>), content-addressed, written once and never
/// changed. <c>manifests/&lt;revision&gt;.pending.json</c>: the generation staged for the world save with that
/// revision (written when the game accepts the save, before its snapshot). <c>manifests/&lt;revision&gt;-&lt;world
/// file time&gt;.json</c>: the same generation, confirmed after the world file was written. Every file is written to a
/// temp name, made durable and renamed, so a crash leaves the old or the new file, never a torn one: since saves-io (the
/// patch after 0.2.0-dev.32.11) the pending manifest is forced to disk after its blobs (one FlushFileBuffers per save),
/// and blobs and confirmations are written through (<see cref="Durability"/>): a blob the disk lost makes its manifest
/// unusable, never wrong (every load checks its sha256), and the load takes an older generation. One exception
/// (since 0.2.0-dev.29, issue #39): a generation whose bundles are those of the previous one, confirmed by this process
/// and on disk, with no new blob, renames its pending manifest and its confirmation into place without forcing them to
/// disk. A game crash or kill -9 cannot tell the difference (the system still writes the files); a power loss or a system
/// crash before the system wrote them can leave them missing or torn, and loading then skips them (an unusable manifest is
/// logged) and takes an older generation with the same bundles, at worst the newest one forced to disk, which pruning
/// keeps: what a lost rename could already give.</para>
/// <para>Loading picks the manifest of the world file on disk (its header revision + time), so restoring an older world
/// file (from the game's backup folder or a Kiln backup) brings back the mod data that belongs to it. Manifests are
/// kept for the newest 30 generations and for every world file in the save folder and its <c>backup/</c>.</para>
/// <para>Who writes (since 0.2.0-dev.29.3, issue #39): the tick thread captures game state and freezes live mod values;
/// since 0.2.0-dev.32.21 the writer also encodes the captured instance bundles. Every file operation of a save (blobs, manifests, the pending manifest's delete, pruning) runs on <see cref="SaveWriter"/>'s
/// thread, in order, and kiln.saves holds the game's world write until the writer has the generation's pending manifest
/// on disk (bounded: <c>docs/kiln/services/saves.md</c> says where the order does not hold). A world load and a backup
/// read the folder only while the writer is idle; a world close and the shutdown save wait for it, bounded.</para>
/// </remarks>
internal sealed unsafe partial class WorldStore
{
    internal const int KeepGenerations = 30;
    internal static readonly TimeSpan OrphanAge = TimeSpan.FromMinutes(10);
    private static long _tmpCounter;

    private readonly Dictionary<string, Bundle> _bundles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonSerializerOptions> _json = new(StringComparer.Ordinal);
    private readonly HashSet<ModContext> _watched = new(ReferenceEqualityComparer.Instance);
    private bool _opened;
    private bool _closed;  // a hosted world closed and the next one has not loaded: nothing here belongs to any world yet
    private uint _loadedRevision, _loadedUnix;
    private int _commits;

    /// <summary>The confirmation of the process that prunes first; then every 10th after it. The 3rd (about a minute and a
    /// half of autosaves after load, 0.2.0-dev.32.37; was the 1st): the first pruning reads every manifest (about 200 files,
    /// 10-11 s on HTR's hard drive, 2026-12-10) while the game was still streaming the world in from the same disk. A
    /// test seam: Kiln.Saves.Tests runs at 1, the schedule its pruning tests were written for.</summary>
    internal const int DefaultPruneFirst = 3;
    internal static int PruneFirst = DefaultPruneFirst;

    internal static bool PrunesAt(int confirmation) => confirmation >= PruneFirst && (confirmation - PruneFirst) % 10 == 0;

    /// <summary>Committed manifests over which the process's first confirmation prunes at once (review 32.37): twice the
    /// generations a pruning keeps. A folder pruned at its last session holds about <see cref="KeepGenerations"/> plus the
    /// game's backups' generations; only sessions that ended before their first pruning, many times over, bring it here.</summary>
    internal const int CrowdedManifests = 2 * KeepGenerations;

    internal static bool PruneIfCrowdedAt(int confirmation) => confirmation == 1 && PruneFirst > 1;

    /// <summary>The world session the writer's jobs belong to: a load and a world close start a new one, so what the writer
    /// knows of one session (the generation it confirmed last, the newest one forced to disk) never counts in another.
    /// Unique in the process (tests make stores of their own; they share the one writer).</summary>
    private int _epoch = Interlocked.Increment(ref _epochs);
    private static int _epochs;

    /// <summary>Generations this session staged (tick thread). A confirmation of a generation not among them stages it
    /// first, late: the save began before Kiln.Saves was started.</summary>
    private readonly HashSet<uint> _stagedGens = [];

    /// <summary>Writes every file of the save path, off the tick thread (one writer for the process).</summary>
    internal SaveWriter Writer => SaveWriter.Shared;

    /// <summary>The load could not read its folder (busy writer or disk error). Keep the revision and file time
    /// to read it later (<see cref="RetryLoad"/>).</summary>
    private (uint Revision, uint Unix)? _deferred;

    /// <summary>The game has loaded this world (its matching starts when the data is read).</summary>
    private bool _matching;

    /// <summary>The world's mod data is not read yet (review 2): it is unavailable, and nothing is saved over it.</summary>
    internal bool LoadDeferred => _deferred != null;

    /// <summary>Reads a deferred load once the writer is idle (the pump, about once a second, and the game's load). True
    /// when it was read now; the caller then tells mods (WorldLoadedEvent).</summary>
    internal bool RetryLoad()
    {
        if (_deferred is not { } d || !Writer.Idle) return false;
        Load(d.Revision, d.Unix);
        if (_deferred != null) return false;
        if (_matching)
        {
            Entities.StartMatching();
            Instances.StartMatching();
            GateRecords.StartMatching();
        }
        SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: world {WorldId}: mod data read on retry: generation {Generation} ({Match})");
        return true;
    }

    /// <summary>Files <see cref="WriteAtomic(string, byte[])"/> wrote in this process, of them the ones forced to disk
    /// (FlushFileBuffers on the installed file) and the ones written through (FILE_FLAG_WRITE_THROUGH, with a Windows
    /// MOVEFILE_WRITE_THROUGH rename); tests count them per save (saves-io: one explicit file flush per
    /// save, its pending manifest).</summary>
    internal static long FilesWritten, FilesForced, FilesThrough;

    /// <summary>Test seam: called before every file operation of the save path and of a load (<c>check</c>, <c>create</c>,
    /// <c>flush</c>, <c>rename</c>, <c>read</c>, <c>delete</c>, <c>list</c>, <c>folder</c>) with its name, on the thread that does it. Tests slow the
    /// disk with it (issue #39: on a busy hard drive each of these can take seconds).</summary>
    internal static Action<string>? IoHook;

    internal static void Io(string op) => IoHook?.Invoke(op);

    internal readonly EntityTable Entities;

    /// <summary>Data that stays with one item (InstanceData): bundles "instances/&lt;mod&gt;" and
    /// "character-instances/&lt;character&gt;/&lt;mod&gt;" of the same generation.</summary>
    internal readonly InstanceStore Instances;
    internal readonly PlayerStorageStore Storage;

    /// <summary>Each character's carried values (Persist.Carried): bundles "carried-items/&lt;character&gt;" (CarriedStore.cs).</summary>
    internal readonly CarriedStore Carried;
    internal readonly OwnedRecordStore OwnedRecords;
    internal int Session => _epoch;

    public WorldStore()
    {
        Entities = new EntityTable();
        Instances = new InstanceStore(this);
        Storage = new PlayerStorageStore(this);
        Carried = new CarriedStore(this);
        OwnedRecords = new OwnedRecordStore(this);
    }

    public string? WorldId { get; private set; }

    /// <summary>A new world the game has loaded but not saved yet (no id until its first save; its mod data is kept in
    /// memory and goes to the world's folder with that save): an id for this session that readers of "which world" use
    /// until <see cref="AdoptWorld"/> gives the real one (Kiln.ModValues' revisions are scoped by it). Empty otherwise.</summary>
    internal Guid ProvisionalWorld { get; private set; }
    public string? Root { get; private set; }
    public uint Generation { get; private set; }
    public DataMatch Match { get; private set; }

    internal sealed class Bundle(string scope, string mod)
    {
        public readonly string Scope = scope;
        public readonly string Mod = mod;
        public readonly SortedDictionary<string, Slot> Keys = new(StringComparer.Ordinal);
    }

    internal sealed class Slot
    {
        public string? Json;   // last serialized form (what is on disk, or newer)
        public object? Value;  // the live object a mod holds (null: not materialized, or the mod unloaded)
        public Type? Type;
    }

    // ---- identity / load ----

    /// <summary>Opens the sidecar of the world file on disk (first use: a mod's OnLoad, before the game loads it).</summary>
    public void EnsureOpen()
    {
        if (_opened || _closed) return;
        _opened = true;
        if (SavesNative.ReadStatus() is not { HasGuid: not 0 } s) return;  // new world: the id comes with the first save
        // Hosted status can already describe a later save by the time the pump
        // handles a load. Bind only from the session's event, including on first use.
        if ((s.Features & SavesNative.ClientHosted) != 0) return;
        var id = SavesNative.ToGuid(s.Guid).ToString();
        Open(id, s.Revision, s.WorldUnix);
    }

    private void Open(string id, uint revision, uint unix)
    {
        var root = SavesNative.GetPath(SavesNative.PathData);
        if (root == null) return;
        WorldId = id;
        Root = Path.Combine(root, id);
        Load(revision, unix);
        WorldConfigs.Announce(Root);
    }

    /// <summary>The game's own load finished. Normally the same world/revision Kiln opened at first use.</summary>
    public void OnWorldLoaded(string? id, uint revision, uint unix, bool newWorld)
    {
        _closed = false;
        EnsureOpen();
        _libraryNewWorld = newWorld && revision == 0 && unix == 0 && _loadedRevision == 0
            && (WorldId is null || WorldId == id);
        if (id == null)
        {
            SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: new world (no file yet); mod data is kept in memory until the first save");
            _deferred = null;
            if (WorldId == null && ProvisionalWorld == Guid.Empty) ProvisionalWorld = Guid.NewGuid();
            GateRecords.Read(0);
            Entities.StartMatching();
            Instances.StartMatching();
            GateRecords.StartMatching();
            return;
        }
        if (WorldId == null)
        {
            Open(id, revision, unix);
        }
        else if (!string.Equals(WorldId, id, StringComparison.OrdinalIgnoreCase) || revision != _loadedRevision ||
                 unix != _loadedUnix)
        {
            SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: the game loaded world {id} revision {revision}, Kiln had opened " +
                                            $"{WorldId} revision {_loadedRevision}: reloading mod data (objects mods already hold are detached)");
            DetachAll();
            Open(id, revision, unix);
        }
        _matching = true;
        if (_deferred != null && RetryLoad()) return;  // the writer may have finished since: read it now (it starts the matching)
        Entities.StartMatching();
        Instances.StartMatching();
        GateRecords.StartMatching();
        SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: world {WorldId} revision {revision} loaded by the game; mod data " +
                                        (_deferred != null
                                            ? "not read yet (folder unavailable): waiting to retry"
                                            : $"generation {Generation} ({Match}), {_bundles.Count} bundles, {Entities.Summary}, {Instances.Summary}"));
    }

    /// <summary>A new world got its id with its first save.</summary>
    public void AdoptWorld(string id)
    {
        if (WorldId != null || _closed) return;
        var root = SavesNative.GetPath(SavesNative.PathData);
        if (root == null) return;
        WorldId = id;
        ProvisionalWorld = Guid.Empty;
        Root = Path.Combine(root, id);
        Directory.CreateDirectory(Path.Combine(Root, "manifests"));
        Directory.CreateDirectory(Path.Combine(Root, "blobs"));
        SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: world id {id} (new world); mod data goes to {Root}");
        WorldConfigs.Announce(Root);
    }

    /// <summary>A hosted world closed after its shutdown save. A process hosts one world after another, and the next one starts about
    /// 10 s before the game loads it: if its data stayed open here, that time would read and write the closed world's (seen:
    /// the Warden "was placed once in this world" in every later world, and a new world would have filed its data under the old
    /// world's id). So every world of a process starts as the first does, with nothing, until its load opens its own. What a
    /// late write still reports stays staged, and the load finds it.</summary>
    public void CloseWorld()
    {
        // The closed world's last files (its shutdown save's confirmation) are written before anything else can open a
        // world, the same one included, and before a process that quits after the close ends (bounded, logged).
        DrainFinalWrites("closing the world");
        // Closing events may publish a final carried update AFTER CharacterSync.OnWorldClosing. Invalidate only now;
        // a write still pending after a timed-out drain stays until written, then evicts its closed-world cache entry.
        CharacterSidecar.Forget();
        Writer.Release();  // the writer's pool task need not wait for the next world's jobs
        DetachAll();
        WorldId = null;
        ProvisionalWorld = Guid.Empty;
        Root = null;
        Generation = 0;
        Match = DataMatch.None;
        _loadedRevision = _loadedUnix = 0;
        _deferred = null;
        _matching = false;
        NewSession();
        _opened = false;
        _closed = true;
        WorldConfigs.Announce(null);
    }

    // The world may finish before its staging. Publishing that staging can itself enqueue the host's companion.
    // Both drains share the existing close deadline.
    internal void DrainFinalWrites(string why)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!Writer.Drain(why)) return;
        Carried.PollWrites();
        Writer.Drain(why, SaveWriter.DrainLimit - System.Diagnostics.Stopwatch.GetElapsedTime(started));
    }

    private void DetachAll()
    {
        if (ReferenceEquals(this, SavesRuntime.Store)) CarriedSync.Detached();
        _bundles.Clear();
        Entities.Clear();
        Instances.Clear();
        Storage.Clear();
        Carried.Clear();
        OwnedRecords.Clear();
        GateRecords.Clear();
        ServiceEntityData.RaiseWorldChanged();  // services drop what they keep per entity id (Kiln.World's waiting scales)
        if (ReferenceEquals(this, SavesRuntime.Store)) ServiceCharacterData.RaiseWorldChanged();
        if (ReferenceEquals(this, SavesRuntime.Store)) PaidChanges.Detached();  // the world's receipts and paid changes (kiln#248)
    }

    /// <summary>Test kit (SavesRuntime.EndSession): after <see cref="CloseWorld"/>, the next world opens as in a fresh process.</summary>
    internal void Reopenable()
    {
        _closed = false;
        _commits = 0;
        Instances.EndSession();
    }

    /// <summary>What this session knew about its stagings and confirmations goes: the writer starts its next job in a new
    /// session (it reads <see cref="_epoch"/> from the job).</summary>
    private void NewSession()
    {
        _epoch = Interlocked.Increment(ref _epochs);
        _libraryNewWorld = false;
        _libraryOnLoad = null;
        _stagedGens.Clear();
        _seenGen = 0;
        _seenKinds = Staging.None;
    }

    private void Load(uint revision, uint unix)
    {
        _loadedRevision = revision;
        _loadedUnix = unix;
        NewSession();
        DetachAll();
        try
        {
            LoadFromDisk(revision, unix);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A temporarily locked listing, manifest or blob is no evidence for selecting
            // an older save, or for allowing an empty generation to overwrite this one.
            if (_deferred == null)
                SavesRuntime.Log(LogLevel.Error, $"Kiln.Saves: cannot read world {WorldId} revision {revision}: {ex.Message}. Deferring mod data and saves until it can be read.");
            _deferred = (revision, unix);
            Generation = 0;
            Match = DataMatch.None;
            Instances.OnLoaded(0, DataMatch.None, true);
        }
    }

    private void LoadFromDisk(uint revision, uint unix)
    {
        var dir = Path.Combine(Root!, "manifests");
        // One stable read (review 1): only once the writer has every file it was handed on disk, and with nothing written
        // while it reads, so a confirmation that is still being written cannot make it take an older generation.
        if (!Writer.TryExclusive("loading mod data", SaveWriter.DrainLimit, () =>
        {
            Directory.CreateDirectory(dir);
            Directory.CreateDirectory(Path.Combine(Root!, "blobs"));
            Io("list");
            var all = ListManifests(dir);
            var order = Candidates(all, revision, unix, older: true);
            var unusable = new List<string>();
            foreach (var (m, match) in order)
            {
                if (!TryLoadManifest(m, out var bundles, out var error, loading: true))
                {
                    unusable.Add($"Kiln.Saves: manifest {Path.GetFileName(m.Path)} is unusable ({error}); trying an older one");
                    continue;
                }
                return (Manifest: (ManifestName?)m, Match: match, Bundles: bundles, Newer: all.Any(x => x.Revision > m.Revision), Count: all.Count, Unusable: unusable);
            }
            return (Manifest: null, Match: DataMatch.None, Bundles: new List<LoadedBundle>(), Newer: all.Count > 0, Count: all.Count, Unusable: unusable);
        }, out var found))
        {
            // Review 2: the writer is still busy with this folder (a disk that does not answer). Reading it now could take an
            // older generation; waiting longer would hold the tick thread. So the load is deferred: no mod data until it can
            // be read (Saves.WorldDataReady is false, as for a hosted world before its load), nothing staged or confirmed
            // over it, and the pump reads it as soon as the writer is idle (RetryLoad), then WorldLoadedEvent goes.
            _deferred = (revision, unix);
            Generation = 0;
            Match = DataMatch.None;
            Instances.OnLoaded(0, DataMatch.None, true);
            SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: world {WorldId} file revision {revision}: mod data not read yet: Kiln.Saves' writer " +
                                            "has not finished this folder's files; until it has, the world's mod data is unavailable " +
                                            "(Saves.WorldDataReady is false), nothing is saved over it, and it is read as soon as the writer is done");
            return;
        }
        _deferred = null;
        foreach (var line in found.Unusable) SavesRuntime.Log(LogLevel.Error, line);
        if (found.Manifest is { } chosen)
        {
            foreach (var (scope, doc, original) in found.Bundles)
            {
                Absorb(scope, doc, original);
                if (found.Match == DataMatch.Exact && original is not null && scope.StartsWith(LibraryProvenance.Prefix, StringComparison.Ordinal))
                    (_libraryOnLoad ??= new(StringComparer.Ordinal)).Add(scope, Convert.ToHexStringLower(SHA256.HashData(original)));
            }
            GateRecords.Read(chosen.Revision);
            Generation = chosen.Revision;
            Match = found.Match;
            LibraryProvenance.Carry(this, chosen, found.Match, revision, unix);
            OwnedRecords.OnLoad(found.Match);
            Instances.OnLoaded(chosen.Revision, found.Match, found.Newer);
            if (ReferenceEquals(this, SavesRuntime.Store)) PaidChanges.Loaded(this);  // receipts back, intents decided (kiln#248)
            var level = found.Match == DataMatch.Older ? LogLevel.Warn : LogLevel.Info;
            SavesRuntime.Log(level, $"Kiln.Saves: world {WorldId} file revision {revision}: mod data generation {chosen.Revision} " +
                                    $"({found.Match}{(found.Match == DataMatch.Older ? ": the world file is newer than Kiln's data" : "")}, " +
                                    $"{Path.GetFileName(chosen.Path)}, {found.Bundles.Count} bundles)");
            return;
        }
        Generation = 0;
        Match = DataMatch.None;
        GateRecords.Read(0);
        Instances.OnLoaded(0, DataMatch.None, found.Newer);
        if (ReferenceEquals(this, SavesRuntime.Store)) PaidChanges.Loaded(this);
        SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: world {WorldId} file revision {revision}: no mod data yet ({found.Count} manifests, none usable)");
    }

    internal IReadOnlyList<string> PendingStorageValues(string scope)
    {
        if (Root is null || LoadDeferred) return [];
        var root = Root;
        // A join during a save's write waits for the next service step instead of reading half-written manifests.
        if (!Writer.Idle) throw new StorageRestoreDeferredException("the writer is busy; player storage restore deferred");
        if (!Writer.TryExclusive("reading pending player storage", TimeSpan.Zero, () =>
        {
            try
            {
                // After a crash, a pending manifest may be the only copy paired with the
                // character. A temporary access failure must not start an empty visit.
                Io("list");
                var values = new List<string>();
                foreach (var manifest in ListManifests(Path.Combine(root, "manifests")).Where(m => m.Pending && !m.Displaced))
                    if (TryLoadManifest(manifest, out var bundles, out _, loading: true))
                        foreach (var (name, data, _) in bundles)
                            if (name == scope && data["keys"]?[PlayerStorageStore.Key] is { } document) values.Add(document.ToJsonString());
                return values;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new StorageRestoreDeferredException($"cannot read pending player storage: {e.Message}; restore deferred");
            }
        }, out var result))
        {
            throw new StorageRestoreDeferredException("player storage pending candidates are not available yet; restore deferred");
        }
        return result;
    }

    internal static string BlobHash(string scope, JsonNode? entry)
    {
        var sha = entry?["sha256"]?.GetValue<string>();
        if (sha is not { Length: 64 } || !sha.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException($"{scope}: invalid sha256");
        if (entry!.AsObject().TryGetPropertyValue("size", out var size) && size?.GetValue<int>() is not > 0)
            throw new InvalidDataException($"{scope}: invalid bundle size");
        return sha;
    }

    // Older manifests can lack metadata. When present it must agree with the file the loader selected.
    internal static JsonObject ReadManifest(byte[] bytes, ManifestName file, string? world)
    {
        if (file.Displaced && !file.Path.EndsWith(".saved-" + Convert.ToHexStringLower(SHA256.HashData(bytes)) + ".json", StringComparison.Ordinal))
            throw new InvalidDataException("displaced manifest checksum mismatch");
        var man = JsonNode.Parse(bytes, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false })?.AsObject()
                  ?? throw new InvalidDataException("empty manifest");
        if ((man.TryGetPropertyValue("format", out var format) && format?.GetValue<uint>() != 1) ||
            (man.TryGetPropertyValue("world", out var id) && (id == null || !string.Equals(id.GetValue<string>(), world, StringComparison.OrdinalIgnoreCase))) ||
            (man.TryGetPropertyValue("revision", out var revision) && revision?.GetValue<uint>() != file.Revision) ||
            (man.TryGetPropertyValue("worldUnix", out var unix) && unix?.GetValue<uint>() != file.Unix) ||
            (man.TryGetPropertyValue("state", out var state) && state?.GetValue<string>() != (file.Pending ? "pending" : "committed")))
            throw new InvalidDataException("unsupported manifest or mismatched world, revision, timestamp or state");
        if (man["bundles"] is not JsonObject list) throw new InvalidDataException("missing bundles");
        foreach (var (scope, entry) in list) BlobHash(scope, entry);
        return man;
    }

    // The serializer gets its full 64 levels inside a mod value. Kiln adds a bundle
    // and a key map, plus one array and object per entity, holder or item record.
    // Keep in sync with mod_value_depth in restore_inventory.h.
    private static int ModValueDepth(string scope)
    {
        var slash = scope.IndexOf('/');
        if (slash < 0) return 0;
        return scope.AsSpan(0, slash) switch
        {
            "world" or "player" or "character" or "carried" or "server-character" or "server-carried" => 2,
            "entity" => 4,
            "instances" or "character-instances" => 6,
            _ => 0,
        };
    }

    private static JsonObject ParseBlob(string scope, byte[] bytes)
    {
        var depth = ModValueDepth(scope);
        var options = new JsonDocumentOptions { MaxDepth = 64 + depth, AllowDuplicateProperties = false };
        try
        {
            return JsonNode.Parse(bytes, documentOptions: options)?.AsObject() ?? throw new InvalidDataException("empty blob");
        }
        catch (JsonException) when (depth != 0)
        {
            // JsonDocument and extension data can serialize repeated names. Only the
            // contents of a mod's individual values are opaque, never the keys themselves.
            options.AllowDuplicateProperties = true;
            var root = JsonElement.Parse(bytes, options);
            CheckNames(root, depth);
            return JsonObject.Create(root) ?? throw new InvalidDataException("empty blob");
        }

        static void CheckNames(JsonElement element, int remaining, bool keyMap = false)
        {
            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray()) CheckNames(item, remaining - 1);
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name)) throw new InvalidDataException("duplicate bundle property");
                    if (!keyMap) CheckNames(property.Value, remaining - 1, remaining == 2 && property.NameEquals("keys"));
                }
            }
        }
    }

    internal static JsonObject ReadBlob(string scope, JsonNode? entry, byte[] bytes)
    {
        var sha = BlobHash(scope, entry);
        if (entry!.AsObject().TryGetPropertyValue("size", out var size) && size?.GetValue<int>() != bytes.Length)
            throw new InvalidDataException($"{scope}: incorrect bundle size");
        var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (actual != sha) throw new InvalidDataException($"blob {sha[..12]} has sha256 {actual[..12]}");
        var doc = ParseBlob(scope, bytes);
        if (scope.StartsWith(GateRecords.Prefix, StringComparison.Ordinal)) return doc; // opaque core document
        if (doc.TryGetPropertyValue("format", out var format) && format?.GetValue<uint>() != 1)
            throw new InvalidDataException($"{scope}: unsupported bundle format");
        if (doc.TryGetPropertyValue("scope", out var declared) && declared?.GetValue<string>() != scope)
            throw new InvalidDataException($"{scope}: bundle belongs to another scope");
        if (scope.StartsWith("entity/", StringComparison.Ordinal))
            EntityTable.ValidateRecords(doc);
        else if (scope.StartsWith(InstanceStore.WorldPrefix, StringComparison.Ordinal) ||
                 scope.StartsWith(InstanceStore.CharacterPrefix, StringComparison.Ordinal))
            InstanceStore.ValidateHolders(scope, doc);
        else if (doc["keys"] is not JsonObject)
            throw new InvalidDataException($"{scope}: missing bundle contents");
        return doc;
    }

    internal static bool Unreadable(Exception e) =>
        e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or InvalidOperationException or FormatException or ArgumentException;

    private readonly record struct LoadedBundle(string Scope, JsonObject Doc, byte[]? Original);

    private bool TryLoadManifest(ManifestName file, out List<LoadedBundle> bundles, out string error, string? expected = null, bool loading = false)
    {
        bundles = [];
        error = "";
        try
        {
            Io("read");
            var man = ReadManifest(File.ReadAllBytes(file.Path), file, WorldId);
            if (expected != null && BundlesKey(man["bundles"]!.AsObject()) != expected)
                throw new InvalidDataException("the manifest belongs to a previous staging");
            foreach (var (scope, entry) in man["bundles"]!.AsObject())
            {
                var sha = BlobHash(scope, entry);
                Io("read");
                var path = BlobPath(sha);
                var bytes = File.ReadAllBytes(path);
                var retain = scope.StartsWith(ServiceCharacters.Prefix + OwnedRecordStore.Service + "/character/", StringComparison.Ordinal)
                    || scope.StartsWith(LibraryProvenance.Prefix, StringComparison.Ordinal);
                bundles.Add(new(scope, ReadBlob(scope, entry, bytes), retain ? bytes : null));
            }
            return true;
        }
        catch (Exception e) when (Unreadable(e))
        {
            // A missing blob makes this generation incomplete. Access failures need a retry.
            if (loading && (e is UnauthorizedAccessException || e is IOException and not (FileNotFoundException or DirectoryNotFoundException)))
                throw;
            error = e.Message;
            return false;
        }
    }

    private void Absorb(string scope, JsonObject doc, byte[]? original)
    {
        if (scope.StartsWith(GateRecords.Prefix, StringComparison.Ordinal))
        {
            GateRecords.Absorb(scope[GateRecords.Prefix.Length..], doc.ToJsonString());  // the Gate's records (GateRecords.cs)
            return;
        }
        if (scope.StartsWith("entity/", StringComparison.Ordinal))
        {
            Entities.Absorb(scope["entity/".Length..], doc);
            return;
        }
        if (scope.StartsWith(InstanceStore.WorldPrefix, StringComparison.Ordinal) || scope.StartsWith(InstanceStore.CharacterPrefix, StringComparison.Ordinal))
        {
            Instances.Absorb(scope, doc);
            return;
        }
        var mod = ModOf(scope);
        var b = new Bundle(scope, mod);
        // Re-encoding a UTF-8 payload can turn a two-byte character into a six-byte
        // escape and make a valid owned record exceed its 8 KiB limit on reload.
        // Library recovery digests likewise need the original encoded bytes.
        if (original != null)
        {
            using var raw = JsonDocument.Parse(original);
            foreach (var key in raw.RootElement.GetProperty("keys").EnumerateObject())
                b.Keys[key.Name] = new Slot { Json = key.Value.GetRawText() };
        }
        else if (doc["keys"] is JsonObject keys)
            foreach (var (k, v) in keys)
                b.Keys[k] = new Slot { Json = v?.ToJsonString() ?? "null" };
        _bundles[scope] = b;
    }

    private static string ModOf(string scope) => scope.StartsWith(LibraryProvenance.Prefix, StringComparison.Ordinal)
        ? LibraryProvenance.Authority : scope[(scope.LastIndexOf('/') + 1)..];

    // ---- access (tick thread, mod code) ----

    /// <summary>The first check of a member that reads or writes the calling mod's saved data: true for a late call (the
    /// calling mod has unloaded, or its OnBoot returned, and its thread, timer or an await that resumed after that calls;
    /// <see cref="ModContext.TryCaller"/> logs it once per mod and member). The member then answers its "nothing" value
    /// (false, empty, a value that is not stored) before any other check: a late call never resolves to another mod or to
    /// Kiln, writes nothing and deletes nothing, since its mod id's data belongs to the next load of that mod. Else
    /// <paramref name="caller"/> is the mod on the thread (null outside mod code), for <see cref="CallerMod"/>.
    /// The retired instance's own call is not late here (1.0, DECISIONS "Late calls R6: the retired instance's saved-data writes
    /// act again"): Kiln running the mod's code as it unloads can still save a player's data, as in 33.23. Every data member then
    /// goes on with 33.23's checks, and what it does is stored as JSON at once, with nothing of the mod's types kept
    /// (<see cref="Put"/>, <see cref="GetValue{T}"/>). A member that does not act for that instance says so itself, after its
    /// checks.</summary>
    internal static bool IsLate(string api, out ModContext? caller) => !ModContext.TryCallerOrRetired(api, out caller);

    /// <summary>The calling mod <see cref="IsLate"/> read, on the tick thread: throws off it, and outside mod code.</summary>
    internal static ModContext CallerMod(string api, ModContext? caller)
    {
        Services.RequireTickThread(api);
        return caller ?? throw new InvalidOperationException($"{api} must be called from a mod's code (its handlers, OnLoad or tasks)");
    }

    internal static string CheckKey(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (key.Length > 200) throw new ArgumentException("keys are at most 200 characters", nameof(key));
        return key;
    }

    internal Bundle? FindBundle(string scope) => _bundles.GetValueOrDefault(scope);

    /// <summary>The mod's bundle at <paramref name="scope"/>, made when there is none. Null when the mod is gone (it unloaded
    /// while its call ran): nothing is made or watched, and the member answers its "nothing" value.</summary>
    internal Bundle? GetBundle(string scope, ModContext mod)
    {
        EnsureOpen();
        if (!Watch(mod)) return null;
        if (!_bundles.TryGetValue(scope, out var b)) _bundles[scope] = b = new Bundle(scope, mod.Info.Id);
        return b;
    }

    /// <summary>The bundle a data member of <paramref name="mod"/> works on. A live mod's: <see cref="GetBundle"/>. The retired
    /// instance's own: nothing is watched or cached; a write makes the stored bundle, and a read or a remove of one that does
    /// not exist gets an empty bundle that is not stored.</summary>
    internal Bundle? DataBundle(string scope, ModContext mod, bool writes)
    {
        if (mod.Alive) return GetBundle(scope, mod);
        EnsureOpen();
        return writes ? GetBundleRaw(scope, mod.Info.Id) : FindBundle(scope) ?? new Bundle(scope, mod.Info.Id);
    }

    // ---- the retired instance's saved data (DECISIONS "Late calls R6: the retired instance's saved-data writes act again") ----

    /// <summary>False, logged once, when a reload of the retired <paramref name="mod"/> already runs: what that instance saves
    /// wins, so the old one's write does nothing.</summary>
    internal static bool RetiredMayWrite(string api, ModContext mod) => !ModContext.Replaced(mod) || !ModContext.LateCall(api, mod);

    /// <summary>Stores <paramref name="value"/> under a checked <paramref name="key"/>. A live mod's: the object itself, serialized
    /// at every save. The retired instance's own: its JSON, at once, through options nothing keeps (its unload has frozen what it
    /// stored before, and no later one will); a value that does not serialize leaves the stored one, logged, as the freeze at an
    /// unload does.</summary>
    internal void Put(SortedDictionary<string, Slot> keys, ModContext mod, string scope, string key, object value, Type type, string api)
    {
        if (mod.Alive)
        {
            keys[key] = new Slot { Value = value, Type = type };
            return;
        }
        if (!RetiredMayWrite(api, mod)) return;
        try
        {
            keys[key] = new Slot { Json = JsonSerializer.Serialize(value, type, Uncached()) };
        }
        catch (Exception e)
        {
            Report(mod, $"Kiln.Saves: {scope} key '{key}' could not be serialized ({e.Message}); its last saved form is kept");
        }
        finally
        {
            JsonCaches.Clear();  // the serializer's process-wide caches would keep the mod's types
        }
    }

    /// <summary>Removes a checked <paramref name="key"/>; false when there was none, or for the retired instance's own call
    /// while a reload of the mod runs.</summary>
    internal bool Drop(SortedDictionary<string, Slot> keys, ModContext mod, string key, string api) =>
        (mod.Alive || RetiredMayWrite(api, mod)) && keys.Remove(key);

    /// <summary>The value under <paramref name="key"/>, made with <c>new T()</c> when there is none. A live mod's is the stored
    /// live object; the retired instance gets a copy, and nothing is stored.</summary>
    internal T GetValue<T>(SortedDictionary<string, Slot> keys, ModContext mod, string scope, string key) where T : class, new()
    {
        if (!keys.TryGetValue(key, out var s))
        {
            if (!mod.Alive) return new T();
            keys[key] = s = new Slot();
        }
        return GetOrCreate<T>(s, mod, scope, key, create: true);
    }

    private static JsonSerializerOptions Uncached() => new() { IncludeFields = true, WriteIndented = false };

    // The retired instance's read of a stored value: a copy, so changing it saves nothing (33.23 kept it live)
    private T Detached<T>(Slot s, ModContext mod, string scope, string key, bool create) where T : class
    {
        try
        {
            var json = s.Json;
            if (s.Value != null)
                try
                {
                    json = JsonSerializer.Serialize(s.Value, s.Type ?? s.Value.GetType(), _json.GetValueOrDefault(mod.Info.Id));
                }
                catch (Exception e)
                {
                    Report(mod, $"Kiln.Saves: {scope} key '{key}' could not be serialized ({e.Message}); its last saved form is used");
                }
            var v = json == null ? null : JsonSerializer.Deserialize<T>(json, Uncached());
            if (v != null) return v;
            if (!create) throw new InvalidDataException($"{scope} key '{key}' is null");
            return Activator.CreateInstance<T>();
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{scope} key '{key}' does not read as {typeof(T).Name}: {e.Message} (the stored data is kept)", e);
        }
        finally
        {
            JsonCaches.Clear();
        }
    }

    internal IEnumerable<Bundle> BundlesWithPrefix(string prefix) =>
        _bundles.Values.Where(b => b.Scope.StartsWith(prefix, StringComparison.Ordinal));

    /// <summary>A bundle for data that arrives as JSON (no mod context: a client's carried data, Kiln.Saves' own records).</summary>
    internal Bundle GetBundleRaw(string scope, string mod)
    {
        EnsureOpen();
        if (!_bundles.TryGetValue(scope, out var b)) _bundles[scope] = b = new Bundle(scope, mod);
        return b;
    }

    /// <summary>A slot's JSON as of now: a live object is serialized, like a save does.</summary>
    internal string? JsonOf(Bundle b, Slot s, string key)
    {
        if (s.Value == null) return s.Json;
        try
        {
            s.Json = JsonSerializer.Serialize(s.Value, s.Type ?? s.Value.GetType(), _json.GetValueOrDefault(b.Mod));
        }
        catch (Exception e)
        {
            SavesRuntime.Log(LogLevel.Error, $"Kiln.Saves: {b.Scope} key '{key}' could not be serialized ({e.Message}); its last saved form is used");
        }
        return s.Json;
    }

    /// <summary>The mod's serializer options, cached under its id until it unloads. A gone mod gets new options that are not
    /// cached: its id's cache belongs to the next load, and options that saw its types would keep its assembly alive.</summary>
    internal JsonSerializerOptions JsonFor(ModContext mod)
    {
        if (!Watch(mod)) return Uncached();
        if (!_json.TryGetValue(mod.Info.Id, out var o))
            _json[mod.Info.Id] = o = Uncached();
        return o;
    }

    /// <summary>Freezes the mod's live objects when it unloads (<see cref="Retire"/>). False for a gone mod: its cleanup
    /// has run (or never will), so nothing of it may be kept.</summary>
    internal bool Watch(ModContext mod)
    {
        if (_watched.Contains(mod)) return true;
        if (!mod.TryOnRetiring(() => Retire(mod))) return false;
        _watched.Add(mod);
        return true;
    }

    /// <summary>A mod unloads: its live objects are serialized and dropped (they belong to its load context), and its
    /// serializer cache goes with them. A reload of the same mod id sees the same data.</summary>
    private void Retire(ModContext mod)
    {
        _watched.Remove(mod);
        var id = mod.Info.Id;
        var opts = _json.GetValueOrDefault(id);
        foreach (var b in _bundles.Values.Where(b => b.Mod == id))
            foreach (var (k, s) in b.Keys)
                Freeze(s, opts, mod, b.Scope, k);
        Entities.Retire(id, opts, mod);
        Instances.Retire(mod, opts);
        _json.Remove(id);
        if (opts != null) JsonCaches.Clear();
    }

    internal static void Freeze(Slot s, JsonSerializerOptions? opts, ModContext? mod, string scope, string key)
    {
        if (s.Value == null) return;
        try
        {
            s.Json = JsonSerializer.Serialize(s.Value, s.Type ?? s.Value.GetType(), opts);
        }
        catch (Exception e)
        {
            Report(mod, $"Kiln.Saves: {scope} key '{key}' could not be serialized ({e.Message}); its last saved form is kept");
        }
        s.Value = null;
        s.Type = null;
    }

    private static void Report(ModContext? mod, string text)
    {
        if (mod != null) mod.Log.Error(text);
        else SavesRuntime.Log(LogLevel.Error, text);
    }

    internal T GetOrCreate<T>(Slot s, ModContext mod, string scope, string key, bool create) where T : class
    {
        if (!mod.Alive) return Detached<T>(s, mod, scope, key, create);
        if (s.Value is T t) return t;
        var opts = JsonFor(mod);
        if (s.Value != null) Freeze(s, opts, mod, scope, key);
        T? v;
        try
        {
            v = s.Json == null ? null : JsonSerializer.Deserialize<T>(s.Json, opts);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{scope} key '{key}' does not read as {typeof(T).Name}: {e.Message} (the stored data is kept)", e);
        }
        if (v == null)
        {
            if (!create) throw new InvalidDataException($"{scope} key '{key}' is null");
            v = Activator.CreateInstance<T>();
        }
        s.Value = v;
        s.Type = typeof(T);
        return v;
    }

    // ---- staging / commit ----

    /// <summary>Captures generation <paramref name="gen"/> in memory and hands it to the <see cref="Writer"/>, which
    /// encodes its frozen instance records and writes its new blobs and pending manifest off this thread (since 0.2.0-dev.29.3;
    /// before, the tick thread wrote them here). Tick thread, right after the WorldSaving handlers (<paramref name="snapshot"/>
    /// false), and again at the snapshot staging (<paramref name="snapshot"/> true). The game's world write waits until
    /// the writer has it on disk (kiln.saves' stage barrier); without the barrier this thread writes it, as before.</summary>
    public void Stage(uint gen, SaveReason reason, bool late, bool snapshot = false, bool capturesDone = false, ulong captureSequence = 0)
    {
        var kind = late ? Staging.None : capturesDone ? Staging.CapturesDone : snapshot ? Staging.Snapshot : Staging.Request;
        if (capturesDone && reason == SaveReason.Unknown && gen == _seenGen) reason = _seenReason;  // the save's own reason
        Observe(gen, kind, reason);
        EnsureOpen();
        if (Root == null)
        {
            SavesRuntime.Log(LogLevel.Warn, "Kiln.Saves: the world has no id yet; mod data stays in memory this time");
            return;
        }
        if (gen == 0)
        {
            SavesRuntime.Log(LogLevel.Warn, "Kiln.Saves: the save's revision is unknown; mod data not written");
            return;
        }
        if (_deferred != null)
        {
            // Not read yet (review 2): an empty store must never be staged over the data on disk. The world file of this
            // save gets no generation of its own; loading it takes the newest one on disk, which is the data this world had.
            SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: generation {gen} not staged: this world's mod data is not read yet");
            return;
        }
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        // Paid changes (kiln#248): receipts that settled are taken in and their changes made, then the receipts and outcomes
        // go in their bundle, before any bundle or item record is captured (PaidChanges.cs)
        if (ReferenceEquals(this, SavesRuntime.Store)) PaidChanges.Stage(this, settled: !late && (snapshot || reason == SaveReason.Shutdown));
        Storage.Stage(gen);
        // Kiln's services write their per-character records now (19d §4.7: the final snapshot staging re-reads live state first)
        if (ReferenceEquals(this, SavesRuntime.Store)) ServiceCharacterData.RaiseStaging();
        ServiceCharacters.RaiseStaging(gen, snapshot, late, _epoch);
        var bundles = new List<(string Scope, byte[] Data)>();
        foreach (var b in _bundles.Values)
        {
            if (b.Keys.Count == 0 || b.Scope.StartsWith(CarriedStore.Prefix, StringComparison.Ordinal)) continue;
            var data = Serialize(b, _json.GetValueOrDefault(b.Mod));
            bundles.Add((b.Scope, data));
            // the exact bytes this staging serialized: what a service acknowledges once the generation is committed
            if (b.Scope.StartsWith(ServiceCharacters.Prefix, StringComparison.Ordinal)) ServiceCharacters.RaiseStaged(b.Scope, data, gen, snapshot, _epoch);
        }
        // the Gate's records (GateRecords.cs): before the entity attachments are serialized, since creatures' keys are
        // attachments of the scope kiln:gate
        var gate = GateRecords.Stage(gen);
        using (Entities.BeginLookupBatch())
            ServiceEntityData.RaiseStaging();  // Kiln services refresh their values on entities (Kiln.World's transform scale)
        foreach (var (mod, data) in Entities.Stage(_json)) bundles.Add(("entity/" + mod, data));
        bundles.AddRange(gate);
        // Settled: nothing simulates between this read and the game's snapshot (the snapshot staging, a shutdown save).
        Carried.BeginStage(gen);
        var instances = Instances.CaptureStage(gen, _json, settled: !late && (snapshot || reason == SaveReason.Shutdown),
            capturesDone: capturesDone && !late);
        var job = new SaveWriter.StageJob
        {
            Epoch = _epoch, Root = Root, WorldId = WorldId, Gen = gen, Reason = reason, Late = late, Snapshot = snapshot,
            Bundles = bundles, PrepareBundles = instances, CreatedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Kiln = Game.KilnVersion,
            Hold = Followers(kind, reason) != Staging.None,
        };
        job.TickMs = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        _stagedGens.Add(gen);
        Generation = gen;
        Storage.Track(job);
        Carried.Track(job, captureSequence);
        if (!late && WorldId is { } worldId) job.OwnedRecords = OwnedRecords.Stage(gen, worldId, bundles);
        Writer.Stage(job);
    }

    /// <summary>The stagings one save makes, in order (saves-io): the save request's (after the WorldSaving handlers), the
    /// snapshot staging (the first safe Post after it, <c>Saves.SnapshotStagingAvailable</c>) and the captures-done staging
    /// (kiln.items.storage, after the game's character captures, right before the world write). Each one replaces the one
    /// before it; only the last is the save's. <see cref="None"/>: a late staging (after the world write).</summary>
    [Flags]
    internal enum Staging
    {
        None = 0,
        Request = 1,
        Snapshot = 2,
        CapturesDone = 4,
    }

    private uint _seenGen;
    private SaveReason _seenReason;
    private Staging _seenKinds;

    /// <summary>The stagings the previous save had: a kind this build or this session does not make (no snapshot staging
    /// while the game is paused, kiln.items.storage off) is not waited for again until it comes back. Null: no save yet,
    /// the capabilities decide.</summary>
    private Staging? _learned;

    private void Observe(uint gen, Staging kind, SaveReason reason)
    {
        if (kind == Staging.None || gen == 0) return;
        if (gen != _seenGen)
        {
            if (_seenGen != 0) _learned = _seenKinds;
            _seenGen = gen;
            _seenKinds = Staging.None;
            _seenReason = reason;
        }
        _seenKinds |= kind;
    }

    /// <summary>The stagings still to come in this save after one of <paramref name="kind"/> (saves-io): while one is
    /// expected, the writer holds this staging (bounded, <see cref="SaveWriter.HoldLimit"/>) instead of writing it, so
    /// a save writes its files once.</summary>
    internal Staging Followers(Staging kind, SaveReason reason)
    {
        if (kind is Staging.None or Staging.CapturesDone) return Staging.None;
        var can = Staging.None;
        if (reason != SaveReason.Shutdown && SavesNative.ReadStatus() is { } st && (st.Features & SavesNative.CanSnapshotStage) != 0)
            can |= Staging.Snapshot;  // a shutdown without another simulation keeps the request's staging (docs)
        if (Storage.Native is { StagesAtCapturesDone: true }) can |= Staging.CapturesDone;
        var expected = can & (_learned ?? can);
        return kind == Staging.Request ? expected & (Staging.Snapshot | Staging.CapturesDone) : expected & Staging.CapturesDone;
    }

    /// <summary>A manifest's bundle list in one fixed form (scope, sha256, size; ordinal by scope), to compare two manifests.</summary>
    internal static string BundlesKey(JsonObject? list)
    {
        if (list == null) return "";
        var sb = new StringBuilder();
        foreach (var (scope, e) in list.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            sb.Append(scope).Append('\n').Append(e?["sha256"]?.GetValue<string>()).Append('\n').Append(e?["size"]?.ToJsonString()).Append('\n');
        return sb.ToString();
    }

    /// <summary>A staging or a commit that takes longer than this logs at Info, not Debug (issue #39: on a hard drive a
    /// forced write held the server for seconds at each autosave, and only a debug log said so).</summary>
    internal static double SlowMs = 250;

    internal static LogLevel TimingLevel(double ms) => ms > SlowMs ? LogLevel.Info : LogLevel.Debug;

    /// <summary>What a pending manifest says apart from its creation time.</summary>
    internal static string ManifestContent(JsonObject man)
    {
        var copy = (JsonObject)man.DeepClone();
        copy.Remove("createdUnixMs");
        return copy.ToJsonString();
    }

    // Called inside the instance pass, before a parked handler can resolve a record. Freeze each index with
    // its records. Only immutable JSON crosses to the writer, including unknown keys from a later version.
    internal Func<IEnumerable<(string Scope, byte[] Data)>> CaptureCarriedBundles()
    {
        var frozen = new List<Bundle>();
        foreach (var b in BundlesWithPrefix(CarriedStore.Prefix))
        {
            // An empty carried bundle marks a missing record. Dropping it makes a
            // damaged ledger look like a first visit on the next load.
            var copy = new Bundle(b.Scope, b.Mod);
            foreach (var (key, slot) in b.Keys) copy.Keys[key] = new Slot { Json = slot.Json };
            frozen.Add(copy);
        }
        return () => frozen.Select(b => (b.Scope, Serialize(b, null)));
    }

    private static byte[] Serialize(Bundle b, JsonSerializerOptions? opts)
    {
        var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteNumber("format", 1);
            w.WriteString("scope", b.Scope);
            w.WriteStartObject("keys");
            foreach (var (k, s) in b.Keys)
            {
                if (s.Value != null)
                {
                    try
                    {
                        s.Json = JsonSerializer.Serialize(s.Value, s.Type ?? s.Value.GetType(), opts);
                    }
                    catch (Exception e)
                    {
                        SavesRuntime.Log(LogLevel.Error, $"Kiln.Saves: {b.Scope} key '{k}' could not be serialized ({e.Message}); its last saved form is written");
                    }
                }
                if (s.Json == null) continue;
                w.WritePropertyName(k);
                w.WriteRawValue(s.Json, skipInputValidation: true);
            }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>The world file of generation <paramref name="rev"/> is complete: the <see cref="Writer"/> confirms the
    /// staged manifest (and prunes, at the 3rd, 13th, 23rd... confirmation of the process: <see cref="PruneFirst"/>) off this thread. Tick thread.
    /// The shutdown event drains the writer after it also queues the final character sidecars (SavesRuntime.Dispatch).</summary>
    public void Commit(uint rev, uint unix, SaveReason reason, bool confirmOwnedRecords = true, ulong? carriedSequence = null)
    {
        EnsureOpen();
        if (Root == null || rev == 0 || _deferred != null) return;
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!_stagedGens.Contains(rev)) Stage(rev, reason, late: true);  // the save began before Kiln.Saves was started
        if (Root == null || !_stagedGens.Contains(rev)) return;
        _stagedGens.RemoveWhere(g => g <= rev);
        ServiceCharacters.RaiseCommitted(rev, unix, _epoch);
        var job = new SaveWriter.CommitJob
        {
            Epoch = _epoch, Root = Root, WorldId = WorldId, Rev = rev, Unix = unix, Reason = reason, Prune = PrunesAt(++_commits), PruneIfCrowded = PruneIfCrowdedAt(_commits),
            WorldFile = unix == 0 ? SavesRuntime.WorldFile : null,
        };
        var owned = OwnedRecords.Commit(rev);
        if (confirmOwnedRecords) job.OwnedRecords = owned;
        else owned?.Finish(0);
        // Refresh the native path without disk I/O. A pruning interrupted by a staging or an unknown save folder
        // retries at the next confirmation, using that confirmation's folder and world identity.
        if (SavesNative.ReadStatus() is { } status)
        {
            job.SaveDir = Saves.SaveDirectory;
            job.Hosted = (status.Features & SavesNative.ClientHosted) != 0;
        }
        Generation = rev;
        Match = DataMatch.Exact;
        _libraryNewWorld = false;
        _libraryOnLoad = null;
        _loadedRevision = rev;
        _loadedUnix = unix;
        job.TickMs = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        Writer.Commit(job);
        Storage.Committed(rev);
        Carried.Committed(rev, carriedSequence);
    }

    /// <summary>Reads the bundles of <paramref name="scopes"/> that <paramref name="revision"/>'s own manifests hold (as a
    /// load selects them, never an older revision), without touching any store: no open, no load, no lock, nothing written
    /// or removed. A manifest is written whole and renamed into place and blobs are named by their hash, so a reader needs
    /// no lock. The first manifest whose asked-for blobs are whole wins; null when there is none.</summary>
    internal static Dictionary<string, JsonObject>? Peek(string root, string world, uint revision, uint unix, IReadOnlyCollection<string> scopes)
    {
        try
        {
            Io("list");
            foreach (var (file, _) in Candidates(ListManifests(Path.Combine(root, "manifests")), revision, unix))
            {
                try
                {
                    Io("read");
                    var manifest = ReadManifest(File.ReadAllBytes(file.Path), file, world);
                    var found = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                    foreach (var (scope, entry) in manifest["bundles"]!.AsObject())
                    {
                        if (!scopes.Contains(scope)) continue;
                        Io("read");
                        found[scope] = ReadBlob(scope, entry, File.ReadAllBytes(BlobPath(root, BlobHash(scope, entry))));
                    }
                    return found;
                }
                catch (Exception e) when (Unreadable(e))
                {
                    // Not whole: a staging of the same revision may be.
                }
            }
        }
        catch (Exception e) when (Unreadable(e))
        {
            // No folder yet, or not readable now: no stand-ins for this load.
        }
        return null;
    }

    // ---- files ----
    internal readonly record struct ManifestName(string Path, uint Revision, uint Unix, bool Pending, bool Displaced = false);

    internal static List<ManifestName> ListManifests(string dir) => ListManifestFiles(dir, selecting: true).Select(m => m.Name).ToList();

    /// <summary>The manifests with each file's size and last write time, from the one listing (pruning keeps what it read of a
    /// manifest per version of the file).</summary>
    internal static List<(ManifestName Name, long Size, DateTime Written)> ListManifestFiles(string dir, bool selecting = false)
    {
        var list = new List<(ManifestName, long, DateTime)>();
        var folder = new DirectoryInfo(dir);
        foreach (var info in folder.EnumerateFiles("*.json"))
        {
            var f = System.IO.Path.Combine(dir, info.Name);
            var n = System.IO.Path.GetFileNameWithoutExtension(f);
            var saved = n.IndexOf(".saved-", StringComparison.Ordinal);
            if (saved > 0)
            {
                if (n.Length != saved + 7 + 64 || !n[(saved + 7)..].All(char.IsAsciiHexDigitLower)) continue;
                n = n[..saved];
            }
            var pending = n.EndsWith(".pending", StringComparison.Ordinal);
            var dash = n.IndexOf('-');
            uint rev, unix = 0;
            if (pending)
            {
                if (!uint.TryParse(n[..^8], out rev)) continue;
            }
            else if (dash <= 0 || !uint.TryParse(n[..dash], out rev) || !uint.TryParse(n[(dash + 1)..], out unix)) continue;
            // Native restore retires competing canonical names. A shortened copy must
            // never win the next load. Keep its data for inspection by deferring GC.
            if (n != (pending ? $"{rev:D10}.pending" : $"{rev:D10}-{unix}"))
            {
                if (selecting) continue;
                throw new InvalidDataException($"Noncanonical manifest name {info.Name}");
            }
            list.Add((new ManifestName(f, rev, unix, pending, saved > 0), info.Length, info.LastWriteTimeUtc));
        }
        return list;
    }

    internal static string PendingPath(string root, uint rev) => Path.Combine(root, "manifests", $"{rev:D10}.pending.json");
    internal static string CommittedPath(string root, uint rev, uint unix) => Path.Combine(root, "manifests", $"{rev:D10}-{unix}.json");
    internal static string BlobPath(string root, string sha) => Path.Combine(root, "blobs", sha[..2], sha + ".json");
    internal string BlobPath(string sha) => BlobPath(Root!, sha);

    internal static void WriteAtomic(string path, byte[] data)
    {
        var disk = new DiskTime();
        WriteAtomic(path, data, ref disk);
    }

    /// <summary>How a file of the save path reaches the disk before its rename (saves-io).</summary>
    internal enum Durability
    {
        /// <summary>Written to the system only: an unchanged generation's pending manifest and confirmation (class remarks).</summary>
        Lazy,
        /// <summary>Written through (FILE_FLAG_WRITE_THROUGH): its data is on the disk when the write returns, without
        /// an explicit FlushFileBuffers per file. Its same-volume rename also uses MOVEFILE_WRITE_THROUGH, independently of
        /// the pending manifest's flush. Blobs, confirmations, a character's sidecar.</summary>
        Through,
        /// <summary>Written through, renamed, then forced through the still-open handle (FlushFileBuffers covers its data
        /// and metadata): a staging's pending manifest, the one forced write of a save, after its blobs.</summary>
        Forced,
    }

    /// <summary>Writes <paramref name="data"/> to a temp name, makes it durable as <paramref name="how"/> says and renames
    /// it into place; each step's time goes into <paramref name="disk"/>. <paramref name="force"/> false is
    /// <see cref="Durability.Lazy"/>, true <see cref="Durability.Forced"/>.</summary>
    internal static void WriteAtomic(string path, byte[] data, ref DiskTime disk, bool force = true) =>
        WriteAtomic(path, data, ref disk, force ? Durability.Forced : Durability.Lazy);

    internal static void WriteAtomic(string path, byte[] data, ref DiskTime disk, Durability how)
    {
        var force = how == Durability.Forced;
        var tmp = $"{path}.tmp-{Environment.ProcessId}-{Interlocked.Increment(ref _tmpCounter)}";
        var t = System.Diagnostics.Stopwatch.GetTimestamp();
        Io("create");
        // The complete temp file is renamed with this handle still open. A forced manifest's ONE flush must cover its
        // installed name too, not only the temp file's data. Readers only see the complete bytes after the rename.
        var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.Read | FileShare.Delete, 1 << 16,
                                how == Durability.Lazy ? FileOptions.None : FileOptions.WriteThrough);
        var ms = Since(t);
        disk.CreateMs += ms;
        disk.Note("creating", path, ms);
        try
        {
            t = System.Diagnostics.Stopwatch.GetTimestamp();
            fs.Write(data);
            fs.Flush(flushToDisk: false);  // drain FileStream's buffer; non-lazy writes use FILE_FLAG_WRITE_THROUGH
            ms = Since(t);
            disk.WriteMs += ms;
            disk.Note("writing", path, ms);

            t = System.Diagnostics.Stopwatch.GetTimestamp();
            Io("rename");
            if (how == Durability.Through && OperatingSystem.IsWindows())
                MoveThrough(tmp, path);
            else
                File.Move(tmp, path, overwrite: true);
            ms = Since(t);
            disk.RenameMs += ms;
            disk.Note("renaming", path, ms);

            if (force)
            {
                t = System.Diagnostics.Stopwatch.GetTimestamp();
                Io("flush");
                fs.Flush(flushToDisk: true);  // NTFS file data AND metadata, after installing the manifest's final name
                ms = Since(t);
                disk.FlushMs += ms;
                disk.Note("forcing to disk", path, ms);
                Interlocked.Increment(ref FilesForced);
            }
            else if (how == Durability.Through)
            {
                disk.Through++;
                Interlocked.Increment(ref FilesThrough);
            }
            else
            {
                disk.Unforced++;
            }
        }
        finally
        {
            t = System.Diagnostics.Stopwatch.GetTimestamp();
            fs.Dispose();
            ms = Since(t);
            disk.CloseMs += ms;
            disk.Note("closing", path, ms);
        }
        disk.Files++;
        Interlocked.Increment(ref FilesWritten);
    }

    // FILE_FLAG_WRITE_THROUGH applies to the file's writes, not a later File.Move (which opens a different handle).
    // Blobs, confirmations and sidecars need a durable final name of their OWN: flushing another file is not a volume
    // flush. No COPY_ALLOWED: the temp name is in the same directory, so this must stay an atomic, same-volume rename.
    private static void MoveThrough(string from, string to)
    {
        // kiln-game-value: not a game value: Win32 MoveFileExW MOVEFILE_REPLACE_EXISTING and MOVEFILE_WRITE_THROUGH flags.
        const uint ReplaceExisting = 0x1, WriteThrough = 0x8;
        if (!MoveFileExW(ExtendedPath(from), ExtendedPath(to), ReplaceExisting | WriteThrough))
        {
            var error = Marshal.GetLastPInvokeError();
            throw new IOException($"Durable rename failed: {new Win32Exception(error).Message}", new Win32Exception(error));
        }
    }

    private static string ExtendedPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal)) return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string existing, string replacement, uint flags);

    private static double Since(long t) => System.Diagnostics.Stopwatch.GetElapsedTime(t).TotalMilliseconds;

    internal readonly record struct Header(Guid Guid, uint Revision, uint Unix);

    internal static Header? ReadHeader(string? file)
    {
        if (file == null) return null;
        try
        {
            Io("read");
            using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> b = stackalloc byte[0x24];
            if (f.Read(b) != b.Length || b[0] != (byte)'S' || b[1] != (byte)'V' || b[2] != (byte)'2' || b[3] != (byte)'C') return null;
            return new Header(new Guid(b.Slice(0x0C, 16)), BitConverter.ToUInt32(b[0x1C..]), BitConverter.ToUInt32(b[0x20..]));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Backups must carry a generation the loader will actually use. A pending manifest can be a newer
    // staging of the same revision after rollback. An undated confirmation has only the same evidence
    // as a staging once the game file's time is known. Never substitute a different known timestamp.
    internal static IEnumerable<(ManifestName m, DataMatch match)> Candidates(List<ManifestName> all, uint rev, uint unix, bool older = false)
    {
        var same = all.Where(m => m.Revision == rev && !m.Displaced).ToList();
        if (unix != 0)
            foreach (var m in same.Where(m => !m.Pending && m.Unix == unix))
                yield return (m, DataMatch.Exact);
        foreach (var m in same.Where(m => m.Pending))
            yield return (m, DataMatch.Staged);
        foreach (var m in same.Where(m => !m.Pending && m.Unix == 0))
            yield return (m, DataMatch.Staged);
        if (unix == 0)
        {
            // A lost header cannot distinguish a replay from an earlier branch of this revision.
            // The largest timestamp need not be the last save (a clock can run backwards).
            var dated = same.Where(m => m.Unix != 0).Take(2).ToArray();
            if (dated.Length == 1) yield return (dated[0], DataMatch.Staged);
        }
        if (!older) yield break;
        if (unix != 0)
        {
            // A rollback can reuse the only pending filename before the previous write was
            // confirmed. Recover one displaced staging, never guess between several copies.
            var saved = all.Where(m => m.Displaced && m.Revision == rev && (m.Unix == 0 || m.Unix == unix)).Take(2).ToArray();
            if (saved.Length == 1) yield return (saved[0], DataMatch.Staged);
        }
        foreach (var m in all.Where(m => !m.Pending && !m.Displaced && m.Revision < rev).OrderByDescending(m => m.Revision).ThenByDescending(m => m.Unix))
            yield return (m, DataMatch.Older);
    }

    /// <summary>The first candidate for the backup's revision that will actually load, including blob checks.</summary>
    internal string? UsableManifest(uint rev, uint unix, string? expected = null)
    {
        if (Root == null) return null;
        var all = ListManifests(Path.Combine(Root, "manifests"));
        foreach (var (candidate, _) in Candidates(all, rev, unix))
            if (TryLoadManifest(candidate, out _, out _, expected)) return candidate.Path;
        return null;
    }

    internal IEnumerable<string> BlobsOf(string manifest)
    {
        if (JsonNode.Parse(File.ReadAllBytes(manifest))?["bundles"] is not JsonObject list) yield break;
        foreach (var (scope, entry) in list)
            yield return BlobPath(BlobHash(scope, entry));
    }
}

/// <summary>System.Text.Json keeps the metadata of every type it serialized in process-wide caches, which keeps an
/// unloaded mod's load context alive even when each mod had its own options. Its hot-reload hook
/// (<c>JsonSerializerOptionsUpdateHandler.ClearCache</c>, what MetadataUpdateHandler calls) drops those caches; Kiln.Saves
/// calls it when a mod whose data it serialized unloads. Other users only lose warm caches.</summary>
internal static class JsonCaches
{
    private static readonly System.Reflection.MethodInfo? ClearCache = typeof(JsonSerializerOptions).Assembly
        .GetType("System.Text.Json.JsonSerializerOptionsUpdateHandler")
        ?.GetMethod("ClearCache", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

    private static bool _warned;

    public static void Clear()
    {
        try
        {
            if (ClearCache != null) ClearCache.Invoke(null, [null]);
            else if (!_warned)
            {
                _warned = true;
                SavesRuntime.Log(LogLevel.Warn, "Kiln.Saves: System.Text.Json's cache reset was not found; an unloaded mod's types may stay in memory");
            }
        }
        catch (Exception e)
        {
            if (!_warned) SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: resetting System.Text.Json's caches failed: {e.Message}");
            _warned = true;
        }
    }
}
