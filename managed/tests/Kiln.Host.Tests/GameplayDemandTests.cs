// SPDX-License-Identifier: MIT
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.Host;
using Xunit;
namespace Kiln.Host.Tests;

public sealed class GameplayDemandMod : Mod
{
    public static Type GameplayReference() => typeof(Gameplay);
    public override void OnBoot(BootContext boot) => Log.Info("gameplay-demand-onboot");
    public override void OnLoad() => Log.Info("gameplay-demand-onload");
}

public sealed unsafe class GameplayDemandTests : ModsFixture
{
    private static FakeHost? _host;
    private static int _requests, _announcements; private static uint _groups;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RequestGroups(ulong owner,uint groups) { if(groups==0) { ++_announcements; return 0; } ++_requests; _groups=groups; _host!.Log(LogLevel.Info,$"gameplay-demand-request:{owner}"); return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Request(ulong owner) { ++_requests; _host!.Log(LogLevel.Info, $"gameplay-demand-request:{owner}"); return 0; }

    [Theory]
    [InlineData(true,136)]
    [InlineData(false,136)]
    [InlineData(true,144)]
    [InlineData(false,144)]
    public void Loaded_assembly_requests_in_its_owner_name_before_OnLoad_only_if_it_references_gameplay(bool gameplay,int size)
    {
        var host=new FakeHost(); _host=host; _requests=0; _groups=0;
        var table=(byte*)NativeMemory.AllocZeroed((nuint)size); *(uint*)table=(uint)size; *(uint*)(table+4)=1;
        *(nint*)(table+128)=(nint)(delegate* unmanaged[Cdecl]<ulong,int>)&Request;
        if(size==144) *(nint*)(table+136)=(nint)(delegate* unmanaged[Cdecl]<ulong,uint,int>)&RequestGroups;
        host.Services["kiln.gameplay"]=(nint)table;
        try {
            if(gameplay) {
                var dir=WriteManifest("demand", """{"id":"demand","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Demand.dll","entryType":"Kiln.Host.Tests.GameplayDemandMod"}""");
                File.Copy(typeof(GameplayDemandMod).Assembly.Location, Path.Combine(dir,"Demand.dll"));
            } else InstallHello();
            using var mods=NewManager(host); mods.LoadAll();
            Assert.Equal(gameplay ? 1 : 0,_requests);
            Assert.Equal(gameplay && size==144 ? 31u : 0u,_groups);
            if(gameplay) {
                Assert.True(host.Has($"gameplay-demand-request:{mods.Find("demand")!.Owner}"),host.Dump());
                Assert.True(host.Lines.FindIndex(x=>x.Contains("gameplay-demand-request:")) < host.Lines.FindIndex(x=>x.Contains("gameplay-demand-onload")),host.Dump());
            }
        } finally { NativeMemory.Free(table); _host=null; }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void Startup_preflight_requests_before_any_mod_executes(bool gameplay, bool sidecar)
    {
        var host=new FakeHost(); _host=host; _requests=0;
        var table=(byte*)NativeMemory.AllocZeroed(136); *(uint*)table=136; *(uint*)(table+4)=1;
        *(nint*)(table+128)=(nint)(delegate* unmanaged[Cdecl]<ulong,int>)&Request;
        host.Services["kiln.gameplay"]=(nint)table;
        try {
            if(gameplay) {
                var dir=WriteManifest("demand", """{"id":"demand","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Demand.dll","entryType":"Kiln.Host.Tests.GameplayDemandMod"}""");
                File.Copy(typeof(GameplayDemandMod).Assembly.Location, Path.Combine(dir,"Demand.dll"));
            } else InstallHello();
            using var mods=NewManager(host);
            if(sidecar) File.Copy(typeof(GameplayDemandMod).Assembly.Location,Path.Combine(ModsDir,"hello","GameplayHelper.dll"));
            var prepare=typeof(ModManager).GetMethod("PrepareGameplayHooks",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(prepare); prepare.Invoke(mods,null);
            Assert.Equal(gameplay || sidecar ? 1 : 0,_requests); Assert.False(host.Has("gameplay-demand-onload"));
            Assert.DoesNotContain(typeof(ModManager).Assembly.GetReferencedAssemblies(), a => a.Name == "Kiln.Gameplay");
        } finally { NativeMemory.Free(table); _host=null; }
    }
    [Fact]
    public void Boot_author_requests_before_OnBoot_and_normal_load_repeats_in_its_own_owner()
    {
        var host=new FakeHost(); _host=host; _requests=0;
        var table=(byte*)NativeMemory.AllocZeroed(136); *(uint*)table=136; *(uint*)(table+4)=1;
        *(nint*)(table+128)=(nint)(delegate* unmanaged[Cdecl]<ulong,int>)&Request;
        host.Services["kiln.gameplay"]=(nint)table;
        try {
            var dir=WriteManifest("demand", """{"id":"demand","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Demand.dll","entryType":"Kiln.Host.Tests.GameplayDemandMod"}""");
            File.Copy(typeof(GameplayDemandMod).Assembly.Location, Path.Combine(dir,"Demand.dll"));
            using var mods=NewManager(host);
            var boot=new BootContext("demand",1,BootRoles.DedicatedServer,new UnavailableGameData());
            Assert.True(mods.RunBootAuthor(Manifest.Read(dir),dir,77,boot,out var why),why);
            Assert.Equal(1,_requests); Assert.True(host.Has("gameplay-demand-request:77"));
            Assert.True(host.Lines.FindIndex(x=>x.Contains("gameplay-demand-request:")) < host.Lines.FindIndex(x=>x.Contains("gameplay-demand-onboot")));
            mods.LoadAll(); Assert.Equal(2,_requests);
        } finally { NativeMemory.Free(table); _host=null; }
    }

    [Theory]
    [InlineData(typeof(Creatures),8u)] [InlineData(typeof(Rules),0u)] [InlineData(typeof(Quests),7u)] [InlineData(typeof(BootDefinitions),15u)]
    public void Shared_facade_references_count_their_indirect_gameplay_consumers(Type facade,uint expected)
    {
        var a=System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(new System.Reflection.AssemblyName("FacadeProbe"+Guid.NewGuid().ToString("N")),System.Reflection.Emit.AssemblyBuilderAccess.RunAndCollect);
        var type=a.DefineDynamicModule("main").DefineType("Probe");
        var method=type.DefineMethod("Reference",System.Reflection.MethodAttributes.Public|System.Reflection.MethodAttributes.Static,facade,Type.EmptyTypes);
        var il=method.GetILGenerator(); il.Emit(System.Reflection.Emit.OpCodes.Ldnull); il.Emit(System.Reflection.Emit.OpCodes.Ret); type.CreateType();
        var demand=GameplayBuildDemand.GroupsFor(a); Assert.Equal(expected,demand);
        var host=new FakeHost(); _host=host; _groups=0;
        var table=(byte*)NativeMemory.AllocZeroed(144); *(uint*)table=144; *(uint*)(table+4)=1;
        *(nint*)(table+136)=(nint)(delegate* unmanaged[Cdecl]<ulong,uint,int>)&RequestGroups;
        host.Services["kiln.gameplay"]=(nint)table;
        try { GameplayBuildDemand.Request(host,77,demand); Assert.Equal(expected,_groups); }
        finally { NativeMemory.Free(table); _host=null; }
    }

    [Theory]
    [InlineData("blocks",15u)]
    [InlineData("quests",7u)]
    public void Data_only_folders_prearm_their_declarative_gameplay_consumers(string folder,uint expected)
    {
        var host=new FakeHost(); _host=host; _groups=0;
        var dir=WriteManifest("data", """{"id":"data","version":"1.0.0","apiVersion":"0.2"}""");
        Directory.CreateDirectory(Path.Combine(dir,folder));
        var table=(byte*)NativeMemory.AllocZeroed(144); *(uint*)table=144; *(uint*)(table+4)=1;
        *(nint*)(table+136)=(nint)(delegate* unmanaged[Cdecl]<ulong,uint,int>)&RequestGroups;
        host.Services["kiln.gameplay"]=(nint)table;
        try { using var mods=NewManager(host); mods.PrepareGameplayHooks(); Assert.Equal(expected,_groups); }
        finally { NativeMemory.Free(table); _host=null; }
    }

    private static int _boarding;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ExpectRiders() => ++_boarding;

    // Never run: the preflight only reads the reference this makes to Kiln.RideSeats.Board.
    internal static RideSnapshot BoardsARider() => RideSeats.Board(default, default);

    // An assembly that uses Kiln.Gameplay and seats nobody.
    private static void SaveGameplayUser(string path)
    {
        var builder = new System.Reflection.Emit.PersistedAssemblyBuilder(new System.Reflection.AssemblyName(Path.GetFileNameWithoutExtension(path)), typeof(object).Assembly);
        var type = builder.DefineDynamicModule("main").DefineType("Probe");
        var method = type.DefineMethod("Reference", System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Static, typeof(Gameplay), Type.EmptyTypes);
        var il = method.GetILGenerator(); il.Emit(System.Reflection.Emit.OpCodes.Ldnull); il.Emit(System.Reflection.Emit.OpCodes.Ret); type.CreateType();
        builder.Save(path);
    }

    [Theory]
    [InlineData("entry", 1)]     // the entry assembly seats a rider
    [InlineData("helper", 1)]    // a helper does, behind an entry that already needs every group
    [InlineData("gameplay", 0)]  // Kiln.Gameplay without a ride
    [InlineData("hello", 0)]     // no gameplay at all
    public void Preflight_tells_kiln_world_of_riders_only_when_an_admitted_mod_boards_them(string mod, int told)
    {
        var host=new FakeHost(); _host=host; _boarding=0;
        var table=(byte*)NativeMemory.AllocZeroed(16); *(uint*)table=16; *(uint*)(table+4)=1;
        *(nint*)(table+8)=(nint)(delegate* unmanaged[Cdecl]<void>)&ExpectRiders;
        host.Services["kiln.internal.world.rides"]=(nint)table;
        try {
            if(mod=="hello") InstallHello();
            else {
                var dir=WriteManifest("demand", """{"id":"demand","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Demand.dll","entryType":"Kiln.Host.Tests.GameplayDemandMod"}""");
                if(mod=="entry") File.Copy(typeof(GameplayDemandMod).Assembly.Location, Path.Combine(dir,"Demand.dll"));
                else SaveGameplayUser(Path.Combine(dir,"Demand.dll"));
                if(mod=="helper") File.Copy(typeof(GameplayDemandMod).Assembly.Location, Path.Combine(dir,"Riding.dll"));
            }
            using var mods=NewManager(host); mods.PrepareGameplayHooks();
            Assert.Equal(told,_boarding);
        } finally { NativeMemory.Free(table); _host=null; }
    }

    // An assembly whose code calls Kiln.Terrain.Damage. A stand-in type of that name: the preflight reads names only.
    private void SaveTerrainCaller(string path)
    {
        const System.Reflection.MethodAttributes open = System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Static;
        var standIn = new System.Reflection.Emit.PersistedAssemblyBuilder(new System.Reflection.AssemblyName("TerrainStandIn"), typeof(object).Assembly);
        var terrain = standIn.DefineDynamicModule("main").DefineType("Kiln.Terrain", System.Reflection.TypeAttributes.Public);
        terrain.DefineMethod("Damage", open).GetILGenerator().Emit(System.Reflection.Emit.OpCodes.Ret); terrain.CreateType();
        var standInPath = Path.Combine(Root, "TerrainStandIn.dll"); standIn.Save(standInPath);
        var damage = System.Reflection.Assembly.Load(File.ReadAllBytes(standInPath)).GetType("Kiln.Terrain", true)!.GetMethod("Damage")!;
        var caller = new System.Reflection.Emit.PersistedAssemblyBuilder(new System.Reflection.AssemblyName(Path.GetFileNameWithoutExtension(path)), typeof(object).Assembly);
        var probe = caller.DefineDynamicModule("main").DefineType("Probe");
        var il = probe.DefineMethod("Dig", open).GetILGenerator(); il.Emit(System.Reflection.Emit.OpCodes.Call, damage); il.Emit(System.Reflection.Emit.OpCodes.Ret); probe.CreateType();
        caller.Save(path);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Preflight_notes_an_admitted_mod_that_damages_terrain(bool digs)
    {
        Kiln.FirstUse.TerrainDamage = !digs;  // the preflight says either way
        try {
            if(digs) {
                var dir=WriteManifest("demand", """{"id":"demand","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Demand.dll","entryType":"Kiln.Host.Tests.GameplayDemandMod"}""");
                SaveTerrainCaller(Path.Combine(dir,"Demand.dll"));
            } else InstallHello();
            using var mods=NewManager(new FakeHost()); mods.PrepareGameplayHooks();
            Assert.Equal(digs, Kiln.FirstUse.TerrainDamage);
        } finally { Kiln.FirstUse.TerrainDamage = false; }
    }

    // An obfuscated mod can carry a member reference that points at no type. The names of what it references still read, so
    // its demand is what they say, as before Kiln looked at the members.
    [Theory]
    [InlineData(true)]   // the entry assembly
    [InlineData(false)]  // a helper of a mod that already needs every group: read only for the first uses
    public void A_broken_member_reference_changes_neither_the_demand_nor_the_start(bool entry)
    {
        var host=new FakeHost(); _host=host; _groups=0;
        var dir=WriteManifest("demand", """{"id":"demand","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Demand.dll","entryType":"Kiln.Host.Tests.GameplayDemandMod"}""");
        if(!entry) SaveGameplayUser(Path.Combine(dir,"Demand.dll"));
        var broken=Path.Combine(dir, entry ? "Demand.dll" : "Helper.dll"); SaveTerrainCaller(broken);
        var image=File.ReadAllBytes(broken); int row;
        using(var pe=new PEReader(new MemoryStream(image))) {
            var metadata=pe.GetMetadataReader(); Assert.True(metadata.GetTableRowCount(TableIndex.MemberRef)>0);
            row=pe.PEHeaders.MetadataStartOffset+metadata.GetTableMetadataOffset(TableIndex.MemberRef);
        }
        image[row]=0xF9; image[row+1]=0xFF;  // the row's parent: type reference 8191
        File.WriteAllBytes(broken,image);
        var table=(byte*)NativeMemory.AllocZeroed(144); *(uint*)table=144; *(uint*)(table+4)=1;
        *(nint*)(table+136)=(nint)(delegate* unmanaged[Cdecl]<ulong,uint,int>)&RequestGroups;
        host.Services["kiln.gameplay"]=(nint)table;
        try {
            using var mods=NewManager(host); mods.PrepareGameplayHooks();
            Assert.Equal(entry ? 0u : 31u,_groups); Assert.False(host.Has("gameplay preflight"),host.Dump());
        } finally { NativeMemory.Free(table); _host=null; Kiln.FirstUse.TerrainDamage = false; }
    }

    [Fact]
    public void Unreadable_helper_conservatively_prearms_all_groups_without_aborting_start()
    {
        var host=new FakeHost(); _host=host; _groups=0;
        InstallHello();
        File.WriteAllBytes(Path.Combine(ModsDir,"hello","BrokenHelper.dll"), [1,2,3]);
        var table=(byte*)NativeMemory.AllocZeroed(144); *(uint*)table=144; *(uint*)(table+4)=1;
        *(nint*)(table+136)=(nint)(delegate* unmanaged[Cdecl]<ulong,uint,int>)&RequestGroups;
        host.Services["kiln.gameplay"]=(nint)table;
        try { using var mods=NewManager(host); mods.PrepareGameplayHooks(); Assert.Equal(31u,_groups); }
        finally { NativeMemory.Free(table); _host=null; }
    }

    [Theory]
    [InlineData(136)] [InlineData(144)]
    public void Preflight_announces_demand_aware_host_even_without_any_mods(int size)
    {
        Assert.Equal(0u,GameplayBuildDemand.HostReady);
        var host=new FakeHost(); _host=host; _requests=_announcements=0;
        var table=(byte*)NativeMemory.AllocZeroed((nuint)size); *(uint*)table=(uint)size; *(uint*)(table+4)=1;
        *(nint*)(table+128)=(nint)(delegate* unmanaged[Cdecl]<ulong,int>)&Request;
        if(size==144) *(nint*)(table+136)=(nint)(delegate* unmanaged[Cdecl]<ulong,uint,int>)&RequestGroups;
        host.Services["kiln.gameplay"]=(nint)table;
        try { using var mods=NewManager(host); mods.PrepareGameplayHooks();
            Assert.Equal(size==144 ? 1 : 0,_announcements); Assert.Equal(0,_requests); }
        finally { NativeMemory.Free(table); _host=null; }
    }

    [Fact]
    public void Metadata_is_cached_across_mods_by_path_and_file_identity_only_within_one_pass()
    {
        InstallHello();
        var path=Path.Combine(ModsDir,"hello",Manifest.Read(Path.Combine(ModsDir,"hello")).EntryAssembly);
        var pass=new GameplayBuildDemand.MetadataPass();
        Assert.Equal(pass.References(path),pass.References(path)); Assert.Equal(1,pass.AssembliesRead);
        File.SetLastWriteTimeUtc(path,File.GetLastWriteTimeUtc(path).AddSeconds(2));
        pass.References(path); Assert.Equal(2,pass.AssembliesRead);
        var fresh=new GameplayBuildDemand.MetadataPass(); fresh.References(path); Assert.Equal(1,fresh.AssembliesRead);
    }
    [Fact]
    public void Preflight_logs_metadata_read_count_and_elapsed_time_even_for_an_empty_profile()
    {
        var host=new FakeHost(); using var mods=NewManager(host); mods.PrepareGameplayHooks();
        Assert.Contains(host.Lines,x=>x.Contains("gameplay pre-world demand: 0 assemblies read in ") && x.EndsWith(" ms"));
    }
    [Fact]
    public void Oversized_metadata_is_conservative_demand_without_reading_the_file()
    {
        InstallHello();
        using(var file=File.Create(Path.Combine(ModsDir,"hello","HugeHelper.dll"))) file.SetLength(64L*1024*1024+1);
        var host=new FakeHost(); _host=host; _groups=0;
        var table=(byte*)NativeMemory.AllocZeroed(144); *(uint*)table=144; *(uint*)(table+4)=1;
        *(nint*)(table+136)=(nint)(delegate* unmanaged[Cdecl]<ulong,uint,int>)&RequestGroups;
        host.Services["kiln.gameplay"]=(nint)table;
        try { using var mods=NewManager(host); mods.PrepareGameplayHooks(); Assert.Equal(31u,_groups); }
        finally { NativeMemory.Free(table); _host=null; }
    }

    [Fact]
    public void Shared_exports_are_read_once_across_all_admitted_mods_in_the_preflight()
    {
        InstallLibSet();
        var expected=Directory.EnumerateDirectories(ModsDir).SelectMany(d=>Directory.EnumerateFiles(d,"*.dll")).Count();
        var host=new FakeHost(); using var mods=NewManager(host); mods.PrepareGameplayHooks();
        Assert.Contains(host.Lines,x=>x.Contains($"gameplay pre-world demand: {expected} assemblies read in "));
    }

    // ---- Character overlays (1.0): kiln.ui hears of them before the game makes its G-buffer shaders ----

    private static int _overlayDemands;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OverlayDemand() => ++_overlayDemands;

    // An assembly that names a Kiln type (Kiln.OverlayLayer). The type comes by name: this test assembly (itself copied as
    // a mod above) must not name it.
    private static string WriteOverlayUser(string path, string named = "Kiln.OverlayLayer, Kiln.Visuals")
    {
        var layer = Type.GetType(named, throwOnError: true)!;
        var assembly = new System.Reflection.Emit.PersistedAssemblyBuilder(new System.Reflection.AssemblyName("OverlayUser"), typeof(object).Assembly);
        var type = assembly.DefineDynamicModule("OverlayUser").DefineType("Probe");
        var method = type.DefineMethod("Use", System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Static, layer, Type.EmptyTypes);
        var il = method.GetILGenerator(); il.Emit(System.Reflection.Emit.OpCodes.Ldnull); il.Emit(System.Reflection.Emit.OpCodes.Ret);
        type.CreateType();
        assembly.Save(path);
        return path;
    }

    [Theory]
    [InlineData("user")]
    [InlineData("broken")]  // unreadable counts as yes
    [InlineData("none")]
    public void Overlays_are_asked_for_only_when_an_installed_mod_may_use_them(string helper)
    {
        InstallHello();
        var directory = Path.Combine(ModsDir, "hello");
        if (helper == "user") WriteOverlayUser(Path.Combine(directory, "OverlayUser.dll"));
        if (helper == "broken") File.WriteAllBytes(Path.Combine(directory, "BrokenHelper.dll"), [1, 2, 3]);
        var host = new FakeHost(); _overlayDemands = 0;
        var table = (byte*)NativeMemory.AllocZeroed(16); *(uint*)table = 16; *(uint*)(table + 4) = 1;
        *(nint*)(table + 8) = (nint)(delegate* unmanaged[Cdecl]<void>)&OverlayDemand;
        host.Services["kiln.internal.ui.overlay"] = (nint)table;
        try
        {
            using var mods = NewManager(host); mods.PrepareGameplayHooks();
            Assert.Equal(helper == "none" ? 0 : 1, _overlayDemands);
        }
        finally { NativeMemory.Free(table); }
    }

    [Fact]
    public void A_loaded_mod_assembly_says_whether_it_uses_overlays()
    {
        InstallHello();
        var context = new System.Runtime.Loader.AssemblyLoadContext("overlay-probe", isCollectible: true);
        try
        {
            using var stream = File.OpenRead(WriteOverlayUser(Path.Combine(ModsDir, "OverlayUser.dll")));
            Assert.Equal(KilnUses.Overlays, GameplayBuildDemand.UsesOf(context.LoadFromStream(stream)));
            Assert.Equal(KilnUses.None, GameplayBuildDemand.UsesOf(typeof(ModManager).Assembly));
        }
        finally { context.Unload(); }
    }

    // ---- Client reads (1.0): the character, the other players and the weather are followed only for a mod that reads them ----

    private static readonly List<uint> _readDemands = [];
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ReadDemand(uint reads) => _readDemands.Add(reads);

    [Theory]
    [InlineData("Kiln.LocalCharacter, Kiln.Client", 1u)]
    [InlineData("Kiln.ClientPlayer, Kiln.Client", 2u)]
    [InlineData("Kiln.LocalWeather, Kiln.Time", 4u)]
    [InlineData("Kiln.OverlayLayer, Kiln.Visuals", 0u)]
    [InlineData("broken", 7u)]  // unreadable counts as yes
    [InlineData("none", 0u)]
    public void Client_reads_are_asked_for_only_when_an_installed_mod_may_use_them(string helper, uint reads)
    {
        InstallHello();
        var directory = Path.Combine(ModsDir, "hello");
        if (helper == "broken") File.WriteAllBytes(Path.Combine(directory, "BrokenHelper.dll"), [1, 2, 3]);
        else if (helper != "none") WriteOverlayUser(Path.Combine(directory, "OverlayUser.dll"), helper);
        var host = new FakeHost(); _readDemands.Clear();
        var table = (byte*)NativeMemory.AllocZeroed(16); *(uint*)table = 16; *(uint*)(table + 4) = 1;
        *(nint*)(table + 8) = (nint)(delegate* unmanaged[Cdecl]<uint, void>)&ReadDemand;
        host.Services["kiln.internal.client_reads.characters"] = host.Services["kiln.internal.client_reads.time"] = (nint)table;
        try
        {
            using var mods = NewManager(host); mods.PrepareGameplayHooks();
            Assert.Equal(Enumerable.Repeat(reads, reads == 0 ? 0 : 2), _readDemands);  // both services, each takes its bits
        }
        finally { NativeMemory.Free(table); }
    }
}
