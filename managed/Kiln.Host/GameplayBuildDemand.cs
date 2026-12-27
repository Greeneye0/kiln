// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Kiln.Host;

/// <summary>Parts of Kiln that do something in the game only once an installed mod uses them. The client reads' bits are
/// native/services/client_reads_internal.h's.</summary>
[Flags]
internal enum KilnUses : uint
{
    None = 0,
    Character = 1,
    OtherPlayers = 2,
    Weather = 4,
    ClientReads = Character | OtherPlayers | Weather,
    Overlays = 8,
    All = ClientReads | Overlays,
}

// Optional native service access: Kiln.Host must not acquire a reference to Kiln.Gameplay.
internal static class GameplayBuildDemand
{
    // Optional service facades that themselves consume gameplay events/rules. Keep this explicit: following every
    // shared Kiln.* dependency would make an unrelated facade count as using every service.
    internal const uint HostReady=0; // KilnGameplayApi.request_hooks announcement; no hook bits
    private static uint GroupsForReference(string? name) => name switch {
        "Kiln.Gameplay" => 31u,
        "Kiln.Creatures" => 8u, // CreatureVariants natural-spawn events/replacements
        // Kiln.Rules: none. Its BuildEvent (KeepBuildsOutsideBases) is followed only while an applied rule set keeps
        // builds, and asks at that moment (a safe Pre while a world runs); most rules mods never touch building.
        "Kiln.Quests" => 7u, // craft/build objectives
        "Kiln.Blocks" => 15u, // NPC variants and declarative craft/build objectives
        _ => 0u,
    };
    internal static uint GroupsFor(Assembly assembly) =>
        assembly.GetReferencedAssemblies().Aggregate(0u,(mask,n)=>mask|GroupsForReference(n.Name));

    internal static unsafe void Request(IHostServices host, ulong owner, uint demand=31)
    {
        var table = (byte*)host.Service("kiln.gameplay", 1);
        // KilnGameplayApi: request_build stays at 128, request_hooks follows at 136.
        var offset = 8 + 15 * sizeof(nint);
        if (table == null || *(uint*)table < offset + sizeof(nint) || *(uint*)(table + 4) < 1) return;
        if (*(uint*)table >= 144) {
            var groups = *(delegate* unmanaged[Cdecl]<ulong, uint, int>*)(table + 136);
            if (groups != null) {
                if (groups(owner,demand) != 0) host.Log(LogLevel.Warn,$"mod owner {owner}: gameplay hook demand refused (see group capability rows)");
                return;
            }
        }
        if((demand & 1)==0) return; // Old service already installs the four other groups at startup.
        var request = *(delegate* unmanaged[Cdecl]<ulong, int>*)(table + offset);
        if (request != null && request(owner) != 0)
            host.Log(LogLevel.Warn, $"mod owner {owner}: gameplay.build_hooks request refused: {Kiln.Capabilities.Why("gameplay.build_hooks")}");
    }

    // Character overlays (1.0): the game's G-buffer shaders get Kiln's overlay block only when an installed mod uses
    // overlays, and must know before the game makes them. A mod that sets a layer names Kiln.OverlayLayer. kiln.ui's
    // private service takes the answer; a dedicated server has no such service and needs no shader.
    internal static unsafe void DemandOverlays(IHostServices host)
    {
        var table = (byte*)host.Service("kiln.internal.ui.overlay", 1);
        if (table == null || *(uint*)table < 8 + sizeof(nint)) return;
        var demand = *(delegate* unmanaged[Cdecl]<void>*)(table + 8);
        if (demand != null) demand();
    }

    // Reads of the game client that follow the game only for a mod (1.0; native/services/client_reads_internal.h): the
    // character this player plays (kept from the main menu on, so a mod's first call would come too late), the other
    // players and the weather at the player. Each service takes the bits it knows; a dedicated server has neither table.
    internal static unsafe void DemandClientReads(IHostServices host, uint reads)
    {
        foreach (var service in (ReadOnlySpan<string>)["kiln.internal.client_reads.characters", "kiln.internal.client_reads.time"])
        {
            var table = (byte*)host.Service(service, 1);
            if (table == null || *(uint*)table < 8 + sizeof(nint)) continue;
            var demand = *(delegate* unmanaged[Cdecl]<uint, void>*)(table + 8);
            if (demand != null) demand(reads);
        }
    }

    internal static void Demand(IHostServices host, KilnUses uses)
    {
        if ((uses & KilnUses.Overlays) != 0) DemandOverlays(host);
        if ((uses & KilnUses.ClientReads) != 0) DemandClientReads(host, (uint)(uses & KilnUses.ClientReads));
    }

    // Every call of these members names the type: as its receiver or in its signature.
    private static KilnUses UsesOf(MetadataReader metadata)
    {
        var uses = KilnUses.None;
        foreach (var handle in metadata.TypeReferences)
        {
            var type = metadata.GetTypeReference(handle);
            if (!metadata.StringComparer.Equals(type.Namespace, "Kiln")) continue;
            uses |= metadata.GetString(type.Name) switch {
                "OverlayLayer" => KilnUses.Overlays,
                "LocalCharacter" => KilnUses.Character,                // Client.TryGetCharacter
                "ClientPlayer" => KilnUses.OtherPlayers,               // Client.TryGetOtherPlayers
                "ClientWeather" or "LocalWeather" => KilnUses.Weather,
                _ => KilnUses.None,
            };
        }
        return uses;
    }

    /// <summary>What a loaded mod assembly uses of <see cref="KilnUses"/>; one whose metadata cannot be read counts as using
    /// everything.</summary>
    internal static unsafe KilnUses UsesOf(Assembly assembly) =>
        assembly.TryGetRawMetadata(out var blob, out var length) ? UsesOf(new MetadataReader(blob, length)) : KilnUses.All;
    // kiln.internal.world.rides (kiln_world_rides_internal.h): an admitted mod boards riders, so kiln.world puts a ride's
    // code hooks in at the server's start instead of in the first ride's step.
    internal static unsafe void ExpectRiders(IHostServices host)
    {
        var table = (byte*)host.Service("kiln.internal.world.rides", 1);
        if (table == null || *(uint*)table < 8 + sizeof(nint) || *(uint*)(table + 4) != 1) return;
        var expect = *(delegate* unmanaged[Cdecl]<void>*)(table + 8);
        if (expect != null) expect();
    }

    // Reads what the demand pass left unread: it stops reading a mod once it needs every group, so a helper may not have
    // been seen (MetadataPass.BoardsRiders, DamagesTerrain). An unreadable file says nothing: the first use then pays.
    internal static void LookForFirstUses(IEnumerable<string> entries, MetadataPass pass)
    {
        var shared = Path.GetDirectoryName(typeof(ModManager).Assembly.Location)!;
        foreach (var entry in entries)
        {
            try
            {
                foreach (var dll in Directory.GetFiles(Path.GetDirectoryName(entry)!, "*.dll"))
                {
                    if (pass.BoardsRiders && pass.DamagesTerrain) return;
                    var name = Path.GetFileName(dll);
                    if (name.StartsWith("Kiln.", StringComparison.Ordinal) && File.Exists(Path.Combine(shared, name))) continue;
                    try { pass.References(dll); }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }  // only a head start: nothing here may keep a mod or the server from starting
        }
    }

    // Cache only metadata, not dependency closure: exports differ between admitted mods. A changed identity is read
    // again. Bounds make uncertain/oversized input conservative demand, never evidence that no hooks are needed.
    internal sealed class MetadataPass
    {
        private readonly record struct Identity(string Path,long Length,long Written,long Created);
        private readonly Dictionary<Identity,string[]?> _cache=new();
        private long _bytes;
        internal int AssembliesRead { get; private set; }
        /// <summary>What the assemblies read in this pass use; everything when one could not be read.</summary>
        internal KilnUses Uses { get; set; }
        /// <summary>An assembly read so far calls Kiln.RideSeats.Board, the way a mod seats a rider on a creature.</summary>
        internal bool BoardsRiders { get; private set; }
        /// <summary>An assembly read so far calls Kiln.Terrain.Damage.</summary>
        internal bool DamagesTerrain { get; private set; }
        internal string[] References(string path)
        {
            path=Path.GetFullPath(path);
            if(OperatingSystem.IsWindows()) path=path.ToUpperInvariant();
            var info=new FileInfo(path);
            var key=new Identity(path,info.Length,info.LastWriteTimeUtc.Ticks,info.CreationTimeUtc.Ticks);
            if(_cache.TryGetValue(key,out var cached))
                return cached ?? throw new BadImageFormatException("cached unreadable assembly: "+path);
            if(AssembliesRead>=4096 || key.Length>64L*1024*1024 || _bytes+key.Length>256L*1024*1024)
                throw new IOException("gameplay metadata pass budget reached (4096 files / 64 MiB per file / 256 MiB total)");
            ++AssembliesRead; _bytes+=key.Length;
            try {
                using var stream=File.OpenRead(path);
                using var pe=new PEReader(stream);
                var refs=pe.HasMetadata ? ReadReferences(pe.GetMetadataReader()) : [];
                if (pe.HasMetadata) Uses |= UsesOf(pe.GetMetadataReader());
                if(pe.HasMetadata) NoteCalls(pe.GetMetadataReader());
                info.Refresh();
                if(!info.Exists || info.Length!=key.Length || info.LastWriteTimeUtc.Ticks!=key.Written || info.CreationTimeUtc.Ticks!=key.Created)
                    throw new IOException("assembly changed during gameplay metadata pass: "+path);
                _cache[key]=refs;
                return refs;
            } catch { _cache[key]=null; throw; }
        }
        /// <summary>Every assembly name the assemblies read so far reference.</summary>
        internal string[] ReferencedNames() =>
            _cache.Values.Where(v => v is not null).SelectMany(v => v!).Distinct(StringComparer.Ordinal).ToArray();
        private static string[] ReadReferences(MetadataReader metadata) => metadata.AssemblyReferences
            .Select(h=>metadata.GetString(metadata.GetAssemblyReference(h).Name)).ToArray();
        // The calls whose first use Kiln prepares for at the server's start, by the names the assembly refers to. A row an
        // obfuscator broke ends the look: the demand above comes from the references alone and must not change with it.
        private void NoteCalls(MetadataReader metadata)
        {
            try
            {
                foreach (var handle in metadata.MemberReferences)
                {
                    var member = metadata.GetMemberReference(handle);
                    if (member.Parent.Kind != HandleKind.TypeReference) continue;
                    var type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
                    if (!metadata.StringComparer.Equals(type.Namespace, "Kiln")) continue;
                    if (metadata.StringComparer.Equals(type.Name, "RideSeats") && metadata.StringComparer.Equals(member.Name, "Board"))
                        BoardsRiders = true;
                    else if (metadata.StringComparer.Equals(type.Name, "Terrain") && metadata.StringComparer.Equals(member.Name, "Damage"))
                        DamagesTerrain = true;
                }
            }
            catch (Exception) { }
        }
    }

    // Startup demand must precede the first world even on dedicated servers, whose ordinary OnLoad runs at Pre.
    // Inspect metadata only: do not instantiate a mod or run its module initializer/OnLoad earlier.
    internal static uint GroupsFor(string entry, IEnumerable<string> exportedAssemblies, MetadataPass? pass=null)
    {
        pass ??= new MetadataPass();
        var pending = new Queue<string>(); pending.Enqueue(entry);
        // A shipped helper can be loaded by name in OnLoad, without an AssemblyRef from the entry assembly.
        // Conservatively inspect those helpers too, before the first world; actual loads are checked again.
        int helpers=0;
        foreach (var helper in Directory.EnumerateFiles(Path.GetDirectoryName(entry)!, "*.dll"))
        {
            if(++helpers>4096) throw new IOException("gameplay preflight helper-count budget reached");
            var name = Path.GetFileName(helper);
            if (name.StartsWith("Kiln.", StringComparison.Ordinal) &&
                File.Exists(Path.Combine(Path.GetDirectoryName(typeof(ModManager).Assembly.Location)!, name))) continue;
            pending.Enqueue(helper);
        }
        uint demand=0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var exports = exportedAssemblies.ToArray();
        while (pending.TryDequeue(out var path))
        {
            if (!seen.Add(path)) continue;
            foreach (var name in pass.References(path))
            {
                demand |= GroupsForReference(name);
                if(demand==31 && pass.Uses==KilnUses.All) return demand;   // nothing more to find
                if (name != Path.GetFileName(name) || name.Contains('\\')) continue;
                // Match the loader: shared Kiln.* assemblies are provided by the host, not the mod's own folder.
                if (name.StartsWith("Kiln.", StringComparison.Ordinal) &&
                    File.Exists(Path.Combine(Path.GetDirectoryName(typeof(ModManager).Assembly.Location)!, name + ".dll"))) continue;
                var own = Path.Combine(Path.GetDirectoryName(path)!, name + ".dll");
                if (File.Exists(own)) pending.Enqueue(own);
                else if (exports.FirstOrDefault(p => Path.GetFileNameWithoutExtension(p).Equals(name, StringComparison.OrdinalIgnoreCase) && File.Exists(p)) is { } exported)
                    pending.Enqueue(exported);
            }
        }
        return demand;
    }
}

internal sealed partial class ModManager
{
    internal void PrepareGameplayHooks()
    {
        using var timed = StartTimes.Measure(_host.Log, "looking at the mod packages again and reading the mods' references");
        if (PackageContentBootstrap.TakePrepared() is { } prepared) _packages = prepared;
        PreparePackageFiles();
        // Zero is an ABI-pinned announcement, not demand. Old tables ignore it through the size-checked adapter.
        GameplayBuildDemand.Request(_host,0,GameplayBuildDemand.HostReady);
        var timer=Stopwatch.StartNew();
        var metadata=new GameplayBuildDemand.MetadataPass();
        var candidates = BootCandidates(); // Same profile/disabled/duplicate rules as the boot admission pass.
        var roles = ResolveBootRoles(candidates, out _);
        var admitted = candidates.Where(c => roles.ContainsKey(c.Directory)).ToArray();
        _bootAdmitted = admitted;  // and the references read below: what ModPrefetch reads ahead of the first load
        foreach (var (manifest, directory) in admitted)
        {
            try
            {
                var dependencies = new HashSet<string>(StringComparer.Ordinal);
                void AddDependencies(Manifest m) {
                    foreach (var d in m.Dependencies)
                        if (dependencies.Add(d.Id) && admitted.FirstOrDefault(c => c.Manifest.Id == d.Id).Manifest is { } dependency)
                            AddDependencies(dependency);
                }
                AddDependencies(manifest);
                uint demand=Directory.Exists(Path.Combine(directory,"blocks")) ? 15u : 0u;
                if (Directory.Exists(Path.Combine(directory,"quests"))) demand |= 7u;
                if(manifest.HasCode) demand |= GameplayBuildDemand.GroupsFor(Path.Combine(directory, manifest.EntryAssembly),
                        admitted.Where(c => dependencies.Contains(c.Manifest.Id))
                            .SelectMany(c => c.Manifest.Exports.Select(f => Path.Combine(c.Directory, f))),metadata);
                if(demand==0) continue;
                var owner = _host.OwnerCreate("mod:" + manifest.Id);
                try { GameplayBuildDemand.Request(_host, owner,demand); }
                finally { _host.OwnerRevoke(owner); }
            }
            catch (Exception e) when (e is IOException or BadImageFormatException or UnauthorizedAccessException)
            {
                _host.Log(LogLevel.Warn, $"mod {manifest.Id}: gameplay preflight could not read assembly references: {e.Message}; conservatively requesting all hook groups before the world");
                // Unknown metadata must not discard demand or defer building protection until the next world.
                metadata.Uses = KilnUses.All;
                var owner = _host.OwnerCreate("mod:" + manifest.Id);
                try { GameplayBuildDemand.Request(_host, owner); }
                finally { _host.OwnerRevoke(owner); }
            }
        }
        GameplayBuildDemand.Demand(_host, metadata.Uses);
        _bootReferences = metadata.ReferencedNames();
        _host.Log(LogLevel.Info,$"gameplay pre-world demand: {metadata.AssembliesRead} assemblies read in {timer.Elapsed.TotalMilliseconds:F1} ms");
        // After the names and the line above: looking for first uses may read a helper more.
        var read = metadata.AssembliesRead;
        timer.Restart();
        GameplayBuildDemand.LookForFirstUses(admitted.Where(c => c.Manifest.HasCode)
            .Select(c => Path.Combine(c.Directory, c.Manifest.EntryAssembly)), metadata);
        if (metadata.BoardsRiders) GameplayBuildDemand.ExpectRiders(_host);
        Kiln.FirstUse.TerrainDamage = metadata.DamagesTerrain;  // read by Kiln.Abilities' start, before the mods load
        if (metadata.BoardsRiders || metadata.DamagesTerrain || metadata.AssembliesRead != read)
            _host.Log(LogLevel.Info, $"first uses to prepare at the start: RideSeats.Board {(metadata.BoardsRiders ? "yes" : "no")}, " +
                $"Terrain.Damage {(metadata.DamagesTerrain ? "yes" : "no")} ({metadata.AssembliesRead - read} more assemblies read in {timer.Elapsed.TotalMilliseconds:F1} ms)");
    }
}
