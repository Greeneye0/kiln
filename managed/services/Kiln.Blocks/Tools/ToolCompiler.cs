// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
namespace Kiln;

internal static partial class Compiler
{
    /// <summary>The brush radius as an item rule: the base brush's FloatImpactConfig of id 0x5258131e (BrushRadius).</summary>
    internal const string BrushRadiusRule="impactValues.0x5258131e";
    /// <summary>The vanilla Overgrowth shape whose cursor preview a brush of this radius shows (kiln#153). The game's preview is
    /// the shape item's own <c>equipment.cursorVfx</c>, one fixed effect per vanilla size (Small 0.5 m, Medium 1.5 m, Big 2.5 m),
    /// not drawn from the radius: the nearest of the three, a tie going to the larger. The stroke uses the brush's own radius.</summary>
    internal static string BrushPreviewShape(double radius)=>radius<1.0?"Building_Overgrowth_Shape_Small":radius<2.0?"Building_Overgrowth_Shape_Medium":"Building_Overgrowth_Shape_Big";
    private static BlockHandle DefineToolPool(BlockContext ctx,Lowered low,string name,ToolMaterialPoolBlock block)
    {
        ctx.Need(ClientsLevel.Mod,null,"a tool pool and its terrain identities must agree in every player's game");
        var node=ToolBlockValidation.PoolNode(block);
        // A mod's collection expression may use a compiler-generated type from its collectible assembly.
        // Handles and runtime policies must retain Kiln-owned arrays, never that collection implementation.
        block=block with {Entries=block.Entries.ToArray()};
        for(var i=0;i<block.Entries.Count;i++)node["entries"]![i]!["item"]=ctx.ItemName(block.Entries[i].Item,$"entries[{i}].item");
        var (status,_)=AskTables(ctx,low,"toolMaterialPools",name,node);
        low.Json["toolMaterialPool"]=node.DeepClone();
        return new TableBlockHandle<ToolMaterialPoolBlock>(ctx.Mod.Id,name,BlockIds.Derive(ctx.Mod.Id,"toolmaterialpool",block.Was??name),ctx.Mod.Id+":"+name,block,status,-1);
    }
    private static BlockHandle DefineTerrainBrush(BlockContext ctx,Lowered low,string name,TerrainBrushBlock block)
    {
        ctx.Need(ClientsLevel.Mod,null,"a terrain brush is an independently identified item in each player's game");
        ToolBlockValidation.Brush(block);
        var guid=LegacyIdentities.Claim(ctx,"item",block.Identity,"identity",BlockIds.Derive(ctx.Mod.Id,"item",block.Was??name));
        low.Json["brush"]=new JsonObject {["name"]=block.Name,["description"]=block.Description,["shape"]="sphere",["radius"]=block.Radius,["item"]=guid.ToString()};
        // It is a part until a tool owns it, not a free item in vanilla Overgrowth's family.
        return new BlockHandle<TerrainBrushBlock>(ctx.Mod.Id,name,guid,ctx.Mod.Id+"."+name,block);
    }
    private static BlockHandle DefineBuildingTool(BlockContext ctx,Lowered low,string name,BuildingToolBlock block)
    {
        ctx.Need(ClientsLevel.Mod,null,"a building tool, its actions, pool and brushes must match in every player's game");
        ToolBlockValidation.Text(block.Name,block.Description);
        if(block.Primary is null||block.Secondary is null||block.Brushes is not {Count:>=1 and <=64})throw new BlockError(ctx.Block,"brushes","a tool needs primary/secondary actions and 1..64 named brushes");
        if(block.Was is {} was&&!MaterialPoolValidation.Valid(was))throw new BlockError(ctx.Block,"was","invalid old tool key");
        foreach(var action in new[]{block.Primary,block.Secondary}) {
            if(!action.TerrainOnly||action.Mode is not (TerrainToolMode.Remove or TerrainToolMode.Add)||action.RemoveMaterials is null||action.RemoveMaterials.Any(c=>c is <1 or >127)||
                (action.Mode==TerrainToolMode.Add&&action.RemoveMaterials.Count!=0))throw new BlockError(ctx.Block,"actions","actions must be terrain-only, with terrain removal cells on Remove only");
        }
        block=block with {Brushes=block.Brushes.ToArray(),
            Primary=block.Primary with {RemoveMaterials=block.Primary.RemoveMaterials.ToArray()},
            Secondary=block.Secondary with {RemoveMaterials=block.Secondary.RemoveMaterials.ToArray()}};
        var guid=LegacyIdentities.Claim(ctx,"item",block.Identity,"identity",BlockIds.Derive(ctx.Mod.Id,"item",block.Was??name));
        TableBlockHandle<ToolMaterialPoolBlock>? pool=null;
        if(block.MaterialPool is {} poolRef) {
            if(poolRef.Name is null)throw new BlockError(ctx.Block,"materialPool","define a named tool pool first");
            pool=ctx.Find(poolRef.Name,"materialPool") as TableBlockHandle<ToolMaterialPoolBlock>??throw new BlockError(ctx.Block,"materialPool","the reference must name a tool material pool");
        }
        if(pool is null&&(block.Primary.Mode==TerrainToolMode.Add||block.Secondary.Mode==TerrainToolMode.Add))throw new BlockError(ctx.Block,"materialPool","an Add action requires a tool material pool");
        var brushes=new List<BlockHandle<TerrainBrushBlock>>();var ids=new HashSet<uint>{BlockIds.Fnv(guid)};
        foreach(var reference in block.Brushes) {
            if(reference?.Name is null)throw new BlockError(ctx.Block,"brushes","define each named brush before its owning tool");
            var brush=ctx.Find(reference.Name,"brushes") as BlockHandle<TerrainBrushBlock>??throw new BlockError(ctx.Block,"brushes","a reference must name a terrain brush");
            if(!ids.Add(BlockIds.Fnv(brush.Guid)))throw new BlockError(ctx.Block,"brushes","a family cannot repeat a brush or alias its root identity");
            ToolBlockValidation.Brush(brush.Block);brushes.Add(brush);
        }
        var entries=pool?.Block.Entries??[];
        low.Json["toolFamily"]=new JsonObject {["tool"]=BlockIds.Fnv(guid),["identity"]=guid.ToString(),["name"]=block.Name,["description"]=block.Description,
            ["pool"]=pool?.Guid.ToString(),["brushes"]=new JsonArray(brushes.Select(b=>(JsonNode?)new JsonObject {["item"]=b.Guid.ToString(),["radius"]=b.Block.Radius}).ToArray())};
        // The raw fill-byte brush entries go through the same boot registry writer as building shapes, but a
        // separate, terrain-only section. A pending descriptor must never be presented as live game registration.
        var status=pool?.Status??TableBlockStatus.Registered;
        foreach(var brush in brushes) {
            var descriptor=new JsonObject {["item"]=brush.Guid.ToString(),["shape"]="sphere",["radius"]=brush.Block.Radius};
            var (brushStatus,_)=AskTables(ctx,low,"toolBrushShapes",brush.Name,descriptor);
            if(brushStatus!=TableBlockStatus.Registered)status=brushStatus;
        }
        low.Json["status"]=status==TableBlockStatus.Registered?"registered":status==TableBlockStatus.Pending?"pending":"off";
        if(status==TableBlockStatus.Registered) {
            var actions=LowerToolActions(ctx,low,block.Was??name,name,block.Primary,block.Secondary);
            // This is the qualified vanilla TerrainMaterials GUID, not the policy's private identity. A second
            // game-visible row repeats magic-chest enumeration even while a vanilla tool is held.
            var refs=new Dictionary<string,string> {["equipment.voxelBlueprintMaterialPool"]="256c43ba-dd20-4369-b3bf-f49c671a59ec"};
            var root=new ItemDefinition {Guid=guid,Name=ctx.Mod.Id+"."+name,BaseOn="Tool_Building_Overgrowth",DisplayName=block.Name,Description=block.Description??"",Refs=refs,
                Icon=block.Icon is {} icon?BlockIcons.ItemIcon(ctx,icon,"icon"):null};
            // The root launches building mode; the decoded root has no sequence slots. Only brush
            // starters carry Secondary/Primary sequence entries that an action plan can replace.
            low.Item(root);
            foreach(var brush in brushes) {
                // Its cursor preview is the nearest vanilla size's effect: the base's own is Small's, whatever the radius (kiln#153).
                var item=new ItemDefinition {Guid=brush.Guid,Name=brush.GameName,BaseOn="Building_Overgrowth_Shape_Small",DisplayName=brush.Block.Name,Description=brush.Block.Description??"",
                    Refs=new Dictionary<string,string>(refs) {["equipment.terrainVoxelObject"]=brush.Guid.ToString(),["equipment.cursorVfx"]="item:"+BrushPreviewShape(brush.Block.Radius)}};
                low.Item(ApplyToolActions(ctx,low,item,actions));
                // The radius is the brush item's own impact config: Building_Overgrowth_Shape_Small carries FloatImpactConfig
                // 0x5258131e (0.5), the config the tool programs' BrushRadius reads. It is no item field of that name.
                var radius=new JsonObject {[BrushRadiusRule]=brush.Block.Radius};
                low.ItemRules(brush.GameName,radius);
                ((low.Json["toolItemRules"]??=new JsonObject()).AsObject())[brush.GameName]=radius.DeepClone();
                // No item tag: the picker's query scans only the game data's terraformingTools list, where no runtime brush
                // is, so the native frame adapter writes the family's rows (brush_frame.h). A root GUID is no ItemTag either.
            }
            low.AfterCommit(()=>BlockRuntime.AddReady(ctx.Mod,problem=>ToolFamilyRuntime.Publish(ctx.Mod,name,guid,pool?.Guid,block,brushes,entries,actions,problem)));
        }
        return new TableBlockHandle<BuildingToolBlock>(ctx.Mod.Id,name,guid,ctx.Mod.Id+"."+name,block,status,-1);
    }
}

internal static class ToolFamilyRuntime
{
    private static readonly Dictionary<string,List<(ulong Owner,ulong Handle)>> Handles=new(StringComparer.Ordinal);
    private static readonly string[] PresentationCaps=["tools.material_picker","tools.preview","tools.brush_families","tools.identity"];
    internal static Func<ulong,string,(int Result,ulong Handle)>? TestDefine;
    internal static Action<ulong,ulong>? TestRemove;
    internal static Func<string,Capability>? TestCapability;
    internal static Func<string,uint?>? TestItemId;

    internal static void Publish(ModBlocks mod,string name,Guid identity,Guid? pool,BuildingToolBlock block,IReadOnlyList<BlockHandle<TerrainBrushBlock>> brushes,
        IReadOnlyList<ToolMaterialPoolEntry> entries,ToolActionPlan actions,Action<string> problem)
    {
        var materials=new List<ToolFamilyMaterial>();
        for(var i=0;i<entries.Count;i++) {
            var ctx=new BlockContext(mod,"buildingtool "+name);var itemName=ctx.ItemName(entries[i].Item,$"entries[{i}].item");
            var itemId=TestItemId is {} resolve?resolve(itemName):Content.Items.Get(itemName)?.Id;
            if(itemId is not {} id) {problem($"{name}, entries[{i}].item: no live item");return;}
            materials.Add(new(id,entries[i].TerrainMaterial,entries[i].VoxelsPerItem));
        }
        var definition=new ToolFamilyDefinition(identity,pool is {} p?BlockIds.Fnv(p):0,block.Name,block.Description??"",new(block.Primary,BlockIds.Fnv(actions.PrimaryProgram)),
            new(block.Secondary,BlockIds.Fnv(actions.SecondaryProgram)),materials.ToArray(),brushes.Select(b=>new ToolFamilyBrush(BlockIds.Fnv(b.Guid),b.Block.Radius)).ToArray());
        int result;ulong handle;
        if(TestDefine is {} define) (result,handle)=define(mod.Owner,definition.Name);
        else result=ToolsNative.Define(mod.Owner,definition,out handle);
        if(result!=0) {problem(DescribeFailure(name,block,result,TestCapability));return;}
        if(!Handles.TryGetValue(mod.Id,out var held))Handles[mod.Id]=held=[];held.Add((mod.Owner,handle));
        ToolFamilyRegistry.Accepted(mod.Id,definition);  // kiln:toolFamilies: the family kiln.tools took
        if(DescribePresentationIssue(name,TestCapability) is {} presentation)problem(presentation);
    }
    internal static void Forget(string mod)
    {
        ToolFamilyRegistry.Forget(mod);
        if(!Handles.Remove(mod,out var handles))return;
        foreach(var (owner,handle) in handles) {
            if(TestRemove is {} remove)remove(owner,handle);
            else ToolsNative.Remove(owner,handle);
        }
    }
    internal static string DescribeFailure(string name,BuildingToolBlock block,int result,Func<string,Capability>? getCapability=null)
    {
        if(result==1)return $"{name}: the native tool service rejected the tool family definition (invalid argument, error {result}); no tool action is admitted";
        if(result==6)return $"{name}: the mod owner is no longer active (error {result}); no tool action is admitted";
        var cap=getCapability??Capabilities.Get;
        var service=cap("kiln.tools");
        if(service.State==CapabilityState.Unavailable) {
            if(service.Reason is CapabilityReason.ServiceMissing or CapabilityReason.ServiceOlder or CapabilityReason.Offline)
                return $"{name}: the native building-tool service is unavailable ({FormatCap(service)}); no tool action is admitted (error {result})";
            if(service.Reason==CapabilityReason.Policy)
                return $"{name}: the native building-tool service is disabled by policy ({FormatCap(service)}); no tool action is admitted (error {result})";
            if(service.Reason==CapabilityReason.Faulted)
                return $"{name}: the native building-tool service was refused or faulted ({FormatCap(service)}); no tool action is admitted (error {result})";
        }
        var hasRemove=block.Primary.Mode==TerrainToolMode.Remove||block.Secondary.Mode==TerrainToolMode.Remove;
        var hasAdd=block.Primary.Mode==TerrainToolMode.Add||block.Secondary.Mode==TerrainToolMode.Add;
        var concrete=new List<string>();
        if(hasRemove)concrete.Add("build.filtered_terrain");
        if(hasAdd) {concrete.Add("build.paid_terrain");concrete.Add("tools.material_lookup");concrete.Add("tools.history");}
        concrete.Add("tools.build_area");
        var aggregate=new List<string>();
        if(hasRemove)aggregate.Add("tools.actions.remove");
        if(hasAdd)aggregate.Add("tools.actions.add");
        aggregate.Add("tools.actions");
        var issues=CollectUnavailable(concrete,cap);
        if(issues.Count==0)issues=CollectUnavailable(aggregate,cap);
        if(issues.Count==0)issues=CollectUnavailable(["tools.material_lookup",..PresentationCaps],cap);
        if(issues.Count==0)
            return $"{name}: the complete native tool policy is unavailable or refused (error {result}); no tool action is admitted";
        var primary=PrimaryReason(issues);
        var summary=Summarize(issues);
        return primary switch {
            CapabilityReason.Conflict => $"{name}: another mod conflicts with required building-tool hooks ({summary}); no tool action is admitted (error {result})",
            CapabilityReason.Faulted => $"{name}: required building-tool hooks were refused or faulted ({summary}); no tool action is admitted (error {result})",
            CapabilityReason.Policy when HasNotQualified(issues) => $"{name}: this game build is not qualified for required building-tool hooks ({summary}); no tool action is admitted (error {result})",
            CapabilityReason.Policy => $"{name}: required building-tool hooks are disabled by build policy ({summary}); no tool action is admitted (error {result})",
            CapabilityReason.ServiceMissing or CapabilityReason.ServiceOlder or CapabilityReason.Offline => $"{name}: the native building-tool service is unavailable ({summary}); no tool action is admitted (error {result})",
            CapabilityReason.SymbolMissing => $"{name}: required building-tool symbols or code layouts did not qualify on this build ({summary}); no tool action is admitted (error {result})",
            _ => $"{name}: required building-tool capabilities are unavailable ({summary}); no tool action is admitted (error {result})",
        };
    }
    internal static string? DescribePresentationIssue(string name,Func<string,Capability>? getCapability=null)
    {
        var cap=getCapability??Capabilities.Get;
        var issues=new List<Capability>();
        foreach(var capName in PresentationCaps) {
            var row=cap(capName);
            if(row.State==CapabilityState.Unavailable&&row.Reason is not (CapabilityReason.Unknown or CapabilityReason.WrongSide or CapabilityReason.Offline))
                issues.Add(row);
        }
        if(issues.Count==0)return null;
        var primary=PrimaryReason(issues);
        var summary=Summarize(issues);
        return primary switch {
            CapabilityReason.Conflict => $"{name}: tool actions were bound, but client tool presentation conflicts with another mod ({summary}); equipping the tool may open vanilla Overgrowth",
            CapabilityReason.Faulted => $"{name}: tool actions were bound, but client tool presentation hooks were refused or faulted ({summary}); equipping the tool may open vanilla Overgrowth",
            CapabilityReason.Policy when HasNotQualified(issues) => $"{name}: tool actions were bound, but this game build is not qualified for client tool presentation ({summary}); equipping the tool may open vanilla Overgrowth",
            CapabilityReason.Policy => $"{name}: tool actions were bound, but client tool presentation is disabled by build policy ({summary}); equipping the tool may open vanilla Overgrowth",
            CapabilityReason.SymbolMissing => $"{name}: tool actions were bound, but client tool presentation symbols or code layouts did not qualify ({summary}); equipping the tool may open vanilla Overgrowth",
            _ => $"{name}: tool actions were bound, but client tool presentation is unavailable ({summary}); equipping the tool may open vanilla Overgrowth",
        };
    }
    private static List<Capability> CollectUnavailable(IEnumerable<string> names,Func<string,Capability> cap)
    {
        var seen=new HashSet<string>(StringComparer.Ordinal);
        var rows=new List<Capability>();
        foreach(var capName in names) {
            if(!seen.Add(capName))continue;
            var row=cap(capName);
            if(row.State==CapabilityState.Unavailable&&row.Reason is not (CapabilityReason.Unknown or CapabilityReason.WrongSide))
                rows.Add(row);
        }
        rows.Sort((a,b)=>Priority(a.Reason).CompareTo(Priority(b.Reason)));
        return rows;
    }
    private static int Priority(CapabilityReason reason)=>reason switch {
        CapabilityReason.Conflict => 0,
        CapabilityReason.Faulted => 1,
        CapabilityReason.Policy => 2,
        CapabilityReason.ServiceMissing or CapabilityReason.ServiceOlder or CapabilityReason.Offline => 3,
        CapabilityReason.SymbolMissing => 4,
        _ => 5,
    };
    private static CapabilityReason PrimaryReason(List<Capability> issues)=>issues[0].Reason;
    private static bool HasNotQualified(List<Capability> issues)=>
        issues.Any(c=>c.Reason==CapabilityReason.Policy&&c.ReasonText is {Length:>0} t&&t.Contains("not qualified",StringComparison.OrdinalIgnoreCase));
    private static string FormatCap(Capability c)=>
        string.IsNullOrWhiteSpace(c.ReasonText)?$"{c.Name} ({Capabilities.CodeName(c.Reason)})":$"{c.Name}: {c.ReasonText}";
    private static string Summarize(List<Capability> issues)
    {
        var groups=new List<(List<string> Names,CapabilityReason Reason,string Text)>();
        foreach(var row in issues) {
            var text=row.ReasonText??"";
            var existing=groups.FindIndex(g=>g.Reason==row.Reason&&string.Equals(g.Text,text,StringComparison.Ordinal));
            if(existing>=0)groups[existing].Names.Add(row.Name);
            else groups.Add(([row.Name],row.Reason,text));
        }
        return string.Join("; ",groups.Take(3).Select(g=>
            string.IsNullOrWhiteSpace(g.Text)?$"{string.Join(", ",g.Names)} ({Capabilities.CodeName(g.Reason)})":$"{string.Join(", ",g.Names)}: {g.Text}"));
    }
}
