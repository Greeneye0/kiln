// SPDX-License-Identifier: MIT
// What Kiln.Blocks needs from the inside of Kiln: Kiln.Blocks compiles blocks down to what kiln.content, kiln.gamedata and kiln.assets
// take, as the calling mod or, for a data-only mod's blocks/*.json, as an owner of its own. docs/kiln/modding/blocks.md.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

internal static unsafe class BlocksBridge
{
    public static string? CallerModId => ModContext.CurrentMod?.Info.Id;

    /// <summary>The actual mod lifetime of UI defined in code or read later by the data service. The guard stays
    /// bound to that instance after a same-id reload; it never consults a stale polling cache.</summary>
    public static (Func<bool> Alive, IDisposable Watch)? TrackUiOwner(string id, Action retired)
    {
        var caller = ModContext.CurrentMod;
        var info = caller?.Info.Id == id ? caller.Info : Mods.Get(id)?.Info;
        if (info == null) return null; // no host in unit tests
        var mod = ModContext.FindLive(info);
        if (mod == null) return (() => false, new UiOwnerWatch(null, retired));
        mod.Retiring += retired;
        var watch = new UiOwnerWatch(mod, retired);
        if (!mod.Alive) retired(); // retirement may have taken its callback snapshot before the subscription
        return (() => mod.Alive, watch);
    }

    private sealed class UiOwnerWatch(ModContext? mod, Action retired) : IDisposable
    {
        public void Dispose() { if (mod != null) mod.Retiring -= retired; }
    }

    /// <summary>Give a generated ability the real mod owner even when its data compiled on a service tick.</summary>
    public static bool RunAsUiOwner(string id, Action run)
    {
        var previous = ModContext.CurrentMod;
        var info = previous?.Info.Id == id ? previous.Info : Mods.Get(id)?.Info;
        var owner = info == null ? null : ModContext.FindLive(info);
        if (info != null && owner == null) return false;
        var outer = ModAttribution.Capture();
        outer.SwitchTo(owner);
        try { run(); return true; }
        finally { outer.Restore(); }
    }

    /// <summary>The calling mod's owner: its layers come off with it. A late caller (code of a mod that already unloaded)
    /// gets its revoked owner, untracked (Blocks.Define's ledger, whose late call the log names; StationMenus.Define asks
    /// <see cref="TryCallerOwner"/>).</summary>
    public static ulong CallerOwner() => Content.Owner("Blocks.Define");

    /// <summary>The calling mod's owner, tracked: false for a late call (code of a mod that already unloaded; logged once),
    /// and the caller does nothing. Kiln's own call outside a mod throws.</summary>
    public static bool TryCallerOwner(string api, out ulong owner) => Content.TryOwner(api, out owner);

    /// <summary>An owner of Kiln's for a data-only mod's blocks.</summary>
    public static ulong ServiceOwner(string label)
    {
        var owner = Backend.Current.OwnerCreate(label);
        if (Content.T != null && owner != 0)
        {
            using var s = new ContentNative.Utf8(label);
            Content.T->LabelOwner(owner, s.Str);
        }
        return owner;
    }

    public static void Log(LogLevel level, string text)
    {
        try { Backend.Current.Log(0, level, text); } catch { }
    }

    /// <summary>A loaded mod's folder, or empty.</summary>
    public static string ModDirectory(string mod) => Mods.Get(mod)?.Directory is { } dir ? ModFiles.ContentDirectory(dir) : "";

    /// <summary>This is a game client: it draws models, so a mod's cooked files matter here.</summary>
    public static bool IsClient => Kiln.Client.IsClient;

    /// <summary>Whether a native service runs on this side.</summary>
    public static bool HasService(string name, uint minVersion) => Backend.Current.Service(name, minVersion) != 0;

    /// <summary>The UI looks the texture key <paramref name="from"/> up as <paramref name="to"/> until kiln.assets serves an icon under it: a PNG icon of a
    /// block's own named in game data before the UI cache knows it. False: kiln.content here has no such call (an older build).</summary>
    public static bool IconAlias(Guid from, Guid to)
    {
        var t = Content.T;
        if (!ContentNative.HasIconAlias(t)) return false;
        var f = from.ToByteArray();
        var g = to.ToByteArray();
        fixed (byte* pf = f, pg = g) return t->IconAlias(pf, pg) == 0;
    }

    /// <summary>A native service's table, for Kiln.Blocks' own bindings. 0: not here.</summary>
    public static nint ServiceTable(string name, uint minVersion) => (nint)Backend.Current.Service(name, minVersion);

    public static IDisposable AddTick(string name, Action<ulong> step) => ServiceTick.Add(name, (in TickInfo t) => step(t.Step));

    public static void Register(ItemDefinition d, ulong owner) => NewContent.Register(d, owner);
    public static void Register(RecipeDefinition d, ulong owner) => NewContent.Register(d, owner);
    public static void DefineClone(GameDataRegistry r, JsonObject d, ulong owner) => r.Define(d, owner);
    public static ContentReport ApplyAs(ulong owner, string json, string source) => Content.ApplyAs(owner, json, source);

    /// <summary>Opens a content transaction for <paramref name="owner"/> (ContentTransaction.cs): its applications can be taken back whole.</summary>
    public static ContentTransaction BeginTransaction(ulong owner) => ContentTransaction.Begin(owner);

    /// <summary>Takes every layer of <paramref name="owner"/> off (fail closed). Returns how many fields were put back.</summary>
    public static int RevertOwner(ulong owner)
    {
        var t = Content.Require("Content.RevertOwner");
        var n = (int)t->RevertOwner(owner);
        if (n > 0) Content.Changed(ContentChange.Reverted, null, "");
        return n;
    }

    /// <summary>Where a mod's blocks report goes (kiln/data/blocks/&lt;mod&gt;.json): <c>kiln blocks</c> reads it.</summary>
    public static string BlockReportFile(string mod)
    {
        var dir = Mods.Get(mod)?.Directory ?? throw new InvalidOperationException($"mod {mod} is not loaded");
        return Path.GetFullPath(Path.Combine(dir, "..", "..", "data", "blocks", mod + ".json"));
    }

    /// <summary>The world's own data can be read (Kiln.Saves): on a dedicated server always, on a game client's hosted world once the game has loaded it.</summary>
    public static bool WorldDataReady => Saves.Available && Saves.WorldDataReady && Saves.WorldId is not null;

    /// <summary>Runs <paramref name="fn"/> (a <c>WorldData</c> call, on the tick thread) under a data context of Kiln's own, <paramref name="id"/>: a service has no mod whose keys these would be.
    /// The context is made once, into <paramref name="context"/>.</summary>
    public static T AsData<T>(ref ModContext? context, string id, Func<T> fn)
    {
        context ??= HostAccess.CreateContext(new ModInfo(id, id, "1", AppContext.BaseDirectory), 0, AppContext.BaseDirectory);
        var previous = ModAttribution.Capture();
        previous.SwitchTo(context);
        try { return fn(); }
        finally { previous.Restore(); }
    }

    /// <summary>What the content sync would send a Kiln client now.</summary>
    public static string? SyncExport() => ContentSync.ExportJson((1u << (int)ContentKind.Items) | (1u << (int)ContentKind.Recipes) | (1u << 16), out _);

    /// <summary>Runs after every content application, at the next tick when content is ready already, and whenever <paramref name="again"/>
    /// says so, until it says it is done: clones are registered a little after content is ready.</summary>
    public static void OnReady(Func<bool> run, Func<bool>? again = null)
    {
        var last = ulong.MaxValue;
        ServiceTick.Add("kiln blocks ready", (in TickInfo t) =>
        {
            if (t.Step % 4 != 1 || Content.Status() is not { Ready: true } st || (st.Generation == last && again?.Invoke() != true)) return;
            try { if (run()) last = st.Generation; }
            catch (Exception e)
            {
                last = st.Generation;
                Log(LogLevel.Error, $"blocks: applying config values: {e}");
            }
        });
    }

    /// <summary>Runs once, some steps from now, on the tick thread.</summary>
    public static void After(int steps, Action run)
    {
        ulong due = 0;
        IDisposable? tick = null;
        tick = ServiceTick.Add("kiln blocks later", (in TickInfo t) =>
        {
            if (due == 0) due = t.Step + (ulong)steps;
            if (t.Step < due) return;
            tick?.Dispose();
            try { run(); }
            catch (Exception e) { Log(LogLevel.Error, $"blocks: {e}"); }
        });
    }

    /// <summary>The manifest's <c>clients</c> of a loaded mod: <c>none</c>, <c>kiln</c> or <c>mod</c>, with the loader's defaults.</summary>
    public static string ManifestClients(string modId)
    {
        var m = Mods.Get(modId);
        if (m == null) return "mod";
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(ModFiles.ContentDirectory(m.Directory), "kiln.mod.json")),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.TryGetProperty("clients", out var c) && c.GetString() is { Length: > 0 } s) return s;
        }
        catch (Exception e) when (e is IOException or JsonException) { return "mod"; }
        return m.Side == ModSide.Server ? "none" : "mod";
    }
}
