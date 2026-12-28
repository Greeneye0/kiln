// SPDX-License-Identifier: MIT
// MaterialBlock -> kiln.vfx's builder, by the road VfxBlock takes. The block serialises to the JSON a data file has, and the builder is the one that runs at boot. The game lists every
// material's textures once at start, and a texture it didn't list is fatal, so a definition from code it has not seen is kept for the next start. A dedicated server has no builder and
// no materials: the block still has its id, which is all a model's data needs there.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

internal static partial class Compiler
{
    /// <summary>The room for new materials when the game's own count isn't known: the 4,096 it can hold less the 3,471 it has (client 27410447). The builder reads the real one.</summary>
    internal const int MaterialRoom = 4096 - 3471;
    // kvb::Capacity::grid_materials. The building grid shares this pool, so this is an upper bound.
    private const int GridCapacity = 128;

    internal static JsonObject MaterialDefinition(MaterialBlock m) => (JsonObject)JsonSerializer.SerializeToNode(m, VfxWrite)!;

    internal static Guid MaterialId(string mod, string name, MaterialBlock m) =>
        m.Replaces != null ? Guid.Parse(m.Replaces) : BlockIds.Derive(mod, "material", m.Was ?? name);

    private static BlockHandle DefineMaterial(BlockContext ctx, Lowered low, string name, MaterialBlock m)
    {
        ctx.Need(ClientsLevel.Mod, null, "a new material has to be on every player's game: the server does not send assets");
        CheckMaterial(ctx, m);
        var mod = ctx.Mod.Id;
        // A replacement is served under this mod's lifetime by kiln.vfx: the mod's owner (passed with the definition) unloading takes it off.
        var definition = MaterialDefinition(m);
        if (m.Edits != null)
        {
            if (!Guid.TryParseExact(m.Edits, "D", out _) || m.Edits.Length != 36) throw new BlockError(ctx.Block, "edits", "expected the GUID of one of the game's materials");
            if (m.Subsurface == null) throw new BlockError(ctx.Block, "edits", "say what to change with subsurface");
            foreach (var field in definition)
                if (field.Key is not ("edits" or "subsurface" or "comment"))
                    throw new BlockError(ctx.Block, field.Key, "edits takes only subsurface and comment");
        }
        var target = m.Edits ?? m.Replaces;
        var guid = target != null ? Guid.Parse(target) : BlockIds.Derive(mod, "material", m.Was ?? name);
        if (m.Edits == null)
        {
            // cook_mods admits only one block per material id. A second name could pair the wrong mesh
            // with the served resource, or select another surface's hook. Reloading the same name is fine.
            void CheckOwner(string other, bool surface)
            {
                if (other != name && (m.Kind == MaterialKind.Transparent || surface))
                    throw new BlockError(ctx.Block, "was", $"material \"{other}\" already uses this id. Keep only the renamed block");
            }
            if (ctx.Mod.Authored.Data is { } data && data.MaterialOwners.TryGetValue(guid, out var pending))
                CheckOwner(pending.Name, pending.IsSurface);
            foreach (var other in ctx.Mod.Handles.Values.OfType<MaterialBlockHandle>())
                if (other.Block.Edits == null && other.Guid == guid) CheckOwner(other.Name, other.Block.Kind == MaterialKind.Transparent);
        }
        low.Json["material"] = guid.ToString();
        low.Json["definition"] = definition.DeepClone();

        var handle = new MaterialBlockHandle(mod, name, guid, m, VfxBlockStatus.NotHere);
        // Grid matches parsed fields at boot, so code and data use one serialized definition. Pbr carry keys still use the original JSON.
        ctx.Mod.VfxRaw.Remove(name, out var raw);
        handle.Status = BuildMaterial(ctx, low, handle, m.Kind == MaterialKind.Transparent || raw == null ? definition.ToJsonString() : raw);
        if (target != null && handle.Status == VfxBlockStatus.Registered) Reskins.Registered(mod);
        return handle;
    }

    private static VfxBlockStatus BuildMaterial(BlockContext ctx, Lowered low, MaterialBlockHandle handle, string blockJson)
    {
        var mod = ctx.Mod;
        var name = handle.Name;
        var guid = handle.Guid;
        if (StartRefusals(mod) is not { } refused)
        {
            // Nothing is built on this side. What would overflow a client's game is still the author's to hear.
            if (handle.Block.Edits != null || handle.Block.Replaces != null) return VfxBlockStatus.NotHere;
            var grid = handle.Block.Kind == MaterialKind.Transparent;
            var room = grid ? GridCapacity : MaterialRoom;
            var count = Blocks.AllMods.SelectMany(m => m.Handles.Values).OfType<MaterialBlockHandle>()
                .Where(h => h.Block.Edits == null && h.Block.Replaces == null && (h.Block.Kind == MaterialKind.Transparent) == grid &&
                            (h.Mod != mod.Id || h.Name != name) && h.Guid != guid)
                .Select(h => h.Guid).Distinct().Count();
            if (count >= room)
            {
                var pool = grid ? "transparent materials (shared with the building grid)" : "Pbr materials";
                var key = grid ? "Blocks.Materials.GridRoom" : "Blocks.Materials.PbrRoom";
                // Overflowing Pbr (4,096) or Grid (128) material tables puts excess materials into state 4 so their
                // models do not draw (not fatal; docs/re/vfx.md 5.1, MaterialAcquire 0xcf540 / MaterialUpdate 0xd1490).
                SoftLimits.WarnOnce(key,
                    () => $"blocks: {mod.Id}: {ctx.Block}: {count + 1} new {pool} exceed the game's {room}-slot room across all mods; once the table is full, models that need another material do not draw, the game's own included",
                    scope: mod, sink: msg => BlocksBridge.Log(LogLevel.Warn, msg));
            }
            return VfxBlockStatus.NotHere;
        }
        if (refused.Count > 0) throw new BlockError(ctx.Block, null, refused[0]);

        var document = $"{{\"format\":1,\"mod\":{JsonSerializer.Serialize(mod.Id)},\"dir\":{JsonSerializer.Serialize(BlocksBridge.ModDirectory(mod.Id))},\"materials\":{{{JsonSerializer.Serialize(name)}:{blockJson}}}}}";
        var report = VfxNative.DefineJson(document, mod.Owner) ?? "";
        var (result, problem, warnings) = ReadMaterialReport(report, name, guid);
        foreach (var w in warnings) low.AfterCommit(() => BlocksBridge.Log(LogLevel.Warn, $"blocks: {mod.Id}: material {name}: {w}"));
        if (problem != null) throw new BlockError(ctx.Block, problem.Value.Field, problem.Value.Text);
        low.Json["status"] = result.ToString().ToLowerInvariant();
        if (result == VfxBlockStatus.Pending)
            low.AfterCommit(() =>
            {
                var (text, toast) = VfxNative.PendingNote("material", name, mod.Id, IsBaked(mod, $"materials/{name}"));
                lock (mod.Warnings)
                    if (!mod.Warnings.Contains(text)) mod.Warnings.Add(text);
                mod.ReportDirty = true;
                BlocksBridge.Log(LogLevel.Warn, $"blocks: {mod.Id}: {text}");
                Hud.Toast(toast, ToastKind.Warning, 8);
            });
        return result;
    }

    /// <summary>The builder's report on one material: its status, or what is wrong by field.</summary>
    internal static (VfxBlockStatus Status, (string? Field, string Text)? Problem, List<string> Warnings) ReadMaterialReport(string report, string name, Guid guid)
    {
        var warnings = new List<string>();
        JsonObject? doc;
        try { doc = JsonNode.Parse(report) as JsonObject; }
        catch (JsonException) { doc = null; }
        if (doc == null) return (VfxBlockStatus.NotHere, (null, $"kiln.vfx gave no report: {report}"), warnings);
        foreach (var w in doc["warnings"] as JsonArray ?? []) warnings.Add(MaterialField(w?.GetValue<string>() ?? "", name).Text);
        foreach (var e in doc["errors"] as JsonArray ?? [])
        {
            var (field, text) = MaterialField(e?.GetValue<string>() ?? "", name);
            return (VfxBlockStatus.NotHere, (field, text), warnings);
        }
        foreach (var r in doc["refusedMods"] as JsonArray ?? [])
            return (VfxBlockStatus.NotHere, (null, r?.GetValue<string>() ?? "refused"), warnings);
        foreach (var b in doc["materials"] as JsonArray ?? [])
        {
            if ((string?)b?["name"] != name) continue;
            if (Guid.TryParse((string?)b?["guid"], out var built) && built != guid)
                return (VfxBlockStatus.NotHere, (null, $"kiln.vfx built it as {built}, and Kiln.Blocks has {guid}: this is a bug"), warnings);
            return ((string?)b?["status"] == "registered" ? VfxBlockStatus.Registered : VfxBlockStatus.Pending, null, warnings);
        }
        return (VfxBlockStatus.NotHere, (null, "kiln.vfx did not build it and did not say why"), warnings);
    }

    // "mod: code: materials.steel.roughness: 2 is more than 1" -> the field and what is wrong.
    private static (string? Field, string Text) MaterialField(string message, string name)
    {
        var key = $"materials.{name}";
        var at = message.IndexOf(key, StringComparison.Ordinal);
        if (at < 0) return (null, message);
        var rest = message[(at + key.Length)..].TrimStart('.');
        var colon = rest.IndexOf(": ", StringComparison.Ordinal);
        if (colon < 0) return (null, rest.TrimStart(':', ' '));
        return colon == 0 ? (null, rest[2..]) : (rest[..colon], rest[(colon + 2)..]);
    }

    // The builder's rules, for the side that has no builder: a mistake should not wait for someone to start a client. The words are the builder's.
    internal static void CheckMaterial(BlockContext ctx, MaterialBlock m)
    {
        void Fail(string field, string text) => throw new BlockError(ctx.Block, field, text);
        void Unit(string field, double? x)
        {
            if (x is { } n && (!double.IsFinite(n) || n < 0 || n > 1)) Fail(field, $"{n} is outside 0..1");
        }
        void WarnRange(string field, double? x, double hardLo, double warnLo, double warnHi)
        {
            if (x is not { } n) return;
            if (!double.IsFinite(n) || !float.IsFinite((float)n)) Fail(field, "not a usable number");
            if (n < hardLo) Fail(field, $"{n} is less than {hardLo}");
            if (n < warnLo || n > warnHi) ctx.Warn(field, $"{n} is outside {warnLo}..{warnHi}{Untried}");
        }
        void Colour(string field, string? c)
        {
            if (c == null) return;
            var t = c.StartsWith('#') ? c[1..] : c;
            if (t.Length is not (3 or 6) || !t.All(char.IsAsciiHexDigit)) Fail(field, $"\"{c}\" is not a colour: #rrggbb");
        }
        void Png(string field, string? file)
        {
            if (file == null) return;
            if (!file.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) Fail(field, $"\"{file}\" is not a PNG in your mod");
            if (file[0] is '/' or '\\' || file.Contains('\0') || file.Contains(':') || file.Split(['/', '\\']).Contains("..", StringComparer.Ordinal))
                Fail(field, $"\"{file}\" must be relative, inside the mod's folder");
        }
        if (m.Kind == MaterialKind.Transparent)
        {
            CheckSurface(ctx, m, Fail, Colour);
            return;
        }
        Png("albedo", m.Albedo);
        Colour("tint", m.Tint);
        Png("tintMask", m.TintMask);
        Png("normal", m.Normal?.Map);
        WarnRange("normal.strength", m.Normal?.Strength, 0, 0, 16);
        Png("height", m.Height);
        if (m.Anisotropy is { } shine)
        {
            Png("anisotropy.map", shine.Map);
            Unit("anisotropy.strength", shine.Strength);
            if (shine.Rotation is { } turn && !(MathF.Abs(turn) <= VfxHuge)) Fail("anisotropy.rotation", $"{turn} is not a usable angle in degrees");
        }
        Png("params", m.Params);
        Png("metallicRoughness", m.MetallicRoughness);
        Png("occlusion", m.Occlusion);
        if (m.Params != null && (m.MetallicRoughness != null || m.Occlusion != null)) Fail("params", "holds metallic, roughness and occlusion already: give params, or metallicRoughness and occlusion");
        // roughness and metallic pack into 8-bit UNORM channels of the params texture.
        Unit("roughness", m.Roughness);
        Unit("metallic", m.Metallic);
        // Non-negative: -1.0f is the PBR block sentinel for reflectance-from-params.
        if (m.Reflectance is { Value: { } r }) WarnRange("reflectance", r, 0, 0, 1);
        else if (m.Reflectance != null && m.Params == null) Fail("reflectance", "\"params\" reads the alpha of a params map, and this material has none");
        if (m.Emissive is { } e)
        {
            Png("emissive.map", e.Map);
            Colour("emissive.color", e.Color);
            WarnRange("emissive.strength", e.Strength, 0, 0, VfxHuge);
            WarnRange("emissive.exposure", e.Exposure, double.NegativeInfinity, 0, 1);
        }
        // alphaTest rescales 8-bit albedo alpha against 0.5 discard.
        if (m.AlphaTest is { Cutoff: { } c } && (!float.IsFinite(c) || c <= 0 || c > 1)) Fail("alphaTest", $"{c} is outside 0..1, above 0");
        WarnRange("translucent", m.Translucent, 0, 0, 1);
        if (m.Dissolve is { } d)
        {
            Colour("dissolve.color", d.Color);
            if (d.Width is { } w)
            {
                if (!float.IsFinite(w) || w <= 0 || !float.IsFinite(1f / w)) Fail("dissolve.width", $"{w} must be above 0");
                if (w > 1) ctx.Warn("dissolve.width", $"{w} is outside 0..1{Untried}");
            }
            WarnRange("dissolve.noiseTiling", d.NoiseTiling, 0, 0, VfxHuge);
            WarnRange("dissolve.noiseBlend", d.NoiseBlend, 0, 0, 1);
        }
        if (m.Subsurface is { } s)
        {
            if (s.Color is { } color && (color.Length != 7 || color[0] != '#' || !color[1..].All(char.IsAsciiHexDigit)))
                Fail("subsurface.color", "expected #rrggbb");
            Png("subsurface.mask", s.Mask);
            Png("subsurface.thickness", s.Thickness);
            void Range(string field, double? number, double min, double max)
            {
                if (number is not { } value) return;
                if (!double.IsFinite(value)) Fail(field, "expected a finite number");
                if (value != 0 && (value < min || value > max))
                    ctx.Warn(field, $"{value} is outside {min}..{max}, using {Math.Clamp(value, min, max)}");
            }
            Range("subsurface.radius", s.Radius, 0.5, 64);
            Range("subsurface.strength", s.Strength, 0, 1);
            if (s.Radius == 0) ctx.Warn("subsurface.radius", "0 gives no scattering, using the game's light");
            else if (s.Strength is { } strength && (float)strength * 31 + 0.5f < 1) ctx.Warn("subsurface.strength", "zero at the material's precision, using the game's light");
            else if (s.Color == "#000000") ctx.Warn("subsurface.color", "#000000 gives no scattering, using the game's light");
            else if (s.Thickness != null && m.Translucent != null) ctx.Warn("translucent", "subsurface.thickness sets how much light comes through, ignoring translucent");
        }
        if (m.UvScale is { } uv)
        {
            if (!float.IsFinite(uv.U) || !float.IsFinite(uv.V) || uv.U < 0 || uv.V < 0) Fail("uvScale", "must be 0 or more");
            if (uv.U > VfxHuge || uv.V > VfxHuge) ctx.Warn("uvScale", $"[{uv.U}, {uv.V}] is outside 0..{VfxHuge}{Untried}");
        }
        if (m.Shader != null) Fail("shader", "a surface shader draws a material of kind \"transparent\": this one draws with the game's own shaders. Take it out, or make the kind transparent");
        if (m.ShaderConstants != null) Fail("shaderConstants", "goes with a surface shader, which only kind \"transparent\" takes");
        if (m.Replaces != null && !Guid.TryParse(m.Replaces, out _)) Fail("replaces", $"\"{m.Replaces}\" is not the GUID of one of the game's materials");
        if (m.Replaces != null && m.Was != null) Fail("replaces", "a material that replaces one of the game's has that one's id: \"was\" has no meaning here");
    }

    /// <summary>The most numbers a transparent material's surface hook reads (the builder's kSurfaceMaxConstants).</summary>
    internal const int SurfaceMaxConstants = 16;

    private static void WarnConstant(BlockContext ctx, int at, float value) =>
        SoftLimits.WarnOnce($"Blocks.Materials.ShaderConstants.{ctx.Block}",
            () => $"blocks: {ctx.Mod.Id}: {ctx.Block}: shaderConstants[{at}] = {value:G} is outside the tested -1e30..1e30; used as it is",
            scope: ctx.Mod, sink: msg => BlocksBridge.Log(LogLevel.Warn, msg));

    // A transparent surface: what it takes is tint, shader and shaderConstants, as the builder's kSurfaceFields. A field of the game's shaders on one is an error, never ignored.
    private static void CheckSurface(BlockContext ctx, MaterialBlock m, Action<string, string> fail, Action<string, string?> colour)
    {
        const string Other = "a transparent material draws with its own shader, not the game's: this field has no meaning on one (it takes tint, shader and shaderConstants)";
        foreach (var (field, set) in new (string, bool)[]
                 {
                     ("albedo", m.Albedo != null), ("tintMask", m.TintMask != null), ("gradient", m.Gradient != null),
                     ("anisotropy", m.Anisotropy != null), ("height", m.Height != null), ("vertexAlpha", m.VertexAlpha != null), ("flipBackNormals", m.FlipBackNormals != null), ("normal", m.Normal != null), ("params", m.Params != null), ("metallicRoughness", m.MetallicRoughness != null),
                     ("occlusion", m.Occlusion != null), ("roughness", m.Roughness != null), ("metallic", m.Metallic != null), ("reflectance", m.Reflectance != null),
                     ("emissive", m.Emissive != null), ("alphaTest", m.AlphaTest != null), ("doubleSided", m.DoubleSided != null), ("shadows", m.Shadows != null),
                     ("contactShadows", m.ContactShadows != null), ("frost", m.Frost != null), ("snow", m.Snow != null), ("wetness", m.Wetness != null),
                     ("vertexColor", m.VertexColor != null), ("translucent", m.Translucent != null), ("dissolve", m.Dissolve != null), ("uvScale", m.UvScale != null),
                 })
            if (set) fail(field, Other);
        if (m.Replaces != null)
            fail("replaces", "a transparent material can't replace one of the game's: it draws on another effect, and the game's models carry meshes for the one they have");
        if (m.Was == "") fail("was", "expected the block's old name");
        colour("tint", m.Tint);
        if (m.Shader == null) fail("shader", "a transparent material needs one: the path of its compiled surface hook (.spv) in your mod");
        else if (m.Shader.Length < 5 || !m.Shader.EndsWith(".spv", StringComparison.OrdinalIgnoreCase)) fail("shader", $"expected the path of a compiled .spv in your mod, got \"{m.Shader}\"");
        // The client cook checks containment before reading and warns with a tinted grid on rejection.
        // A server only needs the same material identity, and never opens a shader file.
        if (m.ShaderConstants is { } k)
        {
            if (k.Count > SurfaceMaxConstants) fail("shaderConstants", $"{k.Count} numbers: a surface hook reads {SurfaceMaxConstants} at most");
            for (var i = 0; i < k.Count; i++)
                if (!float.IsFinite(k[i])) fail($"shaderConstants[{i}]", $"{k[i]} is not a finite float32 number");
                else if (MathF.Abs(k[i]) > 1e30f)
                    WarnConstant(ctx, i, k[i]);
        }
    }
}
