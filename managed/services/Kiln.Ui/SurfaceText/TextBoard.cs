// SPDX-License-Identifier: MIT
// Which texts in the world are drawn, and with which pictures (since 1.0). Only what is near, in front and in view has a surface;
// equal texts share a picture; pictures share sheets, so 300 signs take a handful of Kiln's 960 images. Everything it needs from the
// game comes through ITextStage: the tests drive it without one.
using System.Numerics;

namespace Kiln;

/// <summary>A text on a rectangle in the world.</summary>
/// <param name="Key">Whose text it is; a second Set with the same key replaces it.</param>
/// <param name="Center">The rectangle's middle.</param>
/// <param name="Right">Where the text runs, as a reader in front sees it (unit).</param>
/// <param name="Up">Its upper side (unit).</param>
/// <param name="Facing">Where the readers stand (unit).</param>
/// <param name="ScaleX">World metres for a metre of the style, along Right.</param>
/// <param name="ScaleY">Along Up.</param>
internal sealed record SurfaceText(ulong Key, WorldPosition Center, Vector3 Right, Vector3 Up, Vector3 Facing, float ScaleX, float ScaleY,
    SurfaceTextStyle Style, string Text);

/// <summary>What the drawn texts cost now.</summary>
/// <param name="Known">Texts this game knows of.</param>
/// <param name="Drawn">Texts with a surface.</param>
/// <param name="Pictures">Different pictures for them.</param>
/// <param name="Sheets">Overlay images those take.</param>
/// <param name="Bytes">Their memory on the graphics card.</param>
internal readonly record struct SurfaceTextStats(int Known, int Drawn, int Pictures, int Sheets, long Bytes);

internal interface ISurfaceTexts
{
    void Set(SurfaceText text);
    void Remove(ulong key);
    void Clear();
    SurfaceTextStats Stats { get; }
}

/// <summary>One surface: a part of a sheet, on a rectangle.</summary>
/// <param name="Under">Drawn below the others: the pale letters of the night (<see cref="TextNight"/>).</param>
internal readonly record struct TextQuad(WorldPosition Center, Vector3 Right, Vector3 Up, float Width, float Height, ITextImage Image,
    Vector4 Uv, float Opacity, bool Glows, float SurfaceBrightness, float DepthBias, bool Under = false);

internal enum TextLight
{
    /// <summary>No reading yet: shown now, it would be as bright as at noon.</summary>
    Unknown,
    Known,
}

internal interface ITextSurface : IDisposable
{
    /// <summary>False: it ended (another world).</summary>
    bool Update(TextQuad quad);
    bool Live { get; }
    TextLight Light { get; }
    /// <summary>The last reading of how bright it is there, 0..1; null: none.</summary>
    float? Brightness { get; }
    /// <summary>The last frame drew it.</summary>
    bool InView { get; }
}

internal interface ITextStage
{
    long Now { get; }
    /// <summary>The camera and the screen's size in pixels; false: nothing is seen now.</summary>
    bool Look(out RenderCamera camera, out float width, out float height);
    /// <summary>A new image; null: no room.</summary>
    ITextImage? Image(int width, int height);
    ITextSurface Surface(TextQuad quad);
    /// <summary>Work for another thread.</summary>
    void Run(Action work);
    /// <summary>Texts that take the light around them are drawn, or none are.</summary>
    void Light(bool on);
    /// <summary>Letters wait for the overlay's frame, or none do.</summary>
    void Frames(bool on);
}

internal sealed class TextBoard(ITextStage stage) : ISurfaceTexts
{
    /// <summary>Texts with a surface at once, the nearest first.</summary>
    internal const int Most = 512;
    internal const int MostSheets = 24;
    /// <summary>How long a picture nobody looks at stays, in ms: a player who turns round twice makes nothing new.</summary>
    internal const long Linger = 10_000;
    private const float Fade = 0.2f;       // the last part of the distance
    private const int Shades = 12;
    private const float Close = 4;         // metres in which the direction does not matter
    private const float Margin = 0.35f;    // radians around the view: a text is there before it comes in
    private const int LettersPerStep = 6000;
    private const long LightWait = 700;

    private readonly record struct Look(string Text, UiFont Font, float Width, float Height, float LetterSize, float Smallest, int Lines,
        bool Wrap, TextAlign Align, bool Marks, int Version);

    private sealed class Laid(TextFitted? fit)
    {
        public readonly TextFitted? Fit = fit;
        private readonly Color?[] _paints = fit is null ? [] : [.. fit.Glyphs.Select(g => g.Paint).Distinct()];
        private Color[]? _all;
        private Color _own;
        /// <summary>The paints seen in it; <paramref name="own"/> is the place's.</summary>
        public Color[] Paints(Color own)
        {
            if (_all is null || _own != own) (_all, _own) = ([.. _paints.Select(p => p ?? own)], own);
            return _all;
        }
        public long Used;
    }

    /// <param name="Night">How bright the pale letters are; 0: the letters as painted.</param>
    private readonly record struct PictureKey(Look Look, int Factor, Color Paint, float Night)
    {
        public int Pad => Night > 0 ? TextNight.Pad(Factor) : 0;
        public (int Width, int Height) Size(TextFitted fit)
        {
            var (w, h) = TextLayout.SizeAt(fit, Factor);
            return (w + 2 * Pad, h + 2 * Pad);
        }
    }

    private sealed class Picture(PictureKey key)
    {
        public readonly PictureKey Key = key;
        public TextSheet? Sheet;
        public SheetRect At;
        public int Version = int.MaxValue, Users;
        public byte[]? Made;
        public long Used;
        public bool Ready => Sheet is { } s && s.Has(Version);
    }

    /// <summary>One surface of a text and its picture.</summary>
    private sealed class Layer
    {
        public ITextSurface? Surface;
        public Picture? Shown, Next;
        public TextQuad Quad;
    }

    private sealed class Entry
    {
        public SurfaceText Text = null!;
        public MarkedText Letters = null!;
        public UiFont[] Fonts = [];
        /// <summary>The letters in their light, which also measure it, and the pale ones under them.</summary>
        public readonly Layer Day = new(), Night = new();
        public TextNight.Mix Mix = TextNight.Mix.ByDay;
        public long Since;
        public bool Lit, Chosen, Read;
        public float Distance;

        public void Take(SurfaceText text)
        {
            if (Text is null || Text.Text != text.Text || Text.Style.Marks != text.Style.Marks || Text.Style.Font != text.Style.Font)
            {
                Letters = TextMarks.Read(text.Text, text.Style.Marks);
                Fonts = TextLayout.Fonts(Letters, text.Style.Font);
            }
            Text = text;
        }
    }

    private readonly object _lock = new();
    private readonly Dictionary<ulong, Entry> _texts = [];
    private readonly Dictionary<Look, Laid> _laid = [];
    private readonly Dictionary<PictureKey, Picture> _pictures = [];
    private readonly List<TextSheet> _sheets = [];
    private readonly List<Entry> _near = [];
    private readonly HashSet<Entry> _drawn = [];
    private bool _light, _frames;
    private long _noImageUntil;

    internal readonly TextLetters Letters = new();

    /// <summary>Nothing to do until the next text: no texts, and nothing of theirs left.</summary>
    internal bool Idle { get { lock (_lock) return _texts.Count == 0 && _drawn.Count == 0 && _sheets.Count == 0; } }

    public SurfaceTextStats Stats
    {
        get { lock (_lock) return new(_texts.Count, _drawn.Count, _pictures.Count, _sheets.Count, _sheets.Sum(s => s.Image.Bytes)); }
    }

    public void Set(SurfaceText text)
    {
        lock (_lock)
        {
            if (text.Text.Length == 0)
            {
                Drop(text.Key);
                return;
            }
            if (!_texts.TryGetValue(text.Key, out var e)) _texts[text.Key] = e = new();
            e.Take(text);
        }
    }

    public void Remove(ulong key)
    {
        lock (_lock) Drop(key);
    }

    private void Drop(ulong key)
    {
        if (_texts.Remove(key, out var e))
        {
            Hide(e);
            if (_texts.Count == 0) Clear();
        }
    }

    /// <summary>Everything goes at once: another world, or nobody has texts any more.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            foreach (var e in _drawn.ToArray()) Hide(e);
            _near.Clear();
            _texts.Clear();
            _laid.Clear();
            _pictures.Clear();
            foreach (var s in _sheets) s.Image.Dispose();
            _sheets.Clear();
            Letters.Clear();
            Wants(light: false, frames: false);
        }
    }

    /// <summary>One look, about eight a second.</summary>
    internal void Step()
    {
        lock (_lock)
        {
            if (_texts.Count == 0)
            {
                if (_sheets.Count > 0 || _drawn.Count > 0 || _light || _frames) Clear();
                return;
            }
            var now = stage.Now;
            if (stage.Look(out var camera, out var width, out var height) && camera.Valid)
            {
                Choose(camera, width, height);
                var letters = LettersPerStep;
                var pixels = height / (2 * MathF.Tan(camera.FovY / 2));
                foreach (var e in _near) Show(e, pixels, now, ref letters);
            }
            else
            {
                foreach (var e in _near) Hide(e);
                _near.Clear();
            }
            Tidy(now);
            Letters.Again(now);
            Wants(_drawn.Any(e => !e.Text.Style.Glows), Letters.Waiting);
        }
    }

    private void Wants(bool light, bool frames)
    {
        if (light != _light) stage.Light(_light = light);
        if (frames != _frames) stage.Frames(_frames = frames);
    }

    private void Choose(in RenderCamera camera, float width, float height)
    {
        var previous = _near.ToArray();
        foreach (var e in previous) e.Chosen = false;
        _near.Clear();
        var forward = camera.Forward;
        var up = MathF.Tan(camera.FovY / 2);
        var side = up * width / height;
        // half the angle from the middle of the screen to its corner
        var cos = MathF.Cos(MathF.Min(MathF.PI, MathF.Atan(MathF.Sqrt(up * up + side * side)) + Margin));
        foreach (var e in _texts.Values)
        {
            var t = e.Text;
            var to = new Vector3((float)(t.Center.X - camera.Position.X), (float)(t.Center.Y - camera.Position.Y), (float)(t.Center.Z - camera.Position.Z));
            var far = to.LengthSquared();
            if (!(far < t.Style.SeenFrom * t.Style.SeenFrom)) continue;
            if (Vector3.Dot(to, t.Facing) >= 0) continue;  // from behind there is the back of a board
            e.Distance = MathF.Sqrt(far);
            if (e.Distance > Close + (t.Style.Width * t.Scale() + t.Style.Height * t.Scale()) && Vector3.Dot(to, forward) < cos * e.Distance) continue;
            _near.Add(e);
        }
        if (_near.Count > Most)
        {
            _near.Sort((a, b) => a.Distance.CompareTo(b.Distance));
            _near.RemoveRange(Most, _near.Count - Most);
        }
        foreach (var e in _near) e.Chosen = true;
        // Even an entry that never got a surface can hold a reservation for its first upload.
        foreach (var e in previous) if (!e.Chosen) Hide(e);
    }

    private void Show(Entry e, float pixels, long now, ref int letters)
    {
        var t = e.Text;
        var style = t.Style;
        var look = new Look(t.Text, style.Font, style.Width, style.Height, style.LetterSize, style.Smallest, style.Lines, style.Wrap, style.Align,
            style.Marks, Letters.VersionOf(e.Fonts));
        if (!_laid.TryGetValue(look, out var laid))
        {
            if (letters <= 0) return;  // the rest at the next look
            if (Letters.For(style.Font, e.Letters) is not { } ink) return;
            letters -= t.Text.Length;
            look = look with { Version = ink.Version };
            _laid[look] = laid = new(TextLayout.Fit(e.Letters, style, ink));
        }
        laid.Used = now;
        if (laid.Fit is not { } fit)
        {
            Hide(e);
            return;
        }
        var seen = fit.Letters * t.ScaleY * pixels / MathF.Max(e.Distance, 0.25f);  // the letters' size on the screen
        var opacity = MathF.Min(1, (1 - e.Distance / style.SeenFrom) / Fade);
        opacity = MathF.Ceiling(MathF.Max(0, opacity) * Shades) / Shades;
        if (e.Day.Surface is null) (e.Since, e.Lit, e.Read, e.Mix) = (now, false, false, TextNight.Mix.ByDay);
        var part = 1f;
        if (!style.Glows)
        {
            // first a reading of the light, then the text: else it flashes in the dark
            if (!e.Lit)
            {
                if (e.Day.Surface is { } s && (s.Light == TextLight.Known || s.InView && now - e.Since > LightWait)) e.Lit = true;
                else part = 0;
                if (e.Day.Surface is { InView: false }) e.Since = now;
            }
            if (e.Day.Surface?.Brightness is { } brightness)
            {
                var mix = TextNight.At(brightness, style, laid.Paints(style.Paint));
                e.Mix = e.Read ? TextNight.Toward(e.Mix, mix) : mix;
                e.Read = true;
            }
        }
        // the pale letters come before the others go, and go after they are back
        if (e.Lit && e.Mix.Rest > 0) Show(e, e.Night, look, fit, seen, style.Night, opacity * e.Mix.Rest, now);
        else if (e.Night.Surface is not null || e.Night.Next is not null) Hide(e.Night, now);
        if (e.Night.Surface is not null) part *= e.Mix.Day;
        // the letters in the light stay, however faint: they are what measures it
        if (!Show(e, e.Day, look, fit, seen, 0, MathF.Max(1 / 255f, opacity * part), now)) Hide(e);
    }

    // One layer of a text. False: it cannot be drawn, or its surface ended.
    private bool Show(Entry e, Layer l, Look look, TextFitted fit, float seen, float night, float opacity, long now)
    {
        var style = e.Text.Style;
        // near a border between two sizes it stays with the one it has
        var had = l.Shown is { } last && last.Key == new PictureKey(look, last.Key.Factor, style.Paint, night) ? last.Key.Factor : 0;
        var factor = FactorFor(seen);
        if (had != 0 && factor != had && (FactorFor(seen * 1.2f) == had || FactorFor(seen / 1.2f) == had)) factor = had;
        var next = PictureOf(new(look, factor, style.Paint, night), fit, now);
        if (next != l.Next)
        {
            Leave(l.Next, now);
            l.Next = next;
            if (next is not null) next.Users++;
        }
        if (next is { Ready: true } && next != l.Shown)
        {
            Leave(l.Shown, now);
            l.Shown = next;
            next.Users++;
        }
        if (l.Shown is not { Sheet: { } sheet } shown) return true;  // nothing to show yet
        // the old picture stays while its successor is made; it is placed by its own layout, so it needs the text it was made for
        if (shown.Key.Look != look) return true;
        var quad = QuadOf(e.Text, fit, shown, sheet, opacity);
        // A valid rectangle can exceed the scene's limits after the prop's transform.
        // Reject just that picture before SceneSurface.Validate can abort the whole pass.
        if (l.Surface is { Live: false } ||
            !(quad.Width is > 0 and <= 65536 && quad.Height is > 0 and <= 65536) ||
            !(Math.Abs(quad.Center.X) <= 1e9 && Math.Abs(quad.Center.Y) <= 1e9 && Math.Abs(quad.Center.Z) <= 1e9) ||
            !(Vector3.Cross(quad.Right, quad.Up).Length() >= 1e-3f))
        {
            Hide(l, now);
            return false;
        }
        if (l.Surface is null)
        {
            // Bind the light to the first draw too. An unknown meter must not leave a sign unlit.
            if (!quad.Glows && !_light) Wants(true, _frames);
            l.Surface = stage.Surface(quad);
            _drawn.Add(e);
        }
        else if (quad != l.Quad && !l.Surface.Update(quad))
        {
            Hide(l, now);
            return false;
        }
        l.Quad = quad;
        return true;
    }

    /// <summary>How far the picture is averaged down for letters <paramref name="seen"/> pixels large on the screen.</summary>
    internal static int FactorFor(float seen) => seen switch
    {
        > TextLayout.EmPixels / 2 * 0.9f => 1,
        > TextLayout.EmPixels / 4 * 0.9f => 2,
        > TextLayout.EmPixels / 8 * 0.9f => 4,
        _ => 8,
    };

    private Picture? PictureOf(PictureKey key, TextFitted fit, long now)
    {
        // one that is wider than an image can be gets fewer pixels, not a cut
        for (; ; key = key with { Factor = key.Factor * 2 })
        {
            var (w, h) = key.Size(fit);
            if (Math.Max(w, h) + 2 * SheetRows.Clear <= TextSheet.Largest) break;
        }
        if (_pictures.TryGetValue(key, out var p))
        {
            p.Used = now;
            Put(p, now);
            return p;
        }
        p = new Picture(key) { Used = now };
        _pictures[p.Key] = p;
        var made = p;
        stage.Run(() =>
        {
            var picture = key.Night > 0 ? TextNight.Picture(fit, key.Factor, key.Paint, key.Night) : TextLayout.Picture(fit, key.Factor, key.Paint);
            Volatile.Write(ref made.Made, picture);
        });
        Put(p, now);
        return p;

        void Put(Picture q, long at)
        {
            if (q.Sheet is not null || Volatile.Read(ref q.Made) is not { } picture) return;
            var (w, h) = key.Size(fit);
            if (Room(w, h, at) is not { } place) return;
            (q.Sheet, q.At) = place;
            q.Version = place.Sheet.Put(place.At, picture);
            q.Made = null;
        }
    }

    private (TextSheet Sheet, SheetRect At)? Room(int w, int h, long now)
    {
        var place = Find();
        if (place is not null) return place;
        if (_sheets.Count >= MostSheets)
        {
            if (!Forget(now, 0)) return null;
            if (Find() is { } freed) return freed;
        }
        if (_sheets.Count >= MostSheets || now < _noImageUntil) return null;
        int width = Math.Max(TextSheet.UsualWidth, (w + 2 * SheetRows.Clear + 63) / 64 * 64);
        int height = Math.Max(TextSheet.UsualHeight, (h + 2 * SheetRows.Clear + 63) / 64 * 64);
        if (stage.Image(width, height) is not { } image)
        {
            _noImageUntil = now + 5000;
            return null;
        }
        _sheets.Add(new(image, width, height));
        return Find();

        (TextSheet, SheetRect)? Find()
        {
            foreach (var s in _sheets)
                if (s.Rows.Take(w, h) is { } at)
                {
                    s.EmptySince = -1;
                    return (s, at);
                }
            return null;
        }
    }

    private static TextQuad QuadOf(SurfaceText t, TextFitted fit, Picture p, TextSheet sheet, float opacity)
    {
        var style = t.Style;
        var metres = fit.MetresPerPixel * p.Key.Factor;
        float w = p.At.Width * metres, h = p.At.Height * metres;
        // from the rectangle's middle to the picture's
        var pad = p.Key.Pad * metres;
        var x = (fit.X - pad + w / 2 - style.Width / 2) * t.ScaleX;
        var y = (style.Height / 2 - fit.Y + pad - h / 2) * t.ScaleY;
        var c = t.Center;
        return new(new(c.X + t.Right.X * x + t.Up.X * y, c.Y + t.Right.Y * x + t.Up.Y * y, c.Z + t.Right.Z * x + t.Up.Z * y),
            t.Right, t.Up, w * t.ScaleX, h * t.ScaleY, sheet.Image,
            new((float)p.At.Width / sheet.Width, (float)p.At.Height / sheet.Height, (float)p.At.X / sheet.Width, (float)p.At.Y / sheet.Height),
            opacity, style.Glows || p.Key.Night > 0, style.SurfaceBrightness, style.DepthBias, Under: p.Key.Night > 0);
    }

    private void Hide(Entry e)
    {
        var now = stage.Now;
        Hide(e.Day, now);
        Hide(e.Night, now);
        _drawn.Remove(e);
    }

    private static void Hide(Layer l, long now)
    {
        l.Surface?.Dispose();
        l.Surface = null;
        Leave(l.Shown, now);
        Leave(l.Next, now);
        l.Shown = l.Next = null;
        l.Quad = default;
    }

    private static void Leave(Picture? p, long now)
    {
        if (p is null) return;
        p.Users--;
        p.Used = now;
    }

    // Gives back pictures nobody has looked at for `linger`; true: at least one.
    private bool Forget(long now, long linger)
    {
        var any = false;
        foreach (var p in _pictures.Values.Where(p => p.Users <= 0 && now - p.Used >= linger).ToArray())
        {
            _pictures.Remove(p.Key);
            p.Sheet?.Free(p.At);
            any |= p.Sheet is not null;
        }
        return any;
    }

    private static bool On(Layer l, TextSheet s) => l.Shown?.Sheet == s || l.Next?.Sheet == s;

    private void Tidy(long now)
    {
        Forget(now, Linger);
        if (_laid.Count > 64)
            foreach (var k in _laid.Where(l => now - l.Value.Used >= Linger).Select(l => l.Key).ToArray()) _laid.Remove(k);
        for (var i = _sheets.Count - 1; i >= 0; i--)
        {
            var s = _sheets[i];
            if (s.Image.Failed)
            {
                // its world ended, or the overlay did: what it held is made again
                foreach (var e in _texts.Values.Where(e => On(e.Day, s) || On(e.Night, s)).ToArray()) Hide(e);
                foreach (var p in _pictures.Values.Where(p => p.Sheet == s).ToArray()) _pictures.Remove(p.Key);
                _noImageUntil = now + 2000;
            }
            else if (s.Rows.Count > 0)
            {
                s.Step(stage.Run);
                continue;
            }
            else if (s.EmptySince < 0)
            {
                s.EmptySince = now;
                continue;
            }
            else if (now - s.EmptySince < Linger) continue;
            _sheets.RemoveAt(i);
            s.Image.Dispose();
        }
    }
}

internal static class SurfaceTextScale
{
    internal static float Scale(this SurfaceText t) => MathF.Max(t.ScaleX, t.ScaleY);
}
