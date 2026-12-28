// SPDX-License-Identifier: MIT
// Many small pictures of text in one overlay image (since 1.0): Kiln has 960 images for every mod together, and a market has 300
// signs. Rows of like height ("shelves"), each with its free gaps.
using System.Runtime.InteropServices;

namespace Kiln;

internal readonly record struct SheetRect(int X, int Y, int Width, int Height);

/// <summary>Where pictures stand in a sheet.</summary>
internal sealed class SheetRows(int width, int height)
{
    /// <summary>Pixels around a picture that stay clear, so that the smaller versions of the sheet do not mix neighbours.</summary>
    internal const int Clear = 4;
    private const int RowStep = 16;

    private sealed class Shelf(int y, int height, int width)
    {
        public readonly int Y = y, Height = height;
        public readonly List<(int X, int Width)> Free = [(0, width)];
    }

    private readonly List<Shelf> _shelves = [];

    internal int Count { get; private set; }

    /// <summary>A place for a picture of this size, its clear edge included around it; null: it does not fit.</summary>
    internal SheetRect? Take(int w, int h)
    {
        int needWidth = w + 2 * Clear, needHeight = (h + 2 * Clear + RowStep - 1) / RowStep * RowStep;
        if (needWidth > width || needHeight > height) return null;
        Shelf? best = null;
        var gap = -1;
        foreach (var shelf in _shelves)
        {
            // a row up to half again as high as needed is better than none
            if (shelf.Height < needHeight || shelf.Height > needHeight * 3 / 2 || best is not null && shelf.Height >= best.Height) continue;
            var i = shelf.Free.FindIndex(f => f.Width >= needWidth);
            if (i >= 0) (best, gap) = (shelf, i);
        }
        if (best is null)
        {
            var y = _shelves.Count == 0 ? 0 : _shelves[^1].Y + _shelves[^1].Height;
            if (y + needHeight > height) return null;
            _shelves.Add(best = new Shelf(y, needHeight, width));
            gap = 0;
        }
        var (x, room) = best.Free[gap];
        if (room == needWidth) best.Free.RemoveAt(gap);
        else best.Free[gap] = (x + needWidth, room - needWidth);
        Count++;
        return new(x + Clear, best.Y + Clear, w, h);
    }

    internal void Give(SheetRect r)
    {
        var shelf = _shelves.Find(s => r.Y - Clear == s.Y);
        if (shelf is null) return;
        int x = r.X - Clear, w = r.Width + 2 * Clear;
        var at = shelf.Free.FindIndex(f => f.X > x);
        if (at < 0) at = shelf.Free.Count;
        shelf.Free.Insert(at, (x, w));
        if (at + 1 < shelf.Free.Count && x + w == shelf.Free[at + 1].X)
        {
            shelf.Free[at] = (x, w + shelf.Free[at + 1].Width);
            shelf.Free.RemoveAt(at + 1);
        }
        if (at > 0 && shelf.Free[at - 1].X + shelf.Free[at - 1].Width == x)
        {
            shelf.Free[at - 1] = (shelf.Free[at - 1].X, shelf.Free[at - 1].Width + shelf.Free[at].Width);
            shelf.Free.RemoveAt(at);
        }
        Count--;
        // empty rows at the end make room for rows of another height
        while (_shelves.Count > 0 && _shelves[^1].Free is [var only] && only.Width == width) _shelves.RemoveAt(_shelves.Count - 1);
    }
}

/// <summary>An overlay image as the board needs it.</summary>
internal interface ITextImage : IDisposable
{
    /// <summary>Hands the pixels over (RGBA); false: refused, try again later. Any thread.</summary>
    bool Set(byte[] rgba);
    /// <summary>The last pixels handed over are on the graphics card.</summary>
    bool Shown { get; }
    /// <summary>It will never work (no overlay, no room).</summary>
    bool Failed { get; }
    long Bytes { get; }
}

/// <summary>One sheet: its pixels, and which of them the graphics card has.</summary>
internal sealed class TextSheet(ITextImage image, int width, int height)
{
    /// <summary>The usual sheet; a larger picture gets one of its own, up to <see cref="Largest"/> a side.</summary>
    internal const int UsualWidth = 1024, UsualHeight = 512, Largest = 4096;
    internal readonly ITextImage Image = image;
    internal readonly int Width = width, Height = height;
    internal readonly SheetRows Rows = new(width, height);
    private readonly byte[] _pixels = new byte[width * height * 4];
    private int _version, _sending, _sent, _shown;
    private bool _busy, _refused;
    internal long EmptySince = -1;

    /// <summary>Takes a picture in (RGBA); the clear edge around it gets the colours at its border.</summary>
    internal int Put(SheetRect at, byte[] picture)
    {
        lock (_pixels)
        {
            const int edge = SheetRows.Clear;
            var from = MemoryMarshal.Cast<byte, uint>(picture.AsSpan());
            var to = MemoryMarshal.Cast<byte, uint>(_pixels.AsSpan());
            var clear = MemoryMarshal.Read<uint>([255, 255, 255, 0]);
            for (var y = -edge; y < at.Height + edge; y++)
            {
                var line = from.Slice(Math.Clamp(y, 0, at.Height - 1) * at.Width, at.Width);
                var row = to.Slice((at.Y + y) * Width + at.X - edge, at.Width + 2 * edge);
                row[..edge].Fill(line[0] & clear);
                row[^edge..].Fill(line[^1] & clear);
                var middle = row.Slice(edge, at.Width);
                line.CopyTo(middle);
                if (y < 0 || y >= at.Height)
                    foreach (ref var p in middle) p &= clear;
            }
            return ++_version;
        }
    }

    internal void Free(SheetRect at)
    {
        lock (_pixels)
            for (var y = at.Y - SheetRows.Clear; y < at.Y + at.Height + SheetRows.Clear; y++)
                _pixels.AsSpan((y * Width + at.X - SheetRows.Clear) * 4, (at.Width + 2 * SheetRows.Clear) * 4).Clear();
        Rows.Give(at);
    }

    internal bool Has(int version) => _shown >= version;

    /// <summary>One look: takes note of what arrived, and hands over what changed since, on a worker.</summary>
    internal void Step(Action<Action> run)
    {
        lock (_pixels)
        {
            if (_busy) return;
            if (_refused) (_refused, _sent) = (false, _shown);
            else if (_sent > _shown && Image.Shown) _shown = _sent;
            if (_sent > _shown || _version == _sent) return;  // on its way, or nothing new
            _busy = true;
            _sending = _version;
        }
        run(Send);
    }

    private void Send()
    {
        byte[] copy;
        lock (_pixels) copy = (byte[])_pixels.Clone();
        var taken = false;
        try { taken = Image.Set(copy); }
        catch (ObjectDisposedException) { /* the sheet went meanwhile */ }
        finally
        {
            lock (_pixels)
            {
                _busy = false;
                _sent = _sending;
                _refused = !taken;
            }
        }
    }
}
