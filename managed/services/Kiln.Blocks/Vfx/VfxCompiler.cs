// SPDX-License-Identifier: MIT
// VfxBlock -> kiln.vfx's builder. The block serialises to the same JSON a data file has, and the builder is the one that runs at boot. The game lists VFX
// once at start, so a definition from code it has not seen is kept for the next start (status "pending"); from a data file it was already read at boot.
// A dedicated server has no builder and no VFX: the block still has its id and its length, which is all the data that names it needs there.
// Blocks.Define(name, VfxBlock, options) (since 0.2.0-dev.29, package 17a S2) lowers the same way and asks kiln.vfx's define_vfx_result
// instead of define_json: an answer (registered, accepted for the next start, refused with a code) in place of a status.
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Kiln;

internal static partial class Compiler
{
    /// <summary>The room for new VFX when nothing is built here to count: the most a client's table holds (4,096, the size Kiln
    /// makes it when the mods need it) less the game's own 1,611 (client 27410447). The builder reads the real one.</summary>
    internal const int VfxRoom = 4096 - 1611;

    private static readonly JsonSerializerOptions VfxWrite = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase), new Vec3Converter() },
    };

    /// <summary>The block as the builder takes it, the same whichever way it was written.</summary>
    internal static JsonObject VfxDefinition(VfxBlock v) => (JsonObject)JsonSerializer.SerializeToNode(v, VfxWrite)!;

    private static BlockHandle DefineVfx(BlockContext ctx, Lowered low, string name, VfxBlock v)
    {
        ctx.Need(ClientsLevel.Mod, null, "a new VFX has to be on every player's game: the server does not send assets");
        CheckVfx(ctx, v);
        var mod = ctx.Mod.Id;
        var guid = BlockIds.Derive(mod, "vfx", v.Was ?? name);
        VfxLayouts.NoteKiln(guid, mod, name);   // Vfx.Layout answers Kiln's six for it (WithVfxParameters, VfxCarried)
        var definition = VfxDefinition(v);
        var (length, loops) = VfxTiming.Length(v);
        // the relay sends a running effect with decals to players who come later (VfxRelay.Resend)
        VfxRelay.NoteDecals(guid, v.Decals is { Count: > 0 } ? loops ? new(VfxRelay.LoopKillSeconds) : length : null);
        low.Json["vfx"] = guid.ToString();
        low.Json["definition"] = definition.DeepClone();
        low.Json["loops"] = loops;
        if (!loops) low.Json["seconds"] = Math.Round(length.At(1), 3);

        var handle = new VfxBlockHandle(mod, name, guid, v, VfxBlockStatus.NotHere);
        // from a data file: the bytes the boot build read, so an unchanged block is known to be the same one
        ctx.Mod.VfxRaw.Remove(name, out var raw);
        handle.Status = Build(ctx, low, name, raw ?? definition.ToJsonString(), guid);
        // the content-ready pass loads the shaders of the mod's effects early (FinishVfx): also for a mod with nothing but effects
        var own = ctx.Mod;
        low.AfterCommit(() => BlockRuntime.Hook(own));
        return handle;
    }

    /// <summary>One Blocks.Define(name, VfxBlock, options) call on this thread: its timing, and kiln.vfx's answer once
    /// <see cref="Build"/> asked for it.</summary>
    internal sealed class VfxAnswerScope(uint timing)
    {
        public uint Timing { get; } = timing;
        public DefinitionRegistrationResult? Result;
    }

    [ThreadStatic] private static VfxAnswerScope? _answer;

    /// <summary>Blocks.Define(name, VfxBlock, options): the lowering of <see cref="Define{T}"/> with kiln.vfx's answer. The block is
    /// the mod's (its handle, its lowered JSON, a name other blocks can use) only when the answer is Registered or
    /// AcceptedNextStart; a refusal leaves nothing behind.</summary>
    internal static DefinitionRegistrationResult DefineVfxWithAnswer(ModBlocks mod, string name, VfxBlock block, uint timing)
    {
        if (KindTransaction.Current is not null)
            throw new InvalidOperationException($"vfx {name}: a VFX defined with an answer is not part of a block kind's plan: define it in the mod's own code");
        if (KindApply.NameReserved(mod, name)) throw new BlockError(name, null, "the name belongs to a block kind's pending or applied plan");
        var scope = new VfxAnswerScope(timing);
        var outer = _answer;
        _answer = scope;
        BlockHandle handle;
        Lowered low;
        string label;
        try
        {
            (handle, low, label) = Lower(mod, name, block);
        }
        finally
        {
            _answer = outer;
        }
        var result = scope.Result ?? throw new InvalidOperationException($"vfx {name}: kiln.vfx gave no answer");
        if (result.Ok)
        {
            low.Commit();
            mod.Handles[name] = handle;
            mod.Lowered[name] = low.Json;
            mod.ReportDirty = true;
            BlocksBridge.Log(LogLevel.Info, $"blocks: {mod.Id}: {label} -> {low.Summary()} ({result.State})");
        }
        else
        {
            BlocksBridge.Log(LogLevel.Info, $"blocks: {mod.Id}: {label}: {result.State} ({result.Code}): {result.Reason}");
        }
        VfxBudgetWatch.Defined(mod.Id, result);
        return result;
    }

    // kiln.vfx's define_vfx_result for the block: a bad block throws by field as define_json's errors do; every other answer is the result.
    private static VfxBlockStatus BuildWithAnswer(BlockContext ctx, Lowered low, string name, string blockJson, Guid guid, VfxAnswerScope scope)
    {
        var mod = ctx.Mod;
        var document = $"{{\"format\":1,\"mod\":{JsonSerializer.Serialize(mod.Id)},\"dir\":{JsonSerializer.Serialize(BlocksBridge.ModDirectory(mod.Id))},\"block\":{blockJson}}}";
        var a = VfxDefinitions.Define(mod.Owner, name, document, scope.Timing);
        if (a.Rc == VfxNative.InvalidArgument)
        {
            var (field, text) = Field(a.Reason ?? "kiln.vfx refused the definition and did not say why", name);
            throw new BlockError(ctx.Block, field, text);
        }
        if (a.Rc == VfxNative.Unavailable) throw VfxCaps.Off(VfxCaps.RegistrationRow, a.Reason ?? "kiln.vfx's result-bearing definitions are off");
        if (a.Rc != VfxNative.Ok) throw new InvalidOperationException($"vfx {name}: kiln.vfx answered {a.Rc}{(a.Reason is { } why ? ": " + why : "")}");
        var result = DefinitionRegistration.ToResult(a.Reply, a.Report);
        if (result.Definition != guid)
            throw new InvalidOperationException($"vfx {name}: kiln.vfx answered for {result.Definition}, and Kiln.Blocks has {guid}: this is a bug");
        scope.Result = result;
        if (result.Ok) Reskins.Registered(mod.Id);  // a block of the mod's is with kiln.vfx: its next unload is told again
        low.Json["status"] = result.State switch
        {
            DefinitionRegistrationState.Registered => "registered",
            DefinitionRegistrationState.AcceptedNextStart => "pending",
            _ => "refused",
        };
        return result.State switch
        {
            DefinitionRegistrationState.Registered => VfxBlockStatus.Registered,
            DefinitionRegistrationState.AcceptedNextStart => VfxBlockStatus.Pending,
            _ => VfxBlockStatus.NotHere,
        };
    }

    private static VfxBlockStatus Build(BlockContext ctx, Lowered low, string name, string blockJson, Guid guid)
    {
        if (_answer is { } answer) return BuildWithAnswer(ctx, low, name, blockJson, guid, answer);
        var mod = ctx.Mod;
        if (StartRefusals(mod) is not { } refused)
        {
            // Nothing is built on this side. What would overflow a client's game is still the author's to hear.
            var count = Blocks.AllMods.Sum(m => m.Handles.Values.Count(h => h is BlockHandle<VfxBlock> && h.Name != name));
            if (count >= VfxRoom)
                throw new BlockError(ctx.Block, null, $"over the game's limit: it has room for {VfxRoom} new VFX across all mods, and {count} are defined already. A client refuses a whole mod that does not fit");
            return VfxBlockStatus.NotHere;
        }
        if (refused.Count > 0) throw new BlockError(ctx.Block, null, refused[0]);

        var document = $"{{\"format\":1,\"mod\":{JsonSerializer.Serialize(mod.Id)},\"dir\":{JsonSerializer.Serialize(BlocksBridge.ModDirectory(mod.Id))},\"vfx\":{{{JsonSerializer.Serialize(name)}:{blockJson}}}}}";
        var report = VfxNative.DefineJson(document, mod.Owner) ?? "";
        var (result, problem, warnings) = ReadVfxReport(report, name, guid);
        foreach (var w in warnings) low.AfterCommit(() => BlocksBridge.Log(LogLevel.Warn, $"blocks: {mod.Id}: vfx {name}: {w}"));
        if (problem != null) throw new BlockError(ctx.Block, problem.Value.Field, problem.Value.Text);
        // a block of the mod's is with kiln.vfx (the budget counts its VFX as the mod's again): its next unload is told again
        Reskins.Registered(mod.Id);
        low.Json["status"] = result.ToString().ToLowerInvariant();
        if (result == VfxBlockStatus.Pending)
            low.AfterCommit(() =>
            {
                var (text, toast) = VfxNative.PendingNote("vfx", name, mod.Id, IsBaked(mod, $"vfx/{name}"));
                lock (mod.Warnings)
                    if (!mod.Warnings.Contains(text)) mod.Warnings.Add(text);
                mod.ReportDirty = true;
                BlocksBridge.Log(LogLevel.Warn, $"blocks: {mod.Id}: {text}");
                Hud.Toast(toast, ToastKind.Warning, 8);
            });
        return result;
    }

    /// <summary>What the start's build refused of a mod, which reads the same to an author whichever block they look at: over a limit, or a manifest that does not fit.
    /// Null: there is no builder on this side. The build is over before mods load, so the first block of a load asks for all of its mod.</summary>
    private static IReadOnlyList<string>? StartRefusals(ModBlocks mod)
    {
        if (mod.VfxRefused is { } known) return known;
        if (VfxNative.BuildStatusJson() is not { } text) return null;
        var status = JsonNode.Parse(text);
        var refused = new List<string>();
        foreach (var x in status?["refusedMods"] as JsonArray ?? [])
            if (x?.GetValue<string>() is { } why && why.StartsWith(mod.Id + ":", StringComparison.Ordinal)) refused.Add(why);
        if (status?["fingerprint"] != null) mod.VfxRefused = refused;  // the report of a build (set_status in boot.cpp), not an empty one
        return refused;
    }

    // Whether the mod's baked file has a block ("vfx/<name>", "materials/<name>"): every start builds the baked one, so its author needs a rebuild, not a restart.
    private static bool IsBaked(ModBlocks mod, string block) =>
        (mod.VfxBaked ??= VfxNative.BakedNames(BlocksBridge.ModDirectory(mod.Id), mod.Id)).Contains(block);

    /// <summary>The builder's report on one block (docs/kiln/services/vfx-cook.md): its status, or what is wrong by field.</summary>
    internal static (VfxBlockStatus Status, (string? Field, string Text)? Problem, List<string> Warnings) ReadVfxReport(string report, string name, Guid guid)
    {
        var warnings = new List<string>();
        JsonObject? doc;
        try { doc = JsonNode.Parse(report) as JsonObject; }
        catch (JsonException) { doc = null; }
        if (doc == null) return (VfxBlockStatus.NotHere, (null, $"kiln.vfx gave no report: {report}"), warnings);
        foreach (var w in doc["warnings"] as JsonArray ?? []) warnings.Add(Field(w?.GetValue<string>() ?? "", name).Text);
        foreach (var e in doc["errors"] as JsonArray ?? [])
        {
            var (field, text) = Field(e?.GetValue<string>() ?? "", name);
            return (VfxBlockStatus.NotHere, (field, text), warnings);
        }
        foreach (var r in doc["refusedMods"] as JsonArray ?? [])
            return (VfxBlockStatus.NotHere, (null, r?.GetValue<string>() ?? "refused"), warnings);
        foreach (var b in doc["blocks"] as JsonArray ?? [])
        {
            if ((string?)b?["name"] != name) continue;
            if (Guid.TryParse((string?)b?["guid"], out var built) && built != guid)
                return (VfxBlockStatus.NotHere, (null, $"kiln.vfx built it as {built}, and Kiln.Blocks has {guid}: this is a bug"), warnings);
            return ((string?)b?["status"] == "registered" ? VfxBlockStatus.Registered : VfxBlockStatus.Pending, null, warnings);
        }
        return (VfxBlockStatus.NotHere, (null, "kiln.vfx did not build it and did not say why"), warnings);
    }

    // "frost-fx: code: vfx.frost_burst.particles[0].maxCount: 4097 is outside 1..4096" -> the field and what is wrong.
    private static (string? Field, string Text) Field(string message, string name)
    {
        var at = message.IndexOf($"vfx.{name}", StringComparison.Ordinal);
        if (at < 0) return (null, message);
        var rest = message[(at + 4 + name.Length)..].TrimStart('.');
        var colon = rest.IndexOf(": ", StringComparison.Ordinal);
        if (colon < 0) return (null, rest.TrimStart(':', ' '));
        return colon == 0 ? (null, rest[2..]) : (rest[..colon], rest[(colon + 2)..]);
    }

    // The builder's rules, for the side that has no builder: a mistake should not wait for someone to start a client. The words are the builder's.
    private static void CheckVfx(BlockContext ctx, VfxBlock v)
    {
        void Fail(string field, string text) => throw new BlockError(ctx.Block, field, text);
        void Between(string field, double? x, double lo, double hi)
        {
            if (x is { } n && (!double.IsFinite(n) || n < lo || n > hi)) Fail(field, $"{n} is outside {lo}..{hi}");
        }
        void WarnRange(string field, double? x, double hardLo, double warnLo, double warnHi)
        {
            if (x is not { } n) return;
            if (!double.IsFinite(n) || !float.IsFinite((float)n)) Fail(field, "not a usable number");
            if (n < hardLo) Fail(field, $"{n} is less than {hardLo}");
            if (n < warnLo || n > warnHi) ctx.Warn(field, $"{n} is outside {warnLo}..{warnHi}{Untried}");
        }
        void WarnInt(string field, int? x, int hardLo, int hardHi, int warnLo, int warnHi)
        {
            if (x is not { } n) return;
            if (n < hardLo || n > hardHi) Fail(field, $"{n} is outside {hardLo}..{hardHi}");
            if (n < warnLo || n > warnHi) ctx.Warn(field, $"{n} is outside {warnLo}..{warnHi}{Untried}");
        }
        void Colour(string field, string? c)
        {
            var t = c?.TrimStart('#');
            if (c != null && (t!.Length is not (3 or 6) || !t.All(char.IsAsciiHexDigit))) Fail(field, $"\"{c}\" is not a colour: #rrggbb");
        }
        var particles = v.Particles ?? [];
        var decals = v.Decals ?? [];
        if (particles.Count == 0 && v.Light == null && decals.Count == 0) Fail("particles", "nothing to draw: give it particles, a light or decals");
        var entries = particles.Count * 2 + (v.Light != null ? 1 : 0) + decals.Count;
        if (entries > EntrySlots) Fail("particles", $"{entries} particle entries (two for each block, one for a light, one for a decal): the game has room for {EntrySlots} in one effect and stops itself on more");
        if (entries > 55) ctx.Warn("particles", $"{entries} particle entries (two for each block, one for a light, one for a decal), more than the largest effect of the game has (55): not tried in the game");
        if (v.CullDistance is { } cull)
        {
            if (!float.IsFinite(cull.Min) || !float.IsFinite(cull.Max) || cull.Min <= 0 || cull.Max <= 0 || cull.Min > cull.Max) Fail("cullDistance", "must be above 0, near before far");
            if (cull.Min > VfxHuge || cull.Max > VfxHuge) ctx.Warn("cullDistance", $"[{cull.Min}, {cull.Max}] is outside 0..{VfxHuge}{Untried}");
        }
        long alive = 0, memory = 0;
        for (var i = 0; i < particles.Count; i++)
        {
            var p = particles[i];
            var at = $"particles[{i}]";
            // The native builder resolves a sprite's material within the same mod, even when
            // the material is in a later file. A rendererless server has no builder to ask.
            if (p.Material is { Name: { Length: > 0 } name } && BlockJson.IsTransparentMaterial(ctx.Mod, name))
                Fail($"{at}.material", $"\"{name}\" is a transparent surface: it has no texture or light for a particle to take. Give the particle its own texture and color");
            if ((p.Burst ?? 0) == 0 && (p.Rate ?? 0) <= 0) Fail(at, "spawns nothing: give it a burst or a rate");
            Between($"{at}.burst", p.Burst, 0, int.MaxValue);
            if (p.Burst > 65535)
                ctx.Warn($"{at}.burst", $"{p.Burst} is above 65535, the most known to work: a block starts 64 particles a tick, so this takes {Math.Min(p.Burst.Value, MostBurst) / 3840} seconds" + (p.Burst > MostBurst ? $", and it ends at {MostBurst}" : ""));
            Between($"{at}.rate", p.Rate, 0, float.MaxValue);
            if (p.Rate > 3840) ctx.Warn($"{at}.rate", $"{p.Rate} is more than a block can start: 64 particles a tick, about 3840 a second. Use several blocks for more");
            WarnRange($"{at}.duration", p.Duration, 0, 0, 86400);
            WarnRange($"{at}.delay", p.Delay, 0, 0, 86400);
            if (p.Loop == true && (p.Duration ?? 0) <= 0) Fail($"{at}.loop", "a loop needs a duration above 0");
            if (p.Space is not (null or ParticleSpace.World or ParticleSpace.Local))
                Fail($"{at}.space", "expected \"world\" or \"local\"");
            if (p.Space == ParticleSpace.Local && p.Shader != null)
                Fail($"{at}.space", "shader hooks use world positions and velocities. Leave out shader or use world space");
            Between($"{at}.maxCount", p.MaxCount, 1, MostAlive);
            if (p.MaxCount > 4096)
                ctx.Warn($"{at}.maxCount", $"{p.MaxCount} is above 4096, the most known to work (the game's own largest is 20000): all effects share the game's particle memory, and other effects can vanish while this one plays");
            alive += p.MaxCount ?? 0;
            memory += (long)(p.MaxCount ?? 0) * (p.Model != null ? 84 : 76);
            if (p.Lifetime is { } life)
            {
                if (!float.IsFinite(life.Min) || !float.IsFinite(life.Max) || life.Min <= 0) Fail($"{at}.lifetime", "must be above 0");
                if (life.Min > life.Max) Fail($"{at}.lifetime", "min is above max");
                if (life.Min > 3600 || life.Max > 3600) ctx.Warn($"{at}.lifetime", $"[{life.Min}, {life.Max}] is outside 0..3600{Untried}");
            }
            // Geometric half-angle: 0..180 degrees covers the full sphere.
            if (p.Spread is { Word: null } cone) Between($"{at}.spread.cone", cone.Degrees, 0, 180);
            WarnRange($"{at}.spawnRadius", p.SpawnRadius, 0, 0, VfxHuge);
            if (p.Shape != null && p.SpawnRadius != null) Fail($"{at}.shape", "say either shape or spawnRadius (a sphere): not both");
            if (p.Shape is { } shape)
            {
                if (!float.IsFinite(shape.A) || !float.IsFinite(shape.Size.X) || !float.IsFinite(shape.Size.Y) || !float.IsFinite(shape.Size.Z) || shape.A < 0 || shape.Size.X < 0 || shape.Size.Y < 0 || shape.Size.Z < 0)
                    Fail($"{at}.shape", "sizes must be finite and at least 0");
                if (shape.A > VfxHuge || shape.Size.X > VfxHuge || shape.Size.Y > VfxHuge || shape.Size.Z > VfxHuge)
                    ctx.Warn($"{at}.shape", $"a size is outside 0..{VfxHuge}{Untried}");
                if (shape.Inner is { } inner && (!float.IsFinite(inner) || inner < 0 || inner > shape.A)) Fail($"{at}.shape.inner", "must be between 0 and the radius");
            }
            if (p.Stretch != null && p.Align != ParticleAlign.Velocity) Fail($"{at}.stretch", "stretches along the velocity: it needs \"align\": \"velocity\"");
            WarnRange($"{at}.stretch", p.Stretch, 0, 0, 100);
            if (p.Align == ParticleAlign.Velocity && (p.FaceCamera == false || (p.Mesh == ParticleMesh.QuadXz && p.FaceCamera != true)))
                Fail($"{at}.align", "\"velocity\" turns a camera-facing quad: it needs faceCamera (a \"quad\" mesh faces the camera unless it says otherwise)");
            if (p.Align is ParticleAlign.Ground or ParticleAlign.Across)
            {
                if (p.Mesh is { } mesh && mesh != ParticleMesh.Quad) Fail($"{at}.mesh", "\"align\" places a quad of its own: leave \"mesh\" out");
                if (p.FaceCamera == true) Fail($"{at}.faceCamera", "\"ground\" and \"across\" don't face the camera: leave \"faceCamera\" out");
                if (p.SpinAxis != null) Fail($"{at}.spinAxis", "\"align\" says what spin turns about here: leave \"spinAxis\" out");
            }
            if (p.AlignAxis != null && p.Align != ParticleAlign.Across) Fail($"{at}.alignAxis", "the direction an \"across\" particle stands across: it needs \"align\": \"across\"");
            if (p.Shader is { } shader)
            {
                if (!shader.File.EndsWith(".spv", StringComparison.OrdinalIgnoreCase)) Fail($"{at}.shader", $"\"{shader.File}\" is not a compiled .spv in your mod (build it with kiln-vfxcook shader build)");
                if (shader.File.StartsWith('/') || shader.File.Contains("..", StringComparison.Ordinal) || shader.File.Contains(':')) Fail($"{at}.shader", $"\"{shader.File}\" must be relative, inside the mod's folder");
                if (shader.Constants != null && shader.Constants.Any(x => !float.IsFinite(x))) Fail($"{at}.shader.constants", "numbers must be finite");
                if (shader.Constants != null && shader.Constants.Any(x => MathF.Abs(x) > VfxHuge)) ctx.Warn($"{at}.shader.constants", $"a number is outside -{VfxHuge}..{VfxHuge}{Untried}");
                if (shader.Constants is { Count: > 8 }) Fail($"{at}.shader.constants", "up to 8 numbers");
            }
            WarnRange($"{at}.drag", p.Drag, 0, 0, VfxHuge);
            WarnRange($"{at}.intensity", p.Intensity, 0, 0, VfxHuge);
            WarnRange($"{at}.depthFade", p.DepthFade, 0, 0, VfxHuge);
            // emissive is saturated to 0..1 as an exposure weight in the sprite shader.
            Between($"{at}.emissive", p.Emissive, 0, 1);
            if (p.Texture is { } tex && !tex.File.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) Fail($"{at}.texture", $"\"{tex.File}\" is not a PNG in your mod");
            if (p.Texture is { } rel && (rel.File.StartsWith('/') || rel.File.Contains("..", StringComparison.Ordinal) || rel.File.Contains(':'))) Fail($"{at}.texture", $"\"{rel.File}\" must be relative, inside the mod's folder");
            if (p.Flipbook is { } flip)
            {
                // Packed as columns | (rows << 16) in KS_FLIPBOOK (16 bits each); warn above 1024.
                WarnInt($"{at}.flipbook.columns", flip.Columns, 1, 65535, 1, 1024);
                WarnInt($"{at}.flipbook.rows", flip.Rows, 1, 65535, 1, 1024);
            }
            if (p.Color is { One: { } one }) Colour($"{at}.color", one);
            foreach (var c in p.Color?.List ?? []) Colour($"{at}.color", c);
            CheckModel(ctx, at, p, Fail);
        }
        // Counted to the byte by the builder (build_vfx); here only what the block asks for itself.
        if (memory > 64L << 20)
            Fail("particles", $"room for {alive} particles takes {(memory + 0xfffff) >> 20} MiB: all effects in the world share 64 MiB, so it could never play and would push the others out. Lower maxCount");
        if (v.Light is { } light)
        {
            Colour("light.color", light.Color);
            if (light.Radius is { } lr)
            {
                if (!float.IsFinite(lr) || lr <= 0) Fail("light.radius", $"{lr} must be more than 0");
                if (lr > 64) ctx.Warn("light.radius", "larger than 64 m: the module clamps it");
            }
            WarnRange("light.brightness", light.Brightness, 0, 0, VfxHuge);
            WarnRange("light.lifetime", light.Lifetime, 0, 0, 86400);
            WarnRange("light.fadeIn", light.FadeIn, 0, 0, 86400);
            WarnRange("light.fadeOut", light.FadeOut, 0, 0, 86400);
            WarnRange("light.flicker", light.Flicker, 0, 0, 1);
            // Packed into 8 bits of KL_FLAGS: round((1 - fog) * 255).
            Between("light.fog", light.Fog, 0, 1);
        }
        for (var i = 0; i < decals.Count; i++) CheckDecal(ctx, $"decals[{i}]", decals[i], Fail, Between, Colour);
    }

    // A decal's rules (cook/define.cpp parse_decal, the same words).
    private static void CheckDecal(BlockContext ctx, string at, DecalBlock? d, Action<string, string> fail, Action<string, double?, double, double> between, Action<string, string?> colour)
    {
        if (d == null) { fail(at, "expected a decal, got null"); return; }
        void Warn(string field, string text) =>
            SoftLimits.WarnOnce($"Blocks.Vfx.{ctx.Mod.Id}.{field}",
                () => $"blocks: {ctx.Mod.Id}: {ctx.Block}.{field}: {text}",
                scope: ctx.Mod, sink: msg => BlocksBridge.Log(LogLevel.Warn, msg));
        void Image(string field, VfxTexture? image)
        {
            if (image is not { } t) return;
            var file = t.File ?? "";
            if (file.Length == 0 || file[0] is '/' or '\\' || file.Contains(':') || file.Contains('\0') || file.Split(['/', '\\']).Contains("..", StringComparer.Ordinal))
                fail($"{at}.{field}", "must be relative, inside the mod's folder");
            else if (!file.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                fail($"{at}.{field}", $"\"{file}\" is not a PNG in your mod");
        }
        void Metres(string field, float? x)
        {
            if (x is not { } n) return;
            if (!float.IsFinite(n) || n <= 0) fail($"{at}.{field}", "must be above 0");
            else if (n > VfxHuge) Warn(field, $"{n:G} exceeds the tested 1000000 m range (the GPU decal shader clamps half-extents at 16000 m); using as asked");
        }
        void SoftSeconds(string field, float? x)
        {
            if (x is not { } n) return;
            if (!float.IsFinite(n) || n < 0) fail($"{at}.{field}", $"{n} is less than 0");
            else if (n > 86400f) Warn(field, $"{n:G} s exceeds the tested 86400 s range; using as asked");
        }
        void Finite(string field, float x)
        {
            if (!float.IsFinite(x)) fail($"{at}.{field}", "numbers must be finite");
            else if (MathF.Abs(x) > VfxHuge) Warn(field, $"{x:G} is outside the tested -1000000..1000000 range; using as asked");
        }
        if (d.Texture == null) fail($"{at}.texture", "a decal needs an image: a PNG with alpha in your mod");
        Image("texture", d.Texture);
        Image("normal", d.Normal);
        colour($"{at}.color", d.Color);
        Metres("size", d.Size);
        Metres("length", d.Length);
        Metres("depth", d.Depth);
        between($"{at}.alpha", d.Alpha, 0, 1);
        SoftSeconds("lifetime", d.Lifetime);
        SoftSeconds("fadeIn", d.FadeIn);
        SoftSeconds("fadeOut", d.FadeOut);
        between($"{at}.roughness", d.Roughness, 0, 1);
        between($"{at}.metallic", d.Metallic, 0, 1);
        between($"{at}.maxSlope", d.MaxSlope, 0, 180);
        if (d.MaxSlope is { } slope && float.IsFinite(slope) && slope is >= 0 and < 5)
            Warn("maxSlope", $"{slope:G} degrees is below the tested 5..180 range (the decal fades out on nearly every surface); using as asked");
        between($"{at}.flattenGrass", d.FlattenGrass, 0, 1);
        if (d.Rotation is { } turn)
        {
            Finite("rotation", turn.Min);
            Finite("rotation", turn.Max);
            if (turn.Min > turn.Max) fail($"{at}.rotation", "min is above max");
        }
        if (d.Offset is { } offset) { Finite("offset", offset.X); Finite("offset", offset.Y); Finite("offset", offset.Z); }
        if (d.Surfaces is { } surfaces && (surfaces == 0 || (surfaces & ~DecalSurfaces.All) != 0))
            fail($"{at}.surfaces", "name at least one surface, and only the ones DecalSurfaces has");
    }

    private const float VfxHuge = 1e6f;
    // The builder's limits (kEntrySlots, kMaxAlive and kMostBurst in native/services/vfx/cook).
    private const int EntrySlots = 64, MostAlive = 798914, MostBurst = 1048576;
    private const string Untried = ", the range known to work: it is used as written, and may look wrong or not show";

    // A model particle's fields (cook/define.cpp parse_model, the same words): a portable model, axes with a direction, and none of the quad's look.
    private static void CheckModel(BlockContext ctx, string at, ParticleBlock p, Action<string, string> fail)
    {
        void Axis(string field, Vector3 a)
        {
            if (!float.IsFinite(a.X) || !float.IsFinite(a.Y) || !float.IsFinite(a.Z))
                fail(field, "numbers must be finite");
            if (MathF.Abs(a.X) > VfxHuge || MathF.Abs(a.Y) > VfxHuge || MathF.Abs(a.Z) > VfxHuge)
                ctx.Warn(field, $"a number is outside -{VfxHuge}..{VfxHuge}{Untried}");
            if (!(a.Length() > 1e-6f)) fail(field, $"an axis needs a direction: [{a.X}, {a.Y}, {a.Z}] has no length");
        }
        if (p.Model is { } model)
        {
            if (model.IsNone) fail($"{at}.model", "names no model: leave \"model\" out for a quad");
            if (!model.IsNone && model.Kind is not (GameModelRefKind.Item or GameModelRefKind.Prop))
                fail($"{at}.model", (model.IsPortable ? "takes an item's or a template's model" : "a live model belongs to one entity and is never stored") + ": give an item: or prop: key (GameModelRef.Item, GameModelRef.Prop)");
        }
        var isModel = p.Model != null;
        if (p.FallbackTexture is { } fallback)
        {
            if (!isModel) fail($"{at}.fallbackTexture", "a fallback texture needs \"model\"");
            var file = fallback.File;
            if (string.IsNullOrEmpty(file) || file[0] is '/' or '\\' || file.Contains(':') || file.Contains('\0') ||
                file.Split(['/', '\\']).Contains("..", StringComparer.Ordinal))
                fail($"{at}.fallbackTexture", "expected a relative path inside the mod's folder");
            else if (!file.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                fail($"{at}.fallbackTexture", "expected a PNG in your mod");
        }
        if (p.AlignAxis is { } alignAxis) Axis($"{at}.alignAxis", alignAxis);
        if (p.SpinAxis is { } spinAxis)
        {
            if (!isModel && p.Align is not (ParticleAlign.Ground or ParticleAlign.Across) && (p.FaceCamera ?? p.Mesh != ParticleMesh.QuadXz))
                fail($"{at}.spinAxis", "a quad that faces the camera rolls around the view axis: \"spinAxis\" turns a model, or a quad that doesn't face the camera (\"mesh\": \"quad-xz\", or \"faceCamera\": false)");
            Axis($"{at}.spinAxis", spinAxis);
        }
        if (p.Orbit is { } orbit)
        {
            if (!isModel) fail($"{at}.orbit", "circles a model: it needs \"model\"");
            Axis($"{at}.orbit.axis", orbit.Axis);
            if (!float.IsFinite(orbit.Radius) || orbit.Radius < 0) fail($"{at}.orbit.radius", $"{orbit.Radius} must be finite and at least 0");
            if (orbit.Radius > VfxHuge) ctx.Warn($"{at}.orbit.radius", $"{orbit.Radius} is outside 0..{VfxHuge}{Untried}");
            var rate = orbit.DegreesPerSecond;
            if (!float.IsFinite(rate.Min) || !float.IsFinite(rate.Max))
                fail($"{at}.orbit.degreesPerSecond", "numbers must be finite");
            if (MathF.Abs(rate.Min) > VfxHuge || MathF.Abs(rate.Max) > VfxHuge)
                ctx.Warn($"{at}.orbit.degreesPerSecond", $"a number is outside -{VfxHuge}..{VfxHuge}{Untried}");
            if (rate.Min > rate.Max) fail($"{at}.orbit.degreesPerSecond", "min is above max");
            if (!float.IsFinite(orbit.PhaseDegrees)) fail($"{at}.orbit.phaseDegrees", $"{orbit.PhaseDegrees} must be finite");
            if (MathF.Abs(orbit.PhaseDegrees) > VfxHuge) ctx.Warn($"{at}.orbit.phaseDegrees", $"{orbit.PhaseDegrees} is outside -{VfxHuge}..{VfxHuge}{Untried}");
        }
        if (!isModel) return;
        (string Field, bool Said)[] look =
        [
            ("texture", p.Texture != null), ("sampler", p.Sampler != null), ("flipbook", p.Flipbook != null), ("mesh", p.Mesh != null),
            ("material", p.Material != null), ("shader", p.Shader != null), ("blend", p.Blend != null), ("lit", p.Lit != null),
            ("faceCamera", p.FaceCamera != null), ("align", p.Align != null), ("alignAxis", p.AlignAxis != null), ("stretch", p.Stretch != null), ("depthFade", p.DepthFade != null),
            ("emissive", p.Emissive != null),
        ];
        foreach (var (field, said) in look)
            if (said) fail($"{at}.{field}", $"a model particle draws the game model with its own materials: leave out \"{field}\"");
    }
}
