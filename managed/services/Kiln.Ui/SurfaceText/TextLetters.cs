// SPDX-License-Identifier: MIT
// The letters texts are made of (since 1.0): read once from the overlay's fonts and kept. The overlay gives letters only inside its
// frame, so what is missing waits here for the next one.
namespace Kiln;

internal sealed class TextLetters
{
    /// <summary>Normal cache size across fonts. Keep room for at least one whole notice.</summary>
    internal const int Kept = 2048;
    private int _limit = Kept;
    // The game's fonts come from its data and may load after the first text: a letter another font lent is asked again.
    private const long AgainEvery = 3000;
    private const int AgainAtMost = 40;

    private sealed class Face
    {
        public readonly Dictionary<int, GlyphInk> Ink = [];
        public readonly HashSet<int> Wanted = [], Lent = [];
        public float Line, Ascent;
        public int Version, Again;
        public long Next;
    }

    /// <summary>A letter as read: its picture, and whether another font than the one asked for lent it.</summary>
    internal readonly record struct Read(int Letter, GlyphInk Ink, bool Lent);

    private readonly object _lock = new();
    private readonly Dictionary<UiFont, Face> _faces = [];
    private int _version;
    private ulong _generation;

    // Only copied pixels cross the render thread boundary. A rebuilt set of fonts invalidates
    // layouts too, including letters that used to be present in the requested font.
    internal void Fonts(ulong generation)
    {
        lock (_lock)
        {
            if (_generation == generation) return;
            _generation = generation;
            _faces.Clear();
            _limit = Kept;
            _version++;
        }
    }

    /// <summary>Letters wait to be read: the overlay's frame is needed.</summary>
    internal bool Waiting { get { lock (_lock) return _faces.Values.Any(f => f.Wanted.Count > 0); } }

    /// <summary>The letters of <paramref name="text"/> in all the cuts of <paramref name="font"/> it uses. Null: they are asked for,
    /// come again.</summary>
    internal TextInk? For(UiFont font, MarkedText text)
    {
        lock (_lock)
        {
            var ink = new Dictionary<(UiFont, int), GlyphInk>();
            var faces = new Dictionary<UiFont, TextFace>();
            var whole = true;
            var version = 0;
            var count = 0;
            foreach (var (cut, letter) in TextLayout.Needs(text, font))
            {
                if (!_faces.TryGetValue(cut, out var face)) _faces[cut] = face = new() { Version = _version };
                count++;
                version = Math.Max(version, face.Version);
                faces[cut] = new(face.Ascent, face.Line);
                if (face.Ink.TryGetValue(letter, out var g)) ink[(cut, letter)] = g;
                else (whole, _) = (false, face.Wanted.Add(letter));
                whole &= face.Line > 0;
            }
            // Needs is distinct. A notice longer than the cache would otherwise lose its
            // first letters before its last batch arrived. Never sum the sizes of signs.
            _limit = Math.Max(_limit, count);
            return whole ? new(ink, faces, _faces[font].Line, version) : null;
        }
    }

    /// <summary>The version of these cuts together: it grows with each change to one of them.</summary>
    internal int VersionOf(params ReadOnlySpan<UiFont> fonts)
    {
        lock (_lock)
        {
            var version = 0;
            foreach (var font in fonts) version = Math.Max(version, _faces.TryGetValue(font, out var face) ? face.Version : _version);
            return version;
        }
    }

    /// <summary>What to read next: up to <paramref name="most"/> letters of one font.</summary>
    internal (UiFont Font, int[] Letters)? Next(int most)
    {
        lock (_lock)
        {
            foreach (var (font, face) in _faces)
                if (face.Wanted.Count > 0) return (font, face.Wanted.Take(most).ToArray());
            return null;
        }
    }

    internal void Take(UiFont font, float line, IEnumerable<Read> letters, long now, float ascent = 0)
    {
        lock (_lock)
        {
            if (!_faces.TryGetValue(font, out var face)) return;
            if (_faces.Values.Sum(f => f.Ink.Count) > _limit)
            {
                var full = _faces.Values.MaxBy(f => f.Ink.Count)!;
                full.Ink.Clear();
                full.Lent.Clear();
            }
            var changed = face.Line > 0 && (face.Line != line || face.Ascent != ascent);
            (face.Line, face.Ascent) = (line, ascent);
            foreach (var (letter, ink, lent) in letters)
            {
                face.Wanted.Remove(letter);
                if (face.Lent.Contains(letter) && (!lent || face.Ink[letter].Found != ink.Found)) changed = true;
                if (lent) face.Lent.Add(letter);
                else face.Lent.Remove(letter);
                face.Ink[letter] = ink.Found ? ink : TextLayout.Missing(line);
            }
            if (changed) face.Version = ++_version;
            if (face.Lent.Count > 0 && face.Next == 0) face.Next = now + AgainEvery;
        }
    }

    /// <summary>Asks once more for letters another font lent, for the first two minutes.</summary>
    internal void Again(long now)
    {
        lock (_lock)
            foreach (var face in _faces.Values)
            {
                if (face.Lent.Count == 0 || face.Next == 0 || now < face.Next || face.Again >= AgainAtMost) continue;
                face.Again++;
                face.Next = now + AgainEvery;
                face.Wanted.UnionWith(face.Lent);
            }
    }

    internal void Clear()
    {
        lock (_lock)
        {
            _faces.Clear();
            _limit = Kept;
        }
    }
}
