// Made by tools/docs-site/snippets.py from docs/kiln/modding/community-libraries.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_community_libraries_3
{
    public static class Sparks { public static class Api { public static LibraryCall<(string effect, float x, float y, float z, uint tint, float size, float speed), bool> Play => default; } }
    public sealed partial class Snippet : Mod
    {
#line 417 "docs/kiln/modding/community-libraries.md"
public override void OnLoad() => Context.Libraries.Provide(Sparks.Api.Play, Play);

private LibraryAnswer<bool> Play((string effect, float x, float y, float z, uint tint, float size, float speed) ask)
{
    var tint = new Color((byte)(ask.tint >> 16), (byte)(ask.tint >> 8), (byte)ask.tint);
    var handle = Vfx.PlayAt(VfxId.Named(Context, ask.effect), new WorldPosition(ask.x, ask.y, ask.z),
        parameters: new VfxParams().Set("color", tint).Set("size", ask.size).Set("speed", ask.speed));
    return LibraryAnswer<bool>.Accept(!handle.IsNone);
}
#line default
    }
}

namespace DocSnippets.docs_modding_community_libraries_4
{
    public static class Sparks { public static class Api { public static LibraryCall<(string effect, float x, float y, float z, uint tint, float size, float speed), bool> Play => default; } }
    public sealed partial class Snippet : Mod
    {
#line 432 "docs/kiln/modding/community-libraries.md"
private LibraryBinding<(string effect, float x, float y, float z, uint tint, float size, float speed), bool> _play;

private readonly Queue<WorldPosition> _bursts = new();

public override void OnLoad()
{
    _play = Context.Libraries.Bind(Sparks.Api.Play);
    Context.Tick.Pre += OnTick;
    Commands.Register("burst", ctx => { if (World.Position(ctx.Source.Player) is { } at) _bursts.Enqueue(at); });
}

private void OnTick(in TickInfo tick)
{
    while (_bursts.TryDequeue(out var at))
    {
        var reply = _play.TryCall(Context.Libraries.World, ("burst", (float)at.X, (float)at.Y, (float)at.Z, 0x40A0FF, 2f, 0.5f));
        if (!reply.Succeeded) Log.Warn($"{reply.Reason} {reply.Remedy}");
    }
}
#line default
    }
}
