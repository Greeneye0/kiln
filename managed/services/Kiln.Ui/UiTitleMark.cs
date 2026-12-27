// SPDX-License-Identifier: MIT
// The picture at the start of a framed window's title row (GitHub issue 256, since 0.2.0-dev.32.37): kiln.ui.chrome's
// KilnUiChromeWindow.mark (kiln_ui_chrome.h v1; window_skin.cpp draws it, 0: Kiln's own mark). A mod's window shows the
// mod's own icon there by default; a window can show any image, or Kiln's mark again.
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>
/// The picture at the start of the title row of a window or screen in the game's look (<see cref="UiWindowOptions.TitleMark"/>,
/// <see cref="UiScreenOptions.TitleMark"/>): <see cref="OwnerIcon"/> (the default: your mod's own icon, or Kiln's mark when
/// the mod has none), <see cref="KilnMark"/> (Kiln's mark), or any image (<see cref="Of(UiImage)"/>, <see cref="Of(ModIcon)"/>;
/// a <see cref="UiImage"/> converts on its own). It shows only where the window wears the game look's frame with a title row;
/// a window drawn in a theme of its own, Kiln's ember look or the classic look has no mark. Since 0.2.0-dev.32.37.
/// </summary>
/// <example><code>
/// var win = Ui.Window("Weather", Draw, new UiWindowOptions { TitleMark = UiTitleMark.KilnMark });    // Kiln's mark
/// var log = Ui.Window("Log", DrawLog, new UiWindowOptions { TitleMark = Ui.LoadImage("log-mark.png") }); // a picture of yours
/// </code></example>
[Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public sealed class UiTitleMark
{
    private enum Kind { OwnerIcon, Kiln, Image, Icon }

    private readonly Kind _kind;
    private readonly UiImage? _image;
    private readonly ModIcon? _icon;

    private UiTitleMark(Kind kind, UiImage? image = null, ModIcon? icon = null)
    {
        _kind = kind;
        _image = image;
        _icon = icon;
    }

    /// <summary>The default: the window's mod's own icon (its manifest's <c>icon</c>, else <see cref="ModIcons.Convention"/> in
    /// its folder; <see cref="ModIcons.Of"/>) when the mod has one Kiln can read and draw; else Kiln's mark, as for Kiln's own
    /// windows. The engine's default emblem never shows here: a mod without an icon keeps Kiln's mark. The icon is read off
    /// the render thread once per loaded mod, when its first window or screen is made (Kiln's mark shows until it is read; a
    /// hot reload reads it again). It applies without a rebuild: a mod already built for mod API 0.2.35 or later that ships
    /// an icon shows it from 0.2.0-dev.32.37 on.</summary>
    public static UiTitleMark OwnerIcon { get; } = new(Kind.OwnerIcon);

    /// <summary>Kiln's own mark, the title row's picture before 0.2.0-dev.32.37: what a mod that has an icon sets to keep it.</summary>
    public static UiTitleMark KilnMark { get; } = new(Kind.Kiln);

    /// <summary>Any image of yours (<see cref="Ui.LoadImage(string)"/>, <see cref="Ui.ItemImage"/>, <see cref="UiGameArt.Image"/>,
    /// another mod's <see cref="ModIcons.Image"/>), fitted into the mark's square. Kiln keeps a reference, it does not own it:
    /// the mark shows while the image lives, and the title row falls back to Kiln's mark once it is disposed (yours) or freed
    /// with its mod. Null: <see cref="KilnMark"/>.</summary>
    public static UiTitleMark Of(UiImage? image) => image is null ? KilnMark : new(Kind.Image, image);

    /// <summary>A mod's picture (<see cref="ModIcons.Of"/>, <see cref="ModIcons.For"/>, <see cref="ModIcons.Default"/>), its image
    /// looked up each frame as <see cref="ModIcons.Image"/> asks: prefer it to <c>Of(ModIcons.Image(icon))</c>, whose image Kiln
    /// may let go when it holds many pictures. A picture the overlay cannot decode shows its engine's emblem.</summary>
    public static UiTitleMark Of(ModIcon icon)
    {
        ArgumentNullException.ThrowIfNull(icon);
        return new(Kind.Icon, icon: icon);
    }

    /// <summary><see cref="Of(UiImage)"/>: <c>TitleMark = Ui.LoadImage("mark.png")</c>; a null image is Kiln's mark.</summary>
    public static implicit operator UiTitleMark(UiImage? image) => Of(image);

    /// <summary>The image this mark draws when it is one (<see cref="Of(UiImage)"/>); null for <see cref="OwnerIcon"/>,
    /// <see cref="KilnMark"/> and <see cref="Of(ModIcon)"/>.</summary>
    public UiImage? Image => _image;

    /// <summary>The mod picture this mark draws when it is one (<see cref="Of(ModIcon)"/>), else null.</summary>
    public ModIcon? Icon => _icon;

    /// <summary>True for <see cref="OwnerIcon"/>.</summary>
    public bool IsOwnerIcon => _kind == Kind.OwnerIcon;

    /// <summary>True for <see cref="KilnMark"/>.</summary>
    public bool IsKilnMark => _kind == Kind.Kiln;

    /// <summary>Readable text: "the mod's icon", "Kiln's mark", "an image", or the picture's (<see cref="ModIcon.ToString"/>).</summary>
    public override string ToString() => _kind switch
    {
        Kind.OwnerIcon => "the mod's icon",
        Kind.Kiln => "Kiln's mark",
        Kind.Image => "an image",
        _ => _icon!.ToString(),
    };

    /// <summary>The kiln.ui image handle for KilnUiChromeWindow.mark this frame (render thread): 0 is Kiln's mark. Never reads
    /// a file: the owner's icon is read on the thread pool (<see cref="ReadOwnerIcon"/>), Kiln's mark shows until it is read.
    /// A disposed or freed image has handle 0 (UiImage.Free), so its mark is Kiln's; a handle freed after this read is
    /// harmless, kiln.ui looks every handle up and draws nothing for one it no longer holds.</summary>
    internal ulong Handle(ModContext? owner) => _kind switch
    {
        Kind.Kiln => 0,
        Kind.Image => ImageHandle(_image!),
        Kind.Icon => ModIcons.Texture(_icon!)?.Handle ?? 0,
        _ => OwnerIconNow(owner) is { } own ? ModIcons.OwnTexture(own)?.Handle ?? 0 : 0,
    };

    /// <summary>The item icons' size bucket the mark asks for: the mark is 26 UI units a side, so 64 px stays sharp up to a
    /// UI scale of about 2.5 (an item image's own size, <see cref="UiImage.Width"/>).</summary>
    internal const float ItemPixels = 64;

    // An item's image (Ui.ItemImage) has no handle of its own: its icon comes from Kiln's item icon cache, as UiDraw.Image
    // asks it (the placeholder while it loads).
    private static ulong ImageHandle(UiImage image) =>
        image.Item is { } item ? ItemIcons.Handle(item, ItemPixels, out _, out _) : image.Handle;

    // A mod's own icon, read once per loaded mod (a hot reload is a new ModContext, so a changed icon is read again); shared
    // by all its windows and screens, and let go with the ModContext.
    private static readonly ConditionalWeakTable<ModContext, Task<ModIcon?>> OwnerIcons = new();

    /// <summary>Starts reading <paramref name="owner"/>'s own icon off the render thread (once per loaded mod; any thread):
    /// UiWindow and UiScreen start it when they are made, so the icon is ready by their first frame. The result is null for
    /// a mod without an icon Kiln can read (the engine's emblem never shows in the title row).</summary>
    internal static Task<ModIcon?> ReadOwnerIcon(ModContext owner) =>
        OwnerIcons.GetValue(owner, static o => Task.Run(() => ReadOwnIcon(o)));

    /// <summary>Whether <paramref name="owner"/>'s icon read has started (tests).</summary>
    internal static bool OwnerIconStarted(ModContext owner) => OwnerIcons.TryGetValue(owner, out _);

    /// <summary>The owner's icon when it has been read; null for Kiln's windows, a mod without one, or while it is read.</summary>
    internal static ModIcon? OwnerIconNow(ModContext? owner)
    {
        if (owner is null) return null;
        var read = ReadOwnerIcon(owner);
        return read.IsCompletedSuccessfully ? read.Result : null;
    }

    private static ModIcon? ReadOwnIcon(ModContext owner)
    {
        try
        {
            var icon = ModIcons.For("kiln", owner.Info.Directory);
            return icon.IsDefault ? null : icon;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;  // an unreadable folder: Kiln's mark
        }
    }
}
