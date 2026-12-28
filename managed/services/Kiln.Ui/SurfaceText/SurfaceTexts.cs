// SPDX-License-Identifier: MIT
// Texts in the world, for Kiln.Blocks' placed texts (since 1.0): TextBoard on the game's own camera, Kiln's render textures and scene
// surfaces, and the overlay's fonts (kiln.internal.ui.glyphs). While no text is known nothing of this runs: no tick handler, no
// overlay frame, no capture.
using System.Runtime.InteropServices;

namespace Kiln;

internal sealed class SurfaceTexts : ISurfaceTexts
{
    private const int EverySteps = 8;  // 60 steps a second: 7 or 8 looks

    internal static readonly SurfaceTexts Shared = new();

    private readonly object _lock = new();
    private readonly GameTextStage _stage = new();
    private readonly TextBoard _board;
    private bool _running;

    private SurfaceTexts() => _stage.Letters = (_board = new(_stage)).Letters;

    public SurfaceTextStats Stats => _board.Stats;

    public void Set(SurfaceText text)
    {
        _board.Set(text);
        lock (_lock)
        {
            if (_running || !Client.Available || !Render.Available) return;
            _running = true;
            Kilns(() => Client.Tick += Tick);
        }
    }

    public void Remove(ulong key) => _board.Remove(key);

    public void Clear() => _board.Clear();

    private void Tick(in TickInfo t)
    {
        if (t.Step % EverySteps != 0) return;
        // what is made here is Kiln's: it outlives the mod whose text it is
        Kilns(_board.Step);
        if (!_board.Idle) return;
        lock (_lock)
        {
            if (!_board.Idle || !_running) return;
            _running = false;
            Client.Tick -= Tick;
        }
    }

    internal static void Kilns(Action work)
    {
        var mod = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            using var flow = ModAttribution.WithoutModFlow();
            work();
        }
        finally { ModContext.CurrentMod = mod; }
    }
}

internal sealed class GameTextStage : ITextStage
{
    private const string Name = "Placed text";
    private static readonly TimeSpan LightEvery = TimeSpan.FromMilliseconds(250);

    private RenderTexture? _light;
    private long _lightAgain;
    private bool _lit;
    internal TextLetters Letters = null!;

    public long Now => Environment.TickCount64;

    public bool Look(out RenderCamera camera, out float width, out float height)
    {
        (camera, width, height) = (default, 0, 0);
        if (!Client.InGame) return false;
        Letters.Fonts(TextGlyphs.Generation);
        if (_lit) KeepLight();
        var status = Ui.Status;
        (width, height) = (status.Width, status.Height);
        camera = Render.Camera;
        return width > 0 && height > 0;
    }

    public ITextImage? Image(int width, int height)
    {
        var texture = Render.CreateTexture(width, height, Name);
        var image = new GameImage(texture);
        if (!image.Failed) return image;
        image.Dispose();
        return null;
    }

    public ITextSurface Surface(TextQuad quad) => new GameSurface(this, quad);

    public void Run(Action work) => ThreadPool.UnsafeQueueUserWorkItem(static w => w(), work, preferLocal: false);

    public void Light(bool on)
    {
        _lit = on;
        if (on)
        {
            KeepLight();
            return;
        }
        _light?.Dispose();
        _light = null;
        _lightAgain = 0;
    }

    // One small picture of the world four times a second for all texts together: how bright it is where each stands.
    private void KeepLight()
    {
        if (_light is { State: RenderTextureState.Ended or RenderTextureState.Failed or RenderTextureState.Unavailable } old)
        {
            old.Dispose();
            _light = null;
        }
        if (_light is { Repeating: true } || Now < _lightAgain) return;
        _lightAgain = Now + 2000;
        _light ??= Render.CreateTexture(128, 72, Name + ": light");
        _light.CaptureWorldEvery(LightEvery, readBack: true);
    }

    public void Frames(bool on)
    {
        if (on)
        {
            UiEngine.EnsureStarted();
            UiEngine.FrameHandlers.Add(Read);
        }
        else UiEngine.FrameHandlers.Remove(Read);
        UiEngine.Recount();
    }

    private void Read(UiDraw _)
    {
        if (Letters.Next(64) is { } next && TextGlyphs.Read(next.Font, next.Letters, out var line, out var ascent) is { } read)
            Letters.Take(next.Font, line, read, Now, ascent);
    }

    private sealed class GameImage(RenderTexture texture) : ITextImage
    {
        internal RenderTexture Texture => texture;
        public bool Set(byte[] rgba) => texture.SetPixels(rgba) == RenderTextureReason.None;
        public bool Shown => texture.State == RenderTextureState.Ready && !texture.Pending;
        public bool Failed => texture.State is RenderTextureState.Ended or RenderTextureState.Failed or RenderTextureState.Unavailable;
        public long Bytes => texture.MemoryBytes;
        public void Dispose() => texture.Dispose();
    }

    private sealed class GameSurface : ITextSurface
    {
        private readonly GameTextStage _stage;
        private readonly SurfaceDraw _draw;
        private RenderTexture? _light;

        internal GameSurface(GameTextStage stage, TextQuad quad)
        {
            _stage = stage;
            _draw = Render.DrawSurface(Surface(quad), Pass(quad));
        }

        private static SceneSurface Surface(TextQuad q) => new(q.Center, q.Right, q.Up, q.Width, q.Height, ((GameImage)q.Image).Texture, Name);

        // The paint's colour is in the picture: white lit as the wood would be, taken off the wood's own colour.
        private SurfacePass Pass(TextQuad q) => new(Color.White.WithAlpha((byte)Math.Clamp(MathF.Round(q.Opacity * 255), 1, 255)),
            WorldFaceDepth.Tested, q.Uv, Name)
        {
            DepthBias = q.DepthBias,
            Priority = q.Under ? 0 : 1,
            LightFrom = _light = q.Glows ? null : _stage._light,
            LightGain = q.Glows ? 1 : 1 / q.SurfaceBrightness,
        };

        public bool Update(TextQuad quad) => _draw.Update(Surface(quad), Pass(quad)) == SurfaceDrawReason.None;

        // made again when the light's picture is another one
        public bool Live => _draw.State == SurfaceDrawState.Live && (_light is null || _light == _stage._light);
        public TextLight Light => _draw.Brightness is null ? TextLight.Unknown : TextLight.Known;
        public float? Brightness => _draw.Brightness;
        public bool InView => _draw.LastFrame == SurfaceDrawOutcome.Drawn;
        public void Dispose() => _draw.Dispose();
    }
}

/// <summary>kiln.internal.ui.glyphs v1 (native/services/ui/glyphs_internal.h).</summary>
internal static unsafe class TextGlyphs
{
    internal const string Service = "kiln.internal.ui.glyphs";
    private const uint Found = 1, Ink = 2, OtherFace = 4;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Picture
    {
        public uint Letter, Flags;
        public float Advance, Left, Top;
        public uint Width, Height, Offset;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint, float, Picture*, uint, byte*, uint, uint*, float*, int> Read;
        public delegate* unmanaged[Cdecl]<ulong> Generation;
        public delegate* unmanaged[Cdecl]<uint> FieldWrap;
        public delegate* unmanaged[Cdecl]<uint*, uint*, uint> FieldMarked;
        public delegate* unmanaged[Cdecl]<uint, uint, uint> FieldMark;
    }

    [ThreadStatic] private static byte[]? _coverage;

    internal static bool Available => Find() != null;

    internal static ulong Generation
    {
        get
        {
            var table = Find();
            return table != null && table->Generation != null ? table->Generation() : 0;
        }
    }

    /// <summary>Just before a multi-line text field: its long lines break at its edge.</summary>
    internal static void Wrap()
    {
        var table = Find();
        if (table != null && table->FieldWrap != null) table->FieldWrap();
    }

    /// <summary>What is marked in the text field just drawn, in UTF-8 bytes. Null: it does not take the keys now.</summary>
    internal static (int From, int To)? Marked()
    {
        var table = Find();
        uint from = 0, to = 0;
        return table != null && table->FieldMarked != null && table->FieldMarked(&from, &to) != 0 ? ((int)from, (int)to) : null;
    }

    /// <summary>Marks a part of the text field just drawn and hands it its text anew. False: ask again at the next frame.</summary>
    internal static bool Mark(int from, int to)
    {
        var table = Find();
        return table != null && table->FieldMark != null && table->FieldMark((uint)from, (uint)to) != 0;
    }

    private static Table* Find()
    {
        var t = (Table*)Backend.Current.Service(Service, 1);
        return t != null && t->Header.Version >= 1 && t->Header.Size >= sizeof(Table) && t->Read != null ? t : null;
    }

    /// <summary>Inside an overlay frame: as many of the letters as fit this time. Null: not now.</summary>
    internal static List<TextLetters.Read>? Read(UiFont font, int[] letters, out float line, out float ascent)
    {
        line = ascent = 0;
        var table = Find();
        if (table == null || letters.Length == 0) return null;
        var pictures = new Picture[letters.Length];
        for (var i = 0; i < letters.Length; i++) pictures[i].Letter = (uint)letters[i];
        var coverage = _coverage ??= new byte[1 << 20];
        uint done = 0;
        var metrics = stackalloc float[2];
        fixed (Picture* p = pictures)
        fixed (byte* c = coverage)
            if (table->Read((uint)font, TextLayout.EmPixels, p, (uint)letters.Length, c, (uint)coverage.Length, &done, metrics) != 0) return null;
        (ascent, line) = (metrics[0], metrics[1]);
        if (!(line > 0) || done > letters.Length) return null;
        var read = new List<TextLetters.Read>((int)done);
        for (var i = 0; i < done; i++)
        {
            var g = pictures[i];
            var size = (int)(g.Width * g.Height);
            var ink = (g.Flags & Ink) != 0 && g.Offset + (ulong)size <= (ulong)coverage.Length;
            read.Add(new(letters[i], new((g.Flags & Found) != 0, g.Advance, g.Left, g.Top, ink ? (int)g.Width : 0, ink ? (int)g.Height : 0,
                ink ? coverage.AsSpan((int)g.Offset, size).ToArray() : []), (g.Flags & (Found | OtherFace)) != Found));
        }
        return read;
    }
}
