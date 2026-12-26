// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

public sealed unsafe partial class NativeUiDraw
{
    // A path consists only of names of embedded fields. Never ask an older v1 provider for the appended reader.
    private bool ReadBundle(uint kind, string path, out NativeUiNative.BundleValue value)
    {
        Guard();
        value = default;
        if (_table->Header.Size < 296 || _table->ReadBundle == null || string.IsNullOrEmpty(path) ||
            path.Length > 160 || path[0] == '.' || path[^1] == '.' || path.Contains("..", StringComparison.Ordinal)) return false;
        foreach (var ch in path)
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('_' or '.')) return false;
        Span<byte> bytes = stackalloc byte[path.Length];
        Encoding.ASCII.GetBytes(path, bytes);
        NativeUiNative.BundleValue result = default;
        fixed (byte* p = bytes)
        {
            var rc = _table->ReadBundle(kind, new NativeStr { Ptr = p, Len = (nuint)bytes.Length }, &result);
            if (rc == NativeUiNative.ErrUnavailable) return false;
            CheckNative(rc, nameof(ReadBundle));
        }
        value = result;
        return true;
    }

    private static Color Unpack(uint c) => new((byte)c, (byte)(c >> 8), (byte)(c >> 16), (byte)(c >> 24));

    /// <summary>Reads a game text style such as <c>namedStyles.defaultStyleOutline</c> from this frame's
    /// UI bundle. Use the result in Text or in a recorded list. False if missing. Since 1.0.</summary>
    [ClientMainThread]
    public bool TryStyle(string path, out NativeUiTextStyle style)
    {
        style = default;
        if (!ReadBundle(1, path, out var v) || v.Style == 0) return false;
        style = new NativeUiTextStyle { BundleStyle = v.Style, Color = Unpack(v.Rgba) };
        return true;
    }

    /// <summary>Reads a UI colour such as <c>menu.fancyBox.frameColor</c>. False if missing. Since 1.0.</summary>
    [ClientMainThread]
    public bool TryColor(string path, out Color color)
    {
        var ok = ReadBundle(2, path, out var v);
        color = Unpack(v.Rgba);
        return ok;
    }

    /// <summary>Reads a floating-point UI measurement such as <c>menu.fancyBox.frame.border.left</c>
    /// or <c>fontSizes.small</c>. False if missing. Since 1.0.</summary>
    [ClientMainThread]
    public bool TryMetric(string path, out float units)
    {
        var ok = ReadBundle(3, path, out var v);
        units = v.X;
        return ok;
    }

    /// <summary>Reads two dimensions in game UI units, for example <c>preGame.playSelectTopRowTileSize</c>.
    /// False if missing. Since 1.0.</summary>
    [ClientMainThread]
    public bool TrySize(string path, out Vector2 size)
    {
        var ok = ReadBundle(4, path, out var v);
        size = new Vector2(v.X, v.Y);
        return ok;
    }

    /// <summary>Copies a game image reference such as <c>primitives.separatorLineHorizontal.image</c>.
    /// False if missing or empty. Since 1.0.</summary>
    [ClientMainThread]
    public bool TryImage(string path, out NativeUiImageRef image)
    {
        image = default;
        if (!ReadBundle(5, path, out var v)) return false;
        image = new NativeUiImageRef(MemoryMarshal.CreateReadOnlySpan(ref v.Image.B0, 16));
        return !image.IsEmpty;
    }
}
