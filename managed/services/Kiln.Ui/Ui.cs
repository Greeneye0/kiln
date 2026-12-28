// SPDX-License-Identifier: MIT
// Kiln.Ui: the in-game overlay for client mods (Forge: Screens, GUI overlays / HUD, toasts). Native side: kiln.ui
// (Dear ImGui on the game's Vulkan presents). Usage: docs/kiln/ui.md.
using System.Text;

// Color moved to Kiln.Api in 0.2.0-dev.32.37 (VfxCarried.Tint and other services take it without the Ui service); mods built
// against the older Kiln.Ui still find it through this forward.
[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(Kiln.Color))]

namespace Kiln;

/// <summary>
/// Immediate-mode drawing inside a Kiln window or a frame handler (a small wrapper over Dear ImGui). Only valid
/// during the callback it was passed to.
/// </summary>
/// <remarks>Runs on the game's render thread, once per frame while visible. Keep it quick, read game state through
/// snapshots the mod keeps, and hop to the game's threads to act (<c>Client.Post</c> for the client world,
/// <c>Context.Scheduler.Post</c> for the server world).</remarks>
[ClientOnly]
[RenderThread]
public sealed unsafe partial class UiDraw
{
    internal UiDraw() { }

    internal UiNative.Frame Frame;

    private static UiNative.Table* T => UiNative.T;

    /// <summary>Screen size in pixels.</summary>
    public float Width => Frame.Width;
    /// <summary>Screen height in pixels (<see cref="Width"/> is the width).</summary>
    public float Height => Frame.Height;

    /// <summary>UI scale: pixels per unit of the look in effect here; multiply your own pixel sizes by it. Inside a window in
    /// the game's look it follows the game's own UI scale (since 0.2.0-dev.32.2, unless the player turned "Match the game's
    /// UI scale" off), elsewhere the display's DPI; the player's Kiln size applies to both. Inside a window with a
    /// <see cref="UiWindowOptions.ContentScale"/> it is multiplied by it (since 0.2.0-dev.33.2).</summary>
    public float Scale => UiWindowChrome.ScaleHere(Frame.DpiScale) * UiWindowChrome.ContentScale;

    /// <summary>Seconds since the previous overlay frame.</summary>
    public float DeltaSeconds => Frame.DeltaSeconds;

    /// <summary>The Kiln menu is open (input belongs to Kiln).</summary>
    public bool MenuOpen => Frame.MenuOpen != 0;

    /// <summary>Kiln captures mouse and keyboard right now.</summary>
    public bool Capturing => Frame.Capturing != 0;

    /// <summary>Overlay frames since start.</summary>
    public ulong FrameNumber => Frame.Number;

    /// <summary>A line of text.</summary>
    public void Text(string text) => T->Text(Utf8.Of(text));
    /// <summary>A line of text in <paramref name="color"/>.</summary>
    public void Text(Color color, string text) => T->TextColored(color.Rgba, Utf8.Of(text));
    /// <summary>Text that wraps at the right edge of the window.</summary>
    public void TextWrapped(string text) => T->TextWrapped(Utf8.Of(text));
    /// <summary>A line of text in the look's disabled (greyed) colour.</summary>
    public void TextDisabled(string text) => T->TextDisabled(Utf8.Of(text));
    /// <summary>A button; true on the frame it is clicked. Width and height in pixels; 0 fits the label.</summary>
    public bool Button(string label, float width = 0, float height = 0) => T->Button(Utf8.Of(label), width, height) != 0;
    /// <summary>A small button (no frame padding, fits a line of text); true on the frame it is clicked.</summary>
    public bool SmallButton(string label) => T->SmallButton(Utf8.Of(label)) != 0;

    /// <summary>A check box; true on the frame <paramref name="value"/> was toggled.</summary>
    public bool Checkbox(string label, ref bool value)
    {
        byte v = value ? (byte)1 : (byte)0;
        var changed = T->Checkbox(Utf8.Of(label), &v) != 0;
        value = v != 0;
        return changed;
    }

    /// <summary>A slider for a float between <paramref name="min"/> and <paramref name="max"/>; true on the frame <paramref name="value"/> changed.</summary>
    public bool Slider(string label, ref float value, float min, float max)
    {
        var v = value;
        var changed = T->SliderFloat(Utf8.Of(label), &v, min, max) != 0;
        value = v;
        return changed;
    }

    /// <summary>A slider for an integer between <paramref name="min"/> and <paramref name="max"/>; true on the frame <paramref name="value"/> changed.</summary>
    public bool Slider(string label, ref int value, int min, int max)
    {
        var v = value;
        var changed = T->SliderInt(Utf8.Of(label), &v, min, max) != 0;
        value = v;
        return changed;
    }

    [ThreadStatic] private static byte[]? _textBuf;

    private const uint InputReadOnly = ImGuiFlags.InputReadOnly;  // the ImGui kiln.ui is built with (ImGuiFlags.cs)

    /// <summary>Copies <paramref name="value"/> as UTF-8 into <paramref name="buf"/> (at most <paramref name="maxBytes"/>
    /// bytes, then a NUL). False when ImGui could not show all of it (too long, or a NUL inside): the field then shows
    /// what fits, cut at a character, and must not write it back.</summary>
    private static bool Fill(string value, byte[] buf, int maxBytes)
    {
        var whole = Encoding.UTF8.GetByteCount(value) <= maxBytes;
        int n;
        if (whole) n = Encoding.UTF8.GetBytes(value, buf);
        else Encoding.UTF8.GetEncoder().Convert(value, buf.AsSpan(0, maxBytes), true, out _, out n, out _);
        buf[n] = 0;
        return whole && !value.Contains('\0');
    }

    /// <summary>A text field of <paramref name="maxBytes"/> can edit <paramref name="value"/> whole (its UTF-8 fits and it
    /// holds no NUL, where ImGui would end it); otherwise it shows it cut and read-only.</summary>
    internal static bool Editable(string value, int maxBytes) => Encoding.UTF8.GetByteCount(value) <= maxBytes && !value.Contains('\0');

    /// <summary>A one-line text field editing <paramref name="value"/> (at most <paramref name="maxBytes"/> UTF-8 bytes).
    /// Returns true when the text changed. A value that does not fit (or holds a NUL) is shown cut and read-only, and
    /// <paramref name="value"/> stays as it is.</summary>
    public bool InputText(string label, ref string value, int maxBytes = 256) => InputTextWith(label, ref value, maxBytes, 0);

    /// <summary><see cref="InputText"/> with ImGui's own flags (<see cref="ImGuiFlags"/>).</summary>
    internal bool InputTextWith(string label, ref string value, int maxBytes, uint flags)
    {
        maxBytes = Math.Clamp(maxBytes, 2, 1 << 16);
        if (_textBuf == null || _textBuf.Length < maxBytes + 1) _textBuf = GC.AllocateArray<byte>(maxBytes + 1, pinned: true);
        var whole = Fill(value, _textBuf, maxBytes);
        bool changed;
        fixed (byte* p = _textBuf) changed = T->InputText(Utf8.Of(label), p, (nuint)(maxBytes + 1), whole ? flags : flags | InputReadOnly) != 0;
        if (!changed || !whole) return false;
        var len = Array.IndexOf(_textBuf, (byte)0, 0, maxBytes + 1);
        value = Encoding.UTF8.GetString(_textBuf, 0, len < 0 ? maxBytes : len);
        return true;
    }

    /// <summary>A header that folds what follows it; true while it is open. <paramref name="defaultOpen"/>: starts open.</summary>
    public bool CollapsingHeader(string label, bool defaultOpen = false) => T->CollapsingHeader(Utf8.Of(label), defaultOpen ? ImGuiFlags.TreeDefaultOpen : 0) != 0;

    /// <summary>A tree node; call <see cref="TreePop"/> when it returns true.</summary>
    public bool TreeNode(string label) => T->TreeNode(Utf8.Of(label)) != 0;
    /// <summary>Ends a <see cref="TreeNode"/> that returned true.</summary>
    public void TreePop() => T->TreePop();
    /// <summary>A selectable row that fills the line's width; true on the frame it is clicked.</summary>
    public bool Selectable(string label, bool selected = false) => T->Selectable(Utf8.Of(label), selected ? (byte)1 : (byte)0) != 0;
    /// <summary>A horizontal line.</summary>
    public void Separator() => T->Separator();
    /// <summary>A horizontal line with <paramref name="text"/> in it.</summary>
    public void Separator(string text) => T->SeparatorText(Utf8.Of(text));
    /// <summary>Puts the next widget on the same line. <paramref name="offset"/> is the x position from the window's left edge (0 = right after the last widget); <paramref name="spacing"/> the gap in pixels (negative = the look's default).</summary>
    public void SameLine(float offset = 0, float spacing = -1) => T->SameLine(offset, spacing);
    /// <summary>A small vertical gap.</summary>
    public void Spacing() => T->Spacing();

    /// <summary>Scopes widget ids (needed when the same label appears twice).</summary>
    public IdScope Id(string id)
    {
        T->PushId(Utf8.Of(id));
        return new IdScope();
    }

    /// <summary>The scope <see cref="Id(string)"/> returns; dispose it to leave the id scope.</summary>
    public readonly struct IdScope : IDisposable
    {
        /// <summary>Ends the id scope.</summary>
        public void Dispose() => UiNative.T->PopId();
    }

    /// <summary>A progress bar for <paramref name="fraction"/> (0 to 1, clamped) with optional text over it. Width in pixels, negative = the rest of the line; height 0 = one line.</summary>
    public void Progress(float fraction, string? overlay = null, float width = -1, float height = 0) =>
        T->ProgressBar(Math.Clamp(fraction, 0, 1), width, height, Utf8.Of(overlay ?? ""));

    /// <summary>A table; returns false when hidden (then skip the rows). Pair with <see cref="EndTable"/> only when true. Every column
    /// stretches by the same share and the header row is ImGui's; for widths, resizing and header alignment per column see
    /// <see cref="BeginTableWith(string, UiTableColumn[])"/> (since 0.2.0-dev.33.2).</summary>
    public bool BeginTable(string id, params string[] columns)
    {
        if (columns.Length == 0) return false;
        // resizable columns, row backgrounds, lines between rows (as since the table came)
        if (T->BeginTable(Utf8.Of(id), columns.Length, ImGuiFlags.TableResizable | ImGuiFlags.TableRowBg | ImGuiFlags.TableBordersInnerH) == 0) return false;
        foreach (var c in columns) T->TableSetupColumn(Utf8.Of(c), 0, 0);
        T->TableHeadersRow();
        return true;
    }

    /// <summary>Starts a row and fills its cells with <paramref name="cells"/> as text.</summary>
    public void Row(params string[] cells)
    {
        T->TableNextRow();
        foreach (var c in cells)
        {
            T->TableNextColumn();
            T->Text(Utf8.Of(c));
        }
    }

    /// <summary>Starts a new table row (after <see cref="BeginTable(string, string[])"/> or
    /// <see cref="BeginTableWith(string, UiTableOptions, UiTableColumn[])"/>).</summary>
    public void NextRow() => T->TableNextRow();
    /// <summary>Moves to the next cell of the row; false when that column is not visible.</summary>
    public bool NextColumn() => T->TableNextColumn() != 0;
    /// <summary>Ends a table that <see cref="BeginTable(string, string[])"/> or
    /// <see cref="BeginTableWith(string, UiTableOptions, UiTableColumn[])"/> returned true for.</summary>
    public void EndTable() => T->EndTable();

    /// <summary>Starts a tab bar; true when it is shown (then add tabs with <see cref="BeginTab"/> and end it with <see cref="EndTabBar"/>).</summary>
    public bool BeginTabBar(string id) => T->BeginTabBar(Utf8.Of(id)) != 0;
    /// <summary>A tab of the tab bar; true while it is the selected one (then draw its contents and call <see cref="EndTab"/>).</summary>
    public bool BeginTab(string label) => T->BeginTabItem(Utf8.Of(label)) != 0;
    /// <summary>Ends a tab that <see cref="BeginTab"/> returned true for.</summary>
    public void EndTab() => T->EndTabItem();
    /// <summary>Ends a tab bar that <see cref="BeginTabBar"/> returned true for.</summary>
    public void EndTabBar() => T->EndTabBar();

    /// <summary>A scrolling region (call <see cref="EndChild"/> always).</summary>
    public bool BeginChild(string id, float width = 0, float height = 0) => T->BeginChild(Utf8.Of(id), width, height, 0) != 0;
    /// <summary>Ends a child region begun with <c>BeginChild</c>; call it whether or not the region was shown.</summary>
    public void EndChild() => T->EndChild();

    /// <summary>Shows <paramref name="text"/> as a tooltip while the previous widget is hovered.</summary>
    public void Tooltip(string text)
    {
        if (T->IsItemHovered() != 0) T->SetTooltip(Utf8.Of(text));
    }

    /// <summary>The mouse is over the widget drawn last.</summary>
    public bool ItemHovered => T->IsItemHovered() != 0;

    /// <summary>True on the frame <paramref name="button"/> went down over the widget drawn last: <c>if (ui.Button("Item"))</c>
    /// answers a left click, <c>if (ui.ItemClicked(UiMouseButton.Right))</c> right after it a right click. Costs nothing
    /// unless called. False when this kiln.ui has no such query (an older Kiln).</summary>
    public bool ItemClicked(UiMouseButton button = UiMouseButton.Left)
    {
        var t = UiNative.T2;
        return t != null && t->IsItemClicked((uint)button) != 0;
    }

    // ---- free drawing on top of everything (pixels) ----
    /// <summary>Text at (<paramref name="x"/>, <paramref name="y"/>) screen pixels, over everything. <paramref name="size"/> 0 = the current font size; the colour defaults to white.</summary>
    public void DrawText(float x, float y, string text, Color? color = null, float size = 0) =>
        T->DrawText(x, y, (color ?? Color.White).Rgba, size, Utf8.Of(text));

    /// <summary>A rectangle between two corners in screen pixels, over everything: filled, or only its outline. <paramref name="rounding"/> rounds the corners.</summary>
    public void DrawRect(float x0, float y0, float x1, float y1, Color color, float rounding = 0, bool filled = true) =>
        T->DrawRect(x0, y0, x1, y1, color.Rgba, rounding, filled ? 1 : 0);

    /// <summary>The size in pixels of <paramref name="text"/> at <paramref name="size"/> (0 = the current font size).</summary>
    public (float Width, float Height) MeasureText(string text, float size = 0)
    {
        float w, h;
        T->TextSize(Utf8.Of(text), size, &w, &h);
        return (w, h);
    }

    // ---- images, more widgets, looks ----

    /// <summary>Draws a character preview through its kiln.ui image, or nothing before a frame exists. 0 dimensions
    /// select its requested size scaled by Scale, like <see cref="Image(UiImage, float, float)"/>. Since 0.2.0-dev.32.2.</summary>
    public void CharacterPreview(UiCharacterPreview preview, float width = 0, float height = 0)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (!UiNative.HasGameUi) return;
        var handle = preview.ImageHandle;
        if (handle == 0) return;
        T->Image(handle, width > 0 ? width : preview.Width * Scale, height > 0 ? height : preview.Height * Scale);
    }

    /// <summary>Draws an image (<see cref="Ui.LoadImage(byte[])"/>, or an item's icon from <see cref="Ui.ItemImage"/>); 0 = its
    /// own size (scaled by <see cref="Scale"/>).</summary>
    public void Image(UiImage image, float width = 0, float height = 0)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!UiNative.HasGameUi) return;
        float w = width > 0 ? width : image.Width * Scale, h = height > 0 ? height : image.Height * Scale;
        if (image.Item is { } item)
        {
            ItemIconBox(item, w, h);
            return;
        }
        if (image.Handle == 0) return;
        T->Image(image.Handle, w, h);
    }

    /// <summary>
    /// Draws only an image's art (since 0.2.0-dev.29.16), otherwise like <see cref="Image(UiImage, float, float)"/>: the
    /// transparent margin around it is left out and the art is fitted inside
    /// <paramref name="width"/> x <paramref name="height"/>, keeping its aspect ratio, centred. The whole box is still taken.
    /// For the game's item icons (<see cref="Ui.ItemImage"/>), whose art sits small in the middle of a wide margin.
    /// </summary>
    public void ImageTrimmed(UiImage image, float width, float height)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!UiNative.HasGameUi) return;
        float w = width > 0 ? width : image.Width * Scale, h = height > 0 ? height : image.Height * Scale;
        if (image.Item is { } item)
        {
            ItemIconBox(item, w, h, trim: true);
            return;
        }
        if (image.Handle == 0) return;
        if (!UiNative.DrawImageEx(null, image.Handle, UiNative.ImageDrawTrim | UiNative.ImageDrawFit, w, h, 0, 0, 0, 0, out _))
            T->Image(image.Handle, w, h);
    }

    /// <summary>
    /// Draws part of an image (since 0.2.0-dev.29.16): the rectangle (<paramref name="u0"/>, <paramref name="v0"/>) to
    /// (<paramref name="u1"/>, <paramref name="v1"/>) in texture coordinates (0..1 across the image; u1 &lt; u0 flips it)
    /// stretched over <paramref name="width"/> x <paramref name="height"/> (0 = that part's own size, scaled by
    /// <see cref="Scale"/>). A sprite sheet's cell, a crop of a picture.
    /// </summary>
    public void ImagePart(UiImage image, float width, float height, float u0, float v0, float u1, float v1)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!UiNative.HasGameUi) return;
        if (u0 == 0 && v0 == 0 && u1 == 0 && v1 == 0) (u1, v1) = (1, 1);  // as kiln.ui reads it: the whole image
        float du = Math.Abs(u1 - u0), dv = Math.Abs(v1 - v0);
        float w = width > 0 ? width : du * image.Width * Scale, h = height > 0 ? height : dv * image.Height * Scale;
        if (image.Item is not null && !IconOnScreen(w, h))
        {
            T->Dummy(w, h);  // scrolled out of its window: neither loaded nor drawn
            return;
        }
        // an item's icon: the level whose part drawn has about as many pixels as the box
        var handle = image.Item is { } item ? ItemIcons.Handle(item, Math.Max(w, h) / Math.Max(Math.Max(du, dv), 1f / 256), out _, out _) : image.Handle;
        if (handle == 0)
        {
            T->Dummy(w, h);
            return;
        }
        if (!UiNative.DrawImageEx(null, handle, 0, w, h, u0, v0, u1, v1, out _))
            T->Image(handle, w, h);  // a kiln.ui without image_ex: the whole image
    }

    /// <summary>An image as a button; true when clicked. An item's icon (<see cref="Ui.ItemImage"/>) is a button while it
    /// loads too (on its placeholder). Scrolled out of its window, an item's icon is not read and the button keeps the place
    /// it takes when shown (the image's box plus the frame padding; since 0.2.0-dev.31).</summary>
    public bool ImageButton(string id, UiImage image, float width = 0, float height = 0)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!UiNative.HasGameUi) return false;
        float w = width > 0 ? width : image.Width * Scale, h = height > 0 ? height : image.Height * Scale;
        if (image.Item is not null && !IconOnScreen(w, h)) return ClippedIconButton(id, w, h, trim: false);
        var handle = image.Item is { } item ? ItemIcons.Handle(item, Math.Max(w, h), out _, out _) : image.Handle;
        if (handle == 0)
        {
            if (image.Item is not null) return Button(id + "##icon", w, h);  // no overlay image at all: a plain button of the size
            return false;
        }
        return T->ImageButton(Utf8.Of(id), handle, w, h) != 0;
    }

    /// <summary>An image as a button, like <see cref="ImageButton(string, UiImage, float, float)"/>, showing only its art,
    /// fitted inside the image's box (see <see cref="ImageTrimmed"/>; since 0.2.0-dev.29.16).</summary>
    public bool ImageButtonTrimmed(string id, UiImage image, float width, float height)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!UiNative.HasGameUi) return false;
        float w = width > 0 ? width : image.Width * Scale, h = height > 0 ? height : image.Height * Scale;
        if (image.Item is not null && !IconOnScreen(w, h)) return ClippedIconButton(id, w, h, trim: true);
        var handle = image.Item is { } item ? ItemIcons.Handle(item, ItemIcons.TrimmedPixels(item, Math.Max(w, h)), out _, out _) : image.Handle;
        if (handle == 0)
        {
            if (image.Item is not null) return Button(id + "##icon", w, h);
            return false;
        }
        if (UiNative.DrawImageEx(id, handle, UiNative.ImageDrawTrim | UiNative.ImageDrawFit, w, h, 0, 0, 0, 0, out var clicked))
            return clicked;
        return T->ImageButton(Utf8.Of(id), handle, w, h) != 0;
    }

    /// <summary>
    /// Draws the game's own icon of <paramref name="item"/> (since 0.2.0-dev.29.15), <paramref name="size"/> pixels square
    /// (0: 64 times <see cref="Scale"/>), as the inventory and crafting menus show it: a game item's, or a new item's of
    /// kiln.content (its PNG icon once the game shows it, its base item's before). Read from the game's resources at run time
    /// and cached; while it loads, and for an id that is no item, a neutral placeholder of the same size is drawn, so the
    /// layout never jumps. A picture that is not square keeps its shape inside the square.
    /// </summary>
    /// <remarks>Never throws for a bad or unknown id. On a dedicated server, or without the overlay, nothing is drawn. It
    /// draws this very item: for a slot's item, which the game may show as its building tool, use
    /// <see cref="ItemIconAsShown"/>.</remarks>
    public void ItemIcon(ItemId item, float size = 0)
    {
        var s = size > 0 ? size : 64 * Scale;
        ItemIconBox(item, s, s);
    }

    /// <summary>
    /// Draws the game's own icon of <paramref name="item"/> like <see cref="ItemIcon(ItemId, float)"/>, but only its art
    /// (since 0.2.0-dev.29.16): the game's icons sit small in the middle of a wide
    /// transparent margin, so at 32-40 pixels the art fills a fraction of the box. Trimmed, the art's own bounds (found once
    /// when the icon is loaded) fill <paramref name="size"/> pixels square, keeping their aspect ratio, centred; a sharper
    /// level of the icon is read for it. The box taken stays <paramref name="size"/> square.
    /// </summary>
    /// <example><c>ui.ItemIconTrimmed(item, 40 * ui.Scale);</c></example>
    public void ItemIconTrimmed(ItemId item, float size)
    {
        var s = size > 0 ? size : 64 * Scale;
        ItemIconBox(item, s, s, trim: true);
    }

    /// <summary>
    /// Draws the icon the game shows for <paramref name="item"/> (since 0.2.0-dev.32.1): <see cref="ItemIcon(ItemId, float)"/>
    /// of <see cref="Items.ShownAs"/>. For an item as a slot holds it: a building tool's slot holds the shape or brush last
    /// picked with it, and the game draws the tool there (the Construction Hammer, not "Single Terrain Block").
    /// </summary>
    /// <example><c>ui.ItemIconAsShown(slot.Item, 40 * ui.Scale);</c></example>
    public void ItemIconAsShown(ItemId item, float size = 0) => ItemIcon(Items.ShownAs(item), size);

    /// <summary>
    /// <see cref="ItemIconTrimmed(ItemId, float)"/> of the item the game shows for <paramref name="item"/>
    /// (<see cref="Items.ShownAs"/>; since 0.2.0-dev.32.1), as <see cref="ItemIconAsShown"/>.
    /// </summary>
    public void ItemIconTrimmedAsShown(ItemId item, float size) => ItemIconTrimmed(Items.ShownAs(item), size);

    /// <summary>
    /// An item icon's button scrolled out of its window (GitHub issue #138): its icon is neither read nor asked for, and the
    /// button takes exactly the place it takes when shown. The visible button is kiln.ui's image_button (or image_ex's trimmed
    /// button): ImGui's ImageButton, whose box is the image's plus the frame padding on each side, with no text baseline. A
    /// Dummy of the image's size (as before 0.2.0-dev.31) was smaller by the padding, so a grid's rows moved as they scrolled
    /// in. The same native call with the placeholder (already loaded, the picture a loading icon shows) reserves the very same
    /// rectangle under the style and DPI in use; ImGui clips it, so nothing is drawn. Without the placeholder (no overlay images
    /// at all) the visible button is the plain fallback button, and so is this one.
    /// </summary>
    private bool ClippedIconButton(string id, float w, float h, bool trim)
    {
        var placeholder = ItemIcons.Placeholder();
        if (placeholder == 0) return Button(id + "##icon", w, h);
        if (trim && UiNative.DrawImageEx(id, placeholder, UiNative.ImageDrawTrim | UiNative.ImageDrawFit, w, h, 0, 0, 0, 0, out var clicked))
            return clicked;
        return T->ImageButton(Utf8.Of(id), placeholder, w, h) != 0;
    }

    /// <summary>Whether a box of w x h at the cursor shows in the current window (an icon scrolled out of a list is neither
    /// loaded nor drawn). True when the layout calls are missing.</summary>
    private bool IconOnScreen(float w, float h)
    {
        var t3 = UiNative.T3;
        if (t3 == null) return true;
        UiNative.Cursor c = default;
        c.Size = (uint)sizeof(UiNative.Cursor);
        t3->GetCursor(&c);
        return ItemIcons.OnScreen(c.ScreenX, c.ScreenY, w, h, c.WindowX, c.WindowY, c.WindowWidth, c.WindowHeight);
    }

    private void ItemIconBox(ItemId item, float width, float height, bool trim = false)
    {
        if (!UiNative.HasGameUi) return;
        if (!IconOnScreen(width, height))
        {
            T->Dummy(width, height);  // scrolled out of its window: neither loaded nor drawn
            return;
        }
        var px = Math.Max(width, height);
        var handle = ItemIcons.Handle(item, trim ? ItemIcons.TrimmedPixels(item, px) : px, out var iw, out var ih);
        if (handle == 0)
        {
            T->Dummy(width, height);  // keeps the layout: no overlay image could be made
            return;
        }
        // trimmed: the art's opaque bounds fitted in the box (kiln.ui image_ex); the placeholder has no margin, so it fills it
        if (trim && UiNative.DrawImageEx(null, handle, UiNative.ImageDrawTrim | UiNative.ImageDrawFit, width, height, 0, 0, 0, 0, out _))
            return;
        var t3 = UiNative.T3;
        if (iw > 0 && ih > 0 && iw != ih && t3 != null)
        {
            // fit inside the box, centred, the box itself still taken
            var k = Math.Min(width / iw, height / ih);
            float fw = iw * k, fh = ih * k;
            UiNative.Cursor c = default;
            c.Size = (uint)sizeof(UiNative.Cursor);
            t3->GetCursor(&c);
            t3->SetCursorPos(c.X + (width - fw) / 2, c.Y + (height - fh) / 2);
            T->Image(handle, fw, fh);
            t3->SetCursorPos(c.X, c.Y);
            T->Dummy(width, height);
            return;
        }
        T->Image(handle, width, height);
    }

    /// <summary>A drop-down list; true when <paramref name="index"/> changed.</summary>
    public bool Combo(string label, ref int index, IReadOnlyList<string> items) =>
        items.Count > 0 && Combo(label, ref index, ComboItems(items), items.Count);

    /// <summary>Combo items as ImGui takes them (each ends with a NUL, the list with another): made once, drawn many times.</summary>
    internal static byte[] ComboItems(IReadOnlyList<string> items)
    {
        var sb = new StringBuilder();
        foreach (var i in items) sb.Append(i.Replace('\0', ' ')).Append('\0');
        sb.Append('\0');
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    internal bool Combo(string label, ref int index, byte[] items, int count)
    {
        if (!UiNative.HasGameUi || count == 0 || items.Length == 0) return false;
        var v = Math.Clamp(index, 0, count - 1);
        bool changed;
        fixed (byte* p = items) changed = T->Combo(Utf8.Of(label), &v, p) != 0;
        index = v;
        return changed;
    }

    [ThreadStatic] private static byte[]? _multiBuf;

    /// <summary>A multi-line text field (at most <paramref name="maxBytes"/> UTF-8 bytes). A value that does not fit (or
    /// holds a NUL) is shown cut, edits to it are ignored and <paramref name="value"/> stays as it is (this slot has no
    /// read-only mode).</summary>
    public bool InputMultiline(string label, ref string value, int maxBytes = 4096, float width = -1, float height = 0)
    {
        if (!UiNative.HasGameUi) return false;
        maxBytes = Math.Clamp(maxBytes, 2, 1 << 20);
        if (_multiBuf == null || _multiBuf.Length < maxBytes + 1) _multiBuf = GC.AllocateArray<byte>(maxBytes + 1, pinned: true);
        var whole = Fill(value, _multiBuf, maxBytes);
        bool changed;
        fixed (byte* p = _multiBuf) changed = T->InputMultiline(Utf8.Of(label), p, (nuint)(maxBytes + 1), width, height > 0 ? height : 120 * Scale) != 0;
        if (!changed || !whole) return false;
        var len = Array.IndexOf(_multiBuf, (byte)0, 0, maxBytes + 1);
        value = Encoding.UTF8.GetString(_multiBuf, 0, len < 0 ? maxBytes : len);
        return true;
    }

    /// <summary>Empty space.</summary>
    public void Space(float width, float height)
    {
        if (UiNative.HasGameUi) T->Dummy(width, height);
    }

    /// <summary>Switches the look (the player's, the game's, Kiln's) for the windows begun inside the scope:
    /// <c>using (ui.Look(UiStyle.Game)) { ... }</c>. For a mod's own theme: <see cref="Theme(UiTheme)"/>. A mod made for a mod
    /// API older than 0.2.35 gets the game's and the player's look as they were before 0.2.0-dev.32.2. A late call (no mod's
    /// code on the thread, from a mod that has unloaded) pushes no look (since 1.0).</summary>
    public LookScope Look(UiStyle style)
    {
        // a late call with no mod on the thread pushes nothing (not Kiln's look); a gone mod's own leftover draw code (a boot
        // author's window after its OnBoot) keeps its look for the scope, which changes nothing beyond it
        if (!ModContext.TryCaller("UiDraw.Look", out var owner, LateCallKind.StillReads) && owner is null) return default;
        return PushWindowLook(null, style, owner, ClassicHere) ? new LookScope(TopLook) : default;
    }

    /// <summary>Ends a <see cref="Look(UiStyle)"/> or <see cref="Theme(UiTheme)"/>. It pops only its own look, while it is the
    /// one on top: one Kiln already took off (a callback that ended without disposing it) is not popped again.</summary>
    public readonly struct LookScope : IDisposable
    {
        private readonly long _serial;

        internal LookScope(long serial) => _serial = serial;

        /// <summary>Ends the look, if it is still the one on top.</summary>
        public void Dispose()
        {
            if (_serial == 0) return;
            var ui = UiEngine.DrawContext;
            if (ui.TopLook == _serial) ui.PopStyleRaw();
        }
    }

    /// <summary>Position and size of the window being drawn, in pixels, also inside a child region: inside
    /// <c>UiKit.BeginBody</c>, <see cref="BeginChild"/> or a scrolling table it is the window around it, where
    /// <see cref="WindowRect"/> gives the region. A popup is its own window. (0, 0, 0, 0) without the game's UI; on a
    /// kiln-ui before 1.0 it is <see cref="WindowRect"/>. Since 1.0.</summary>
    public (float X, float Y, float Width, float Height) OuterWindowRect
    {
        get
        {
            if (!UiNative.HasGameUi) return (0, 0, 0, 0);
            var f = UiNative.OuterRectSlot;
            if (f == null) return WindowRect;
            float x = 0, y = 0, w = 0, h = 0;
            f(&x, &y, &w, &h);
            return (x, y, w, h);
        }
    }

    /// <summary>Position and size of the current window in pixels. Inside a child region (<c>UiKit.BeginBody</c>,
    /// <see cref="BeginChild"/>) it is the region's; <see cref="OuterWindowRect"/> is the window's.</summary>
    public (float X, float Y, float Width, float Height) WindowRect
    {
        get
        {
            if (!UiNative.HasGameUi) return (0, 0, 0, 0);
            float x = 0, y = 0, w = 0, h = 0;
            T->WindowRect(&x, &y, &w, &h);
            return (x, y, w, h);
        }
    }

    /// <summary>Closes the <see cref="UiScreen"/> being drawn (inside its draw callback).</summary>
    public void CloseScreen() => CurrentScreen?.Close();

    /// <summary>The <see cref="UiScreen"/> being drawn, if any.</summary>
    public UiScreen? CurrentScreen { get; internal set; }

    internal void PushStyleRaw(UiStyle style) => PushLookRaw(null, style);

    internal void PopStyleRaw()
    {
        if (LookDepth == 0) return;
        if (UiNative.HasGameUi) T->PopStyle();
        LookPopped();
    }

    internal void FocusNextWindow()
    {
        if (UiNative.HasGameUi) T->SetNextWindowFocus();
    }

    internal bool BeginWindowNoClose(string title, uint flags) => T->Begin(Utf8.Of(title), null, flags) != 0;

    // low-level window calls (used by UiWindow and the Kiln menu)
    internal bool BeginWindow(string title, ref bool open, uint flags)
    {
        byte o = open ? (byte)1 : (byte)0;
        var visible = T->Begin(Utf8.Of(title), &o, flags) != 0;
        open = o != 0;
        return visible;
    }

    internal void EndWindow() => T->End();
    internal void NextWindowPos(float x, float y, uint cond, float px = 0, float py = 0) => T->SetNextWindowPos(x, y, cond, px, py);
    internal void NextWindowSize(float w, float h, uint cond) => T->SetNextWindowSize(w, h, cond);
    internal void NextWindowAlpha(float a) => T->SetNextWindowBgAlpha(a);
}

/// <summary>Where HUD text sits.</summary>
public enum HudAnchor
{
    /// <summary>The top left corner.</summary>
    TopLeft,
    /// <summary>The middle of the top edge.</summary>
    TopCenter,
    /// <summary>The top right corner.</summary>
    TopRight,
    /// <summary>The middle of the left edge.</summary>
    MiddleLeft,
    /// <summary>The centre of the screen.</summary>
    Center,
    /// <summary>The middle of the right edge.</summary>
    MiddleRight,
    /// <summary>The bottom left corner.</summary>
    BottomLeft,
    /// <summary>The middle of the bottom edge.</summary>
    BottomCenter,
    /// <summary>The bottom right corner.</summary>
    BottomRight,
}

/// <summary>The kind of a <see cref="Hud.Toast"/> message, which sets its look.</summary>
public enum ToastKind
{
    /// <summary>A plain message.</summary>
    Info,
    /// <summary>Something worked.</summary>
    Success,
    /// <summary>Something needs attention.</summary>
    Warning,
    /// <summary>Something failed.</summary>
    Error,
}

/// <summary>Options of a Kiln window.</summary>
public sealed record UiWindowOptions
{
    /// <summary>A description for settings and logs, available before the window has a title. Never blank. Since
    /// 0.2.0-dev.33.3.</summary>
    public string DisplayName => AutoResize ? "Auto-sized window" : "Window";

    /// <summary>While open, Kiln takes mouse and keyboard from the game (a screen). False: an overlay panel the player
    /// only looks at (no input).</summary>
    public bool Interactive { get; init; } = true;

    /// <summary>With <see cref="Interactive"/> false, let the player use this panel in play with the shared HUD key.
    /// The keyboard still controls the game. Default false. Ignored for interactive windows. See
    /// <see cref="Hud.MouseActive"/> and <see cref="Hud.MousePanels"/>. Since Kiln 1.0.</summary>
    public bool HudMouse { get; init; }

    /// <summary>Whether the window is open when it is created. Default true.</summary>
    public bool StartOpen { get; init; } = true;

    /// <summary>Initial size in pixels at scale 1 (0 = fit the contents).</summary>
    public float Width { get; init; }

    /// <summary>Initial size in pixels at scale 1 (0 = fit the contents).</summary>
    public float Height { get; init; }

    /// <summary>Initial position as a fraction of the screen (0..1), placing its <see cref="FirstUsePivot"/> (default centre). Null uses ImGui's default.</summary>
    public (float X, float Y)? Position { get; init; }

    /// <summary>The window grows and shrinks with its contents. Default false.</summary>
    public bool AutoResize { get; init; }
    /// <summary>Whether the window has a title bar. Default true.</summary>
    public bool TitleBar { get; init; } = true;

    /// <summary>Whether the player can move the window. Default true. False: they can't drag it (ImGui's NoMove), and each time
    /// it appears it goes where your mod put it last with <see cref="UiWindow.MoveTo"/>, else to <see cref="Position"/>, else
    /// to the screen's centre. A place the player dragged it to before (remembered, or saved by ImGui) is not used.
    /// <see cref="UiWindow.MoveTo"/> and docking still move it, and so does a drag or resize of another window of its dock
    /// group. With <see cref="RememberPlacement"/> the remembered place stays in the file, to apply again if you make the
    /// window movable.</summary>
    /// <remarks>Since 0.2.0-dev.33.25 (mod API 0.2.72).</remarks>
    public bool Movable { get; init; } = true;

    /// <summary>Whether the player can resize the window. Default true. False: they can't and the corner grip is gone (ImGui's
    /// NoResize), and each time it appears it has the size your mod gave it last with <see cref="UiWindow.Resize"/>, else
    /// <see cref="Width"/> and <see cref="Height"/> (0 = fit the contents). A size the player gave it before (remembered, or
    /// saved by ImGui) is not used. <see cref="UiWindow.Resize"/> still resizes it. With <see cref="RememberPlacement"/> the
    /// remembered size stays in the file, to apply again if you make the window resizable. An <see cref="AutoResize"/> window
    /// follows its contents either way.</summary>
    /// <remarks>Since 0.2.0-dev.33.25 (mod API 0.2.72).</remarks>
    public bool Resizable { get; init; } = true;

    /// <summary>Background opacity (0..1), null = the theme's.</summary>
    public float? BackgroundAlpha { get; init; }

    /// <summary>The window's look: <see cref="UiStyle.Player"/> (the default: the look the player chose for Kiln's UI),
    /// <see cref="UiStyle.Game"/> or <see cref="UiStyle.Kiln"/>. Since 0.2.0-dev.29.16 (before, windows were drawn in Kiln's
    /// ember look).</summary>
    public UiStyle Style { get; init; } = UiStyle.Player;

    /// <summary>Your own theme for the window (<see cref="Ui.Themes.Define"/>), over <see cref="Style"/>. Since 0.2.0-dev.29.16.</summary>
    public UiTheme? Theme { get; init; }

    /// <summary>Kiln remembers where the player left the window (and its size, unless <see cref="AutoResize"/>), per mod and
    /// <see cref="PlacementId"/>, across game starts (ui-placement.json in Kiln's config folder), and shows it there each
    /// time it appears, kept inside the current viewport. It wins over <see cref="Position"/>, <see cref="Width"/> and
    /// <see cref="Height"/>, which apply each time it appears while nothing is remembered (the first time, and again after
    /// the player clears your mod's placement with Clear UI placement in its Kiln settings; an <see cref="AutoResize"/>
    /// window's size only the first time); <see cref="UiWindow.MoveTo"/> and <see cref="UiWindow.Resize"/> win over it.
    /// A half the player can't change (<see cref="Movable"/> or <see cref="Resizable"/> off) is your mod's, never the
    /// remembered one. Default false.</summary>
    /// <remarks>Since 0.2.0-dev.31.11, mod API 0.2.20.</remarks>
    public bool RememberPlacement { get; init; }

    /// <summary>The id the remembered placement is kept under, unique among your mod's windows; null = the window's title
    /// when it was created. Since 0.2.0-dev.33.4 it also names the window to ImGui: the window's saved place and size in
    /// imgui.ini (the ones a window without <see cref="RememberPlacement"/> keeps) belong to your mod id and this id, the
    /// same in every game start whatever other mods loaded before yours. A window whose title changes before it is made (a
    /// language, a count) should set one; two windows of your mod with the same id still get their own saved places, in
    /// the order they are made.</summary>
    /// <remarks>Since 0.2.0-dev.31.11, mod API 0.2.20.</remarks>
    public string? PlacementId { get; init; }

    /// <summary>The point of the window that <see cref="Position"/> places, as fractions of the window (0, 0 = its top left
    /// corner, 1, 1 = its bottom right corner). Null keeps ImGui's first-use behaviour and places the centre.
    /// With an explicit pivot and <see cref="RememberPlacement"/>, first use belongs to your mod and its
    /// <see cref="PlacementId"/>. Position and this pivot apply on appearance until Kiln saves a placement.
    /// Pivot placement waits for a valid viewport. Kiln checks the bounds once it knows the visible window's size.
    /// Ignored without <see cref="Position"/>. Precedence:
    /// <see cref="UiWindow.MoveTo"/> / <see cref="UiWindow.Resize"/>, then the remembered placement, then
    /// <see cref="Position"/> with this pivot, then ImGui's default.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown by <see cref="Ui.Window"/> for a pivot outside 0..1 (or not a
    /// number).</exception>
    /// <remarks>Since 0.2.0-dev.33.3. Client only.</remarks>
    public (float X, float Y)? FirstUsePivot { get; init; }

    /// <summary>The point of the window that Kiln remembers and puts back (with <see cref="RememberPlacement"/>), as fractions
    /// of the window; null = its centre, as every placement remembered before. (0, 0) keeps the top left corner where the player
    /// left it, so a window that grows and shrinks with its contents (<see cref="AutoResize"/>) grows down and right from there
    /// instead of drifting. A placement remembered for another point (the centre an older Kiln kept) is converted through the
    /// size it was remembered at the first time the window is placed on a valid viewport, then kept for this point. The
    /// centre is always kept as well, so an older Kiln reads the same place. Ignored without
    /// <see cref="RememberPlacement"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown by <see cref="Ui.Window"/> for a pivot outside 0..1 (or not a
    /// number).</exception>
    /// <remarks>Since 0.2.0-dev.33.3. Client only.</remarks>
    public (float X, float Y)? RememberPivot { get; init; }

    /// <summary>Other windows, also other mods' ones, may dock to this one (<see cref="UiWindow.DockTo"/>): only a window
    /// that accepts docks is found by <see cref="Ui.FindWindow"/> (under your mod's id and its <see cref="PlacementId"/>,
    /// else its title when created). A window docked to it moves with it, and dragging that window moves this one too
    /// (Shift drags one alone). Default false: no mod can find, read, dock to or move your window.</summary>
    /// <remarks>Since 0.2.0-dev.31.16, mod API 0.2.23 (GitHub issue 149).</remarks>
    public bool AcceptDock { get; init; }

    /// <summary>While the window takes the mouse and keys (<see cref="Interactive"/>), the world behind Kiln's windows is blurred
    /// and dimmed as the player's setting says (Kiln's backdrop, like behind the game's own menus). False keeps the world sharp
    /// for this window: a utility the player keeps open while playing, or a window that is part of your HUD. Default true.</summary>
    /// <remarks>Since 0.2.0-dev.32.2.</remarks>
    public bool Backdrop { get; init; } = true;

    /// <summary>Draws the window as Kiln drew windows before 0.2.0-dev.32.2, as it still draws those of mods made for an older mod
    /// API: the game's colours as ImGui's style at the display's DPI scale (<see cref="UiDraw.Scale"/> inside is that scale),
    /// ImGui's own title bar, no game-look frame, and <see cref="UiDraw.Look(UiStyle)"/> inside gives the classic look too. Use it
    /// for a window laid out in fixed pixels times Ui.Scale for that look, whose contents should not grow with the game's UI scale
    /// and the game look's larger text. Default false: in the game's look (the player's, or <see cref="UiStyle.Game"/>) the window
    /// wears the game look's frame and title row at the game's UI scale. <see cref="Backdrop"/> stays its own choice. A theme
    /// made with <c>UiThemeSpec { Base = UiStyle.Game }</c> also draws in the classic recipe at the DPI scale and without the
    /// frame, with the colours you changed; ClassicLook is that look without a theme, the player's translucent setting included.
    /// Ignored with <see cref="Theme"/> or <see cref="UiStyle.Kiln"/>, which are drawn as they always were.</summary>
    /// <remarks>Since 0.2.0-dev.32.2.</remarks>
    public bool ClassicLook { get; init; }

    /// <summary>The picture at the start of the title row when the window wears the game look's frame: <see cref="UiTitleMark.OwnerIcon"/>
    /// (the default: your mod's own icon, its manifest's <c>icon</c> or <see cref="ModIcons.Convention"/>, else Kiln's mark),
    /// <see cref="UiTitleMark.KilnMark"/> (Kiln's mark), or any image of yours (<see cref="UiTitleMark.Of(UiImage)"/>,
    /// <see cref="UiTitleMark.Of(ModIcon)"/>; a <see cref="UiImage"/> converts on its own, a null one is Kiln's mark). Kiln
    /// keeps a reference to the image, it does not own it: the mark shows while the image lives and falls back to Kiln's mark
    /// once it is disposed. The default needs no rebuild: a mod already built for mod API 0.2.35 or later that ships an icon
    /// shows it from this Kiln on (set <see cref="UiTitleMark.KilnMark"/> to keep Kiln's mark). No effect where the window
    /// has no frame or no title row (<see cref="TitleBar"/> false, a theme of your own,
    /// <see cref="UiStyle.Kiln"/>, <see cref="ClassicLook"/>). A null value is Kiln's mark.</summary>
    /// <remarks>Since 0.2.0-dev.32.37 (GitHub issue 256).</remarks>
    public UiTitleMark? TitleMark { get; init; } = UiTitleMark.OwnerIcon;

    private float _contentScale = 1;

    /// <summary>A multiplier on the scale of what the window's callback lays out and draws, on top of the player's UI scale:
    /// inside this window <see cref="UiDraw.Scale"/>, <see cref="UiKit.Scale"/> (of a kit begun there), the unit sizes of Kiln's
    /// game-look widgets (<c>UiWidgetOptions.Width</c>) and the sizes of <see cref="UiDraw.StyledText"/> and
    /// <see cref="UiDraw.MeasureStyledText"/> are that much larger (above 1) or smaller (below 1), so a card that lays out in
    /// <c>units * ui.Scale</c> shrinks as a whole on a small screen at a high UI scale. 1 (the default): as before. Outside the
    /// callback nothing changes; it is put back after the window's draw. Mechanism, not policy: any finite number above 0. It
    /// scales what you lay out with <c>Scale</c>; Dear ImGui's own font and paddings, the inside of Kiln's native widgets and the
    /// window's frame and title row keep the player's UI scale. <see cref="UiWindow.ContentScale"/> changes it later.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A value that is not a finite number above 0.</exception>
    /// <remarks>Since 0.2.0-dev.33.2.</remarks>
    public float ContentScale
    {
        get => _contentScale;
        init
        {
            UiWindow.CheckContentScale(value);
            _contentScale = value;
        }
    }
}

/// <summary>A Kiln window (Forge: a Screen). Draws every frame while open; closes with its X or <see cref="Open"/>.</summary>
public sealed partial class UiWindow : IDisposable
{
    /// <param name="filedAsKilns">A live mod made it with no mod on the thread: 33.x kept it under "kiln"
    /// (<see cref="ModContext.FiledAsKilns"/>), so what the player saved and what other mods call it is looked up there too.</param>
    internal UiWindow(string title, Action<UiDraw> draw, UiWindowOptions options, ModContext? owner, bool filedAsKilns = false)
    {
        UiPlacer.CheckPivot(options.FirstUsePivot, nameof(UiWindowOptions.FirstUsePivot));
        UiPlacer.CheckPivot(options.RememberPivot, nameof(UiWindowOptions.RememberPivot));
        Draw = draw;
        Options = options;
        Owner = owner;
        _contentScale = options.ContentScale;
        _open = options.StartOpen && UiNative.DrawingOffReason == null;
        Placer = UiPlacer.For(owner, options.RememberPlacement, options.PlacementId, () => title, window: true,
            options.RememberPlacement ? options.RememberPivot : null, filedAsKilns);
        DockKey = options.PlacementId ?? title;
        FiledAsKilns = filedAsKilns;
#pragma warning disable KILNX033 // the redesign's option
        NoBackdrop = !options.Backdrop;  // the window keeps the world sharp (UiBackdrop.cs)
        if (owner is not null && options.TitleMark is { IsOwnerIcon: true }) UiTitleMark.ReadOwnerIcon(owner);  // off the render thread
#pragma warning restore KILNX033
        // last, after everything that can throw: the id is held until the window is removed (ReleaseId)
        var key = UiWindowIds.KeyOf(options.PlacementId, title);
        if (filedAsKilns && owner is not null) (_id, _otherId) = UiWindowIds.AcquireOffTick(owner.Info.Id, key);
        else _id = UiWindowIds.Acquire(owner?.Info.Id ?? "kiln", key);
        _shown = new ShownTitle(title, null, _id);
    }

    // "###kiln.w." + the owner + the key + a hash (UiWindowIds.cs): the same every session, never another live window's
    private readonly string _id;
    // a window made with no mod on the thread also holds the id it does not use (UiWindowIds.AcquireOffTick)
    private readonly string? _otherId;
    private int _idReleased;

    /// <summary>33.x kept this mod's window under "kiln": made with no mod on the thread (docking finds it by that name too).</summary>
    internal bool FiledAsKilns { get; }

    internal UiPlacer Placer { get; }

    /// <summary>The window is gone (removed, or its mod unloaded): its id is free for the next window of the same name, which
    /// then finds this one's saved place and size. Once.</summary>
    internal void ReleaseId()
    {
        if (Interlocked.Exchange(ref _idReleased, 1) != 0) return;
        UiWindowIds.Release(_id);
        if (_otherId is not null) UiWindowIds.Release(_otherId);
    }

    // The title, its note and the ImGui name made from them, swapped as one so the render thread never reads a title with the
    // name of another.
    private ShownTitle _shown;

    /// <summary>The window's title. Setting it changes the title from the next frame the window is drawn; the window keeps its
    /// placement id (<see cref="UiWindowOptions.PlacementId"/>, else the title it was created with), its remembered place and
    /// size, its dock and its open state, so a title that shows a status ("Perennial Crops - Restart Needed") does not make a
    /// new window. Any thread.</summary>
    /// <exception cref="ArgumentNullException">A null title.</exception>
    /// <remarks>Since 0.2.0-dev.33.2 (GitHub issue 270); read-only before.</remarks>
    [AnyThread]
    public string Title
    {
        get => Volatile.Read(ref _shown).Title;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            ShownTitle was, next;
            do
            {
                was = Volatile.Read(ref _shown);
                if (string.Equals(was.Title, value, StringComparison.Ordinal)) return;
                next = new ShownTitle(value, was.Note, _id);
            } while (Interlocked.CompareExchange(ref _shown, next, was) != was);  // a note set at the same time is kept
        }
    }

    /// <summary>A muted suffix after the title, for a state the title should not carry itself ("Restart needed"): in the
    /// game's look, in the title row after the caption in its style and the muted colour; in another look, the title bar reads
    /// "Title · note". Null or empty (the default): none. Applies from the next frame, any thread.</summary>
    /// <remarks>Since 0.2.0-dev.33.2 (GitHub issue 270).</remarks>
    [AnyThread]
    public string? TitleNote
    {
        get => Volatile.Read(ref _shown).Note;
        set
        {
            if (string.IsNullOrEmpty(value)) value = null;
            ShownTitle was, next;
            do
            {
                was = Volatile.Read(ref _shown);
                if (string.Equals(was.Note, value, StringComparison.Ordinal)) return;
                next = new ShownTitle(was.Title, value, _id);
            } while (Interlocked.CompareExchange(ref _shown, next, was) != was);  // a title set at the same time is kept
        }
    }

    private float _contentScale = 1;

    /// <summary>The window's <see cref="UiWindowOptions.ContentScale"/> now: the multiplier on <see cref="UiDraw.Scale"/> and
    /// what follows it inside the window's callback. Starts as the option; set it to change the window's content scale from the
    /// next frame it is drawn (a window on a small screen, a player's choice). Any thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A value that is not a finite number above 0.</exception>
    /// <remarks>Since 0.2.0-dev.33.2.</remarks>
    [AnyThread]
    public float ContentScale
    {
        get => Volatile.Read(ref _contentScale);
        set
        {
            CheckContentScale(value);
            Volatile.Write(ref _contentScale, value);
        }
    }

    internal static void CheckContentScale(float value)
    {
        if (!float.IsFinite(value) || !(value > 0)) throw new ArgumentOutOfRangeException(nameof(value), value, "A content scale is a finite number above 0.");
    }

    /// <summary>What Kiln remembers for this window (<see cref="UiWindowOptions.RememberPlacement"/>), read from Kiln's store
    /// now, before the window's first frame too (a window made with <see cref="UiWindowOptions.StartOpen"/> false, or not shown
    /// yet). A half the player can't change (<see cref="UiWindowOptions.Movable"/> or <see cref="UiWindowOptions.Resizable"/>
    /// off) reads as the file has it, which the window does not use. Needs no viewport. Null when the window does not remember its placement, nothing is remembered yet, or the window
    /// was removed. A placement an older Kiln remembered reads as its centre (pivot 0.5, 0.5). Any thread.</summary>
    /// <remarks>Since 0.2.0-dev.33.3. Client only.</remarks>
    [ClientOnly, AnyThread]
    public SavedWindowPlacement? RememberedPlacement => Disposed ? null : Placer.Saved;

    /// <summary>The visible title without its note or hidden ID. Falls back to "Window" when the title has no visible text.
    /// Since 0.2.0-dev.33.3.</summary>
    [AnyThread]
    public string DisplayName => UiWindowChrome.Caption(Title) is { Length: > 0 } name ? name : "Window";

    /// <summary>One frame's title: the title, the note, the caption a title bar shows and the ImGui name made from them. The
    /// render thread reads it once per frame (<see cref="Titles"/>) and uses its parts.</summary>
    internal sealed class ShownTitle
    {
        public ShownTitle(string title, string? note, string id)
        {
            Title = title;
            Note = note;
            // Begin takes a C string: keep the public values verbatim, but never let an embedded NUL cut off the window's id.
            var label = title.Replace('\0', '\uFFFD');
            Caption = UiWindowChrome.Caption(label);
            if (note is not null)
            {
                // the note is text, never an id: "##" in it reads "# #", so ImGui neither hides the rest nor takes an id from it
                var suffix = note.Replace('\0', '\uFFFD');
                if (suffix.Contains("##", StringComparison.Ordinal))
                {
                    var text = new StringBuilder();
                    foreach (var c in suffix)
                    {
                        if (c == '#' && text.Length > 0 && text[^1] == '#') text.Append(' ');
                        text.Append(c);
                    }
                    suffix = text.ToString();
                }
                Caption += " · " + suffix;
                label = Caption;
            }
            // ImHashStr consumes every "###" triple as a unit: a trailing '#' would eat part of the window's own delimiter.
            Key = label.EndsWith('#') ? label + " " + id : label + id;
        }

        public string Title { get; }
        public string? Note { get; }
        /// <summary>The visible title (without a "##" part), then " · " and the note when there is one.</summary>
        public string Caption { get; }
        public string Key { get; }
    }

    /// <summary>The options the window was created with.</summary>
    public UiWindowOptions Options { get; }
    internal Action<UiDraw> Draw { get; }
    internal ModContext? Owner { get; }
    /// <summary>The ImGui name of the window: the title (and its note) and the id that keeps its place and size.</summary>
    internal string Key => Volatile.Read(ref _shown).Key;
    /// <summary>One consistent title for a frame (render thread: read it once, then use its parts).</summary>
    internal ShownTitle Titles => Volatile.Read(ref _shown);

    /// <summary>Kiln's own windows: a new title in the language Kiln's UI shows (KilnText.Changed); the ImGui id stays, so
    /// the window keeps its place and size. Any thread.</summary>
    internal void Retitle(string title) => Title = title;
    internal volatile bool Disposed;
    private volatile bool _open;

    /// <summary>Shown right now. Setting it opens or closes the window (any thread).</summary>
    [AnyThread]
    public bool Open
    {
        get => _open;
        set
        {
            if (value && UiNative.DrawingOffReason != null) return;
            if (_open == value) return;
            if (value) Placer.Opened();  // before _open: the render thread's first frame of this open is always its appearing one
            _open = value;
            UiEngine.Recount();
            if (!value) EndShare();
        }
    }

    // The input share tied to this window (GameInputShareOptions.Window): it ends when the window closes or goes.
    private GameInputShare? _share;
    internal GameInputShare? InputShare => Volatile.Read(ref _share);

    internal void Attach(GameInputShare share)
    {
        var was = Interlocked.Exchange(ref _share, share);
        if (was != null && !ReferenceEquals(was, share)) was.Dispose();  // one share a window
        if (!share.Active) Detach(share);                               // ended while it was taken
        else if (Disposed || !_open) share.Dispose();                   // closed while it was taken
    }

    internal void Detach(GameInputShare share) => Interlocked.CompareExchange(ref _share, null, share);

    internal void EndShare()
    {
        if (Options.HudMouse) HudMouseKey.PanelClosed();
        Volatile.Read(ref _share)?.Dispose();
    }

    /// <summary>Opens the window (<see cref="Open"/> = true).</summary>
    public void Show() => Open = true;
    /// <summary>Closes the window (<see cref="Open"/> = false).</summary>
    public void Hide() => Open = false;
    /// <summary>Opens the window if it is closed, closes it if it is open.</summary>
    public void Toggle() => Open = !Open;

    /// <summary>Removes the window for good (also done when the owning mod unloads).</summary>
    public void Dispose() => UiEngine.Remove(this);

    /// <summary>Moves the window: the point (<paramref name="pivotX"/>, <paramref name="pivotY"/>) of the window (0.5, 0.5 =
    /// its centre; 0, 0 = its top left corner) goes to (<paramref name="x"/>, <paramref name="y"/>), fractions of the
    /// viewport (0..1), the whole window kept inside it when its size is known. Applied once, on the next frame the window
    /// is drawn (a hidden window: the first frame after it shows; a later call replaces one not yet applied); it wins over
    /// the remembered placement and <see cref="UiWindowOptions.Position"/>, and the player can drag it again after. On a
    /// window with <see cref="UiWindowOptions.Movable"/> off it also works, and the window comes back here each time it
    /// appears, until your next call. Does nothing on a removed window. Any thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A position that is not a finite number, or a pivot outside 0..1.</exception>
    /// <remarks>Since 0.2.0-dev.31.11, mod API 0.2.20.</remarks>
    [AnyThread]
    public void MoveTo(float x, float y, float pivotX = 0.5f, float pivotY = 0.5f)
    {
        UiPlacer.CheckMove(x, y, pivotX, pivotY);
        if (!Disposed) Placer.Move(x, y, pivotX, pivotY);
    }

    /// <summary>Resizes the window to <paramref name="width"/> x <paramref name="height"/> pixels at UI scale 1, at most the
    /// viewport; ImGui's minimum window size still applies, and an <see cref="UiWindowOptions.AutoResize"/> window keeps
    /// following its contents. Applied once, like <see cref="MoveTo"/>; a resize alone keeps the window's top left corner,
    /// moved back in when the new size would cross the viewport's edge. On a window with <see cref="UiWindowOptions.Resizable"/>
    /// off it also works, and the window has this size each time it appears, until your next call. Does nothing on a removed
    /// window. Any thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A size that is not a finite number above 0.</exception>
    /// <remarks>Since 0.2.0-dev.31.11, mod API 0.2.20.</remarks>
    [AnyThread]
    public void Resize(float width, float height)
    {
        UiPlacer.CheckSize(width, height);
        if (!Disposed) Placer.Resize(width, height);
    }

    /// <summary>Where the window was drawn last (fractions of the viewport, sizes at UI scale 1); null before its first
    /// frame. Kept while it is hidden. Any thread.</summary>
    /// <remarks>Since 0.2.0-dev.31.11, mod API 0.2.20.</remarks>
    [AnyThread]
    public UiPlacement? Placement => Placer.Placement;

    internal void SetOpenFromUi(bool open)
    {
        if (_open == open) return;
        _open = open;
        UiEngine.Recount();
        if (!open) EndShare();
    }
}

/// <summary>A HUD line created by <c>Hud.Show</c>.</summary>
public sealed class HudLine : IDisposable
{
    internal HudLine(string id, HudAnchor anchor, ModContext? owner)
    {
        Id = id;
        CurrentAnchor = anchor;
        Owner = owner;
    }

    internal volatile HudAnchor CurrentAnchor;

    /// <summary>The line's id, as given to <see cref="Hud.Show(string, string, HudAnchor, Color?)"/>.</summary>
    public string Id { get; }
    /// <summary>Where on the screen the line sits.</summary>
    public HudAnchor Anchor { get => CurrentAnchor; set => UiEngine.MoveHud(this, value); }
    /// <summary>The text colour. Default white.</summary>
    public Color Color { get; set; } = Color.White;

    /// <summary>Text shown (any thread).</summary>
    [AnyThread]
    public string Text { get; set; } = "";

    /// <summary>When set, called every frame for the text instead of <see cref="Text"/> (render thread).</summary>
    public Func<string>? Provider { get; set; }

    /// <summary>A picture before the text (<see cref="Ui.LoadImage(byte[])"/>, <see cref="Ui.ItemImage"/>), drawn as it is, 23
    /// units square, in the game's look (the player's look is the game's): the design's HUD line ("[icon] Cinderwatch · 84 m").
    /// Null (the default): none. The line keeps the image only while you do: dispose it after the line. Any thread.</summary>
    /// <remarks>Since 0.2.0-dev.32.2.</remarks>
    [AnyThread]
    public UiImage? Icon { get; set; }

    /// <summary>A value drawn bold after the text and a dot ("Cinderwatch · 84 m": the text "Cinderwatch", the value "84 m"), in
    /// the line's colour; in another look than the game's it follows the text as " · value". Null or empty (the default): none.
    /// Any thread.</summary>
    /// <remarks>Since 0.2.0-dev.32.2.</remarks>
    [AnyThread]
    public string? Value { get; set; }

    /// <summary>Shown only on the game's play HUD: the line is left out while one of the game's menus covers the world
    /// (<see cref="GameScreen.CoversWorld"/>: map, inventory, crafting, storage, character, journal, skill tree, NPC dialog, pause
    /// and settings, and the main menu, loading and cinematic screens); in the text chat, on a screen Kiln does not know and
    /// while the game's screen is not known it shows. Its <see cref="Provider"/> is not called while it is left out. Default
    /// false: the line shows over the menus too, as before. Any thread. Since 0.2.0-dev.32.2.</summary>
    [AnyThread]
    public bool PlayHudOnly { get; set; }

    internal ModContext? Owner { get; }
    internal volatile bool Disposed;

    /// <summary>Removes the line from the screen (<see cref="Hud.Remove(HudLine)"/>).</summary>
    public void Dispose() => Hud.Remove(this);
}

/// <summary>HUD lines, self-drawn panels, layout editing and short pop-up messages.</summary>
[ClientOnly]
public static partial class Hud
{
    /// <summary>Shows (or returns the existing) line <paramref name="id"/> at <paramref name="anchor"/>.</summary>
    public static HudLine Show(string id, string text = "", HudAnchor anchor = HudAnchor.TopLeft, Color? color = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        UiEngine.EnsureStarted();
        var line = UiEngine.AddHud(id, anchor);
        line.Text = text;
        if (color is { } c) line.Color = c;
        return line;
    }

    /// <summary>A line whose text is computed every frame (render thread).</summary>
    public static HudLine Show(string id, Func<string> text, HudAnchor anchor = HudAnchor.TopLeft, Color? color = null)
    {
        var line = Show(id, "", anchor, color);
        line.Provider = text;
        return line;
    }

    /// <summary>Removes <paramref name="line"/> from the screen.</summary>
    public static void Remove(HudLine line) => UiEngine.RemoveHud(line);

    /// <summary>Removes the line with <paramref name="id"/>, if there is one and it is your mod's (shown by your mod's
    /// <see cref="Show(string,string,HudAnchor,Color?)"/>). Since 1.0 another mod's line of that id, and Kiln's own, stay; a
    /// late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) removes nothing (before,
    /// any line of that id went, also the one the next load of your mod shows).</summary>
    public static void Remove(string id)
    {
        // a mod removes only its own line (Kiln's own code only Kiln's): never another mod's, nor the next load's of that id
        if (!UiModCalls.TryOwner("Hud.Remove", out var mod)) return;
        if (UiEngine.FindHud(id) is { } l && ReferenceEquals(l.Owner, mod)) UiEngine.RemoveHud(l);
    }

    /// <summary>The line <see cref="Show(string,string,HudAnchor,Color?)"/> made with <paramref name="id"/>, or null when there
    /// is none (never shown, or removed). Lines are kept by id alone, as <see cref="Show(string,string,HudAnchor,Color?)"/>
    /// takes them (<see cref="Remove(string)"/> removes only your mod's own): read its <see cref="HudLine.Text"/>, <see cref="HudLine.Anchor"/> and
    /// <see cref="HudLine.Color"/>, or change them. Any thread. Since 0.2.0-dev.33.23.</summary>
    /// <param name="id">The line's id.</param>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is null.</exception>
    /// <example><code>
    /// if (Hud.Find("compass") is { } line) line.Text = $"{heading:0} deg";
    /// </code></example>
    [AnyThread]
    public static HudLine? Find(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return UiEngine.FindHud(id);
    }

    /// <summary>A message in the corner of the screen for <paramref name="seconds"/> (any thread).</summary>
    [AnyThread]
    public static void Toast(string text, ToastKind kind = ToastKind.Info, double seconds = 4)
    {
        UiEngine.EnsureStarted();
        UiEngine.AddToast(text, kind, seconds);
    }
}

/// <summary>Kiln's overlay: windows, per-frame drawing, the Kiln menu; the game's screens (<see cref="Screens"/>), entries
/// in its menus (<see cref="Menus"/>), crafting menus (<see cref="Crafting"/>) and full mod screens (<see cref="Screen"/>).</summary>
[ClientOnly]
public static partial class Ui
{
    /// <summary>The overlay exists in this process (a game client with a supported renderer).</summary>
    public static bool Available => UiNative.Available;

    /// <summary>Creates a window drawn by <paramref name="draw"/> every frame while open. Owned by the calling mod
    /// (removed when it unloads). A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload)
    /// gets a window that is never drawn and that Kiln does not keep (since 1.0).</summary>
    public static UiWindow Window(string title, Action<UiDraw> draw, UiWindowOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(draw);
        if (!UiModCalls.TryCaller("Ui.Window", draw, out var owner))
        {
            // a late call: a window no list holds (so it is never drawn), not even as Kiln's own, and its id is free again
            var none = new UiWindow(title, draw, options ?? new UiWindowOptions(), null);
            none.ReleaseId();
            return none;
        }
        UiEngine.EnsureStarted();
        return UiEngine.AddWindow(new UiWindow(title, draw, options ?? new UiWindowOptions(), owner, ModContext.FiledAsKilns(owner)));
    }

    /// <summary>Every overlay frame (render thread). While someone listens the overlay draws every frame.</summary>
    public static event Action<UiDraw>? Frame
    {
        add
        {
            UiEngine.EnsureStarted();
            UiEngine.FrameHandlers.Add(value);
            UiEngine.Recount();
        }
        remove
        {
            UiEngine.FrameHandlers.Remove(value);
            UiEngine.Recount();
        }
    }

    /// <summary>The Kiln menu (mods, network, keys). Toggled by the <c>kiln.menu</c> key binding (Insert by default).</summary>
    public static bool MenuOpen
    {
        get => UiNative.ReadStatus() is { MenuOpen: 1 };
        set
        {
            if (UiNative.Available)
                unsafe { UiNative.T->SetMenu(value ? 1 : 0); }
        }
    }

    /// <summary>Overlay diagnostics.</summary>
    public static UiStatus Status
    {
        get
        {
            if (UiNative.ReadStatus() is not { } s) return new UiStatus(false, false, false, false, 0, 0, 0, 0, 0, 0, 1, "kiln.ui unavailable");
            return new UiStatus(s.Hooked != 0, s.Device != 0, s.Swapchain != 0, s.Window != 0, s.Width, s.Height, s.Format,
                (long)s.Presents, (long)s.FramesDrawn, s.FrameMs, s.DpiScale, UiNative.ErrorText(s));
        }
    }

    /// <summary>Adds a page to the Kiln menu's config tab for <paramref name="modId"/> (the seam for the config
    /// registry: a config editor registers here). Owned by the calling mod.</summary>
    public static IDisposable AddConfigPage(string modId, Action<UiDraw> draw)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        ArgumentNullException.ThrowIfNull(draw);
        UiEngine.EnsureStarted();
        return UiEngine.AddConfigPage(modId, draw);
    }
}

/// <summary>A PNG image for Kiln windows (<see cref="UiDraw.Image(UiImage, float, float)"/>); Dispose frees it (also when the owning mod unloads).
/// An item's icon (<see cref="Ui.ItemImage"/>), a mod's icon (<see cref="ModIcons.Image"/>) and a piece of the game's art
/// (<see cref="UiGameArt.Image"/>) are shared and owned by Kiln: their Dispose does nothing.</summary>
public sealed class UiImage : IDisposable
{
    internal ulong Handle;
    internal ModContext? Owner;
    /// <summary>The image's width in pixels.</summary>
    public int Width { get; internal init; }
    /// <summary>The image's height in pixels.</summary>
    public int Height { get; internal init; }

    /// <summary>The item whose game icon this image draws (<see cref="Ui.ItemImage"/>), or null for a mod's own picture.
    /// Since 0.2.0-dev.29.15.</summary>
    public ItemId? Item { get; internal init; }

    /// <summary>Frees the image. Does nothing for an item's icon (<see cref="Ui.ItemImage"/>), a mod's icon
    /// (<see cref="ModIcons.Image"/>) or the game's art (<see cref="UiGameArt.Image"/>), which Kiln owns.</summary>
    public void Dispose()
    {
        if (KilnOwned) return;
        Free();
    }

    /// <summary>Shared and kept by Kiln (a mod icon's image, ModIcons.Image; the game's art, UiGameArt.Image):
    /// <see cref="Dispose"/> does nothing; Kiln frees a mod icon's with <see cref="Free"/> (the game's art is never freed).</summary>
    internal bool KilnOwned;

    /// <summary>Frees the image whoever owns it (Kiln's own clean-up; a mod's goes through <see cref="Dispose"/>).</summary>
    internal unsafe void Free()
    {
        if (Handle == 0) return;
        if (UiNative.HasGameUi) UiNative.T->ImageFree(Handle);
        Handle = 0;
    }
}

public static unsafe partial class Ui
{
    /// <summary>A PNG (8-bit RGBA/RGB/grey, up to 4096x4096) as an image for Kiln windows; null when it is not a PNG or
    /// there is no overlay, and for a late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload)
    /// (since 1.0).</summary>
    public static UiImage? LoadImage(byte[] png)
    {
        ArgumentNullException.ThrowIfNull(png);
        if (!UiNative.HasGameUi) return null;
        if (!UiModCalls.TryCaller("Ui.LoadImage", out var owner)) return null;  // a late call loads nothing, not even as Kiln's own
        ulong h;
        fixed (byte* p = png) h = UiNative.T->ImageLoad(0, p, (nuint)png.Length);
        if (h == 0) return null;
        uint w = 0, hh = 0;
        UiNative.T->ImageSize(h, &w, &hh);
        var img = new UiImage { Handle = h, Owner = owner, Width = (int)w, Height = (int)hh };
        UiEngine.TrackImage(img);
        return img;
    }

    /// <summary>A PNG file (absolute, or relative to the calling mod's folder). Null when the file does not exist, and as for
    /// <see cref="LoadImage(byte[])"/>.</summary>
    public static UiImage? LoadImage(string path)
    {
        if (!UiModCalls.TryCaller("Ui.LoadImage", out var mod)) return null;  // a late call reads and loads nothing
        var full = UiModCalls.FileOf(mod, path);
        return File.Exists(full) ? LoadImage(File.ReadAllBytes(full)) : null;
    }

    /// <summary>
    /// The game's own icon of <paramref name="item"/> as an image for <see cref="UiDraw.Image(UiImage, float, float)"/>, <see cref="UiDraw.ImageButton(string, UiImage, float, float)"/>
    /// and <see cref="RenderDraw.Image(UiImage, float, float, float, float, Color?)"/> (since 0.2.0-dev.29.15): the picture the inventory and crafting menus show for it,
    /// read from the game's resources at run time (Kiln ships no game art). Works for the game's items and for kiln.content's
    /// new items (their PNG icon once the game shows it, their base item's before). One object per item, shared and kept by
    /// Kiln (its Dispose does nothing): keep it, or ask again each frame; both are cheap. Its <see cref="UiImage.Width"/> and
    /// <see cref="UiImage.Height"/> are 64, the size an <c>Image(img)</c> without a size draws (times the UI scale).
    /// </summary>
    /// <returns>Null on a dedicated server and where the overlay cannot draw (an older kiln.ui, drawing off). An unknown id
    /// still gets an image: it draws the neutral placeholder.</returns>
    /// <remarks>Any thread. The icon is loaded off the render thread the first time it is drawn: the first frames show a
    /// placeholder of the same size. By default Kiln keeps at most 512 icons and 48 MiB of them (kiln.json
    /// <c>"ui": {"item_icons": {"max_icons": n, "max_mib": m}}</c>); icons not drawn for a second are dropped first past
    /// that, and loaded again when drawn. See also <see cref="UiDraw.ItemIconTrimmed"/> (only the art).</remarks>
    [AnyThread]
    public static UiImage? ItemImage(ItemId item) => ItemIcons.View(item);

    /// <summary>
    /// <see cref="ItemImage"/> of the item the game shows for <paramref name="item"/> (<see cref="Items.ShownAs"/>; since
    /// 0.2.0-dev.32.1): for an item as a slot holds it, whose icon the game draws as its building tool when it is a tool's
    /// shape or brush. Works with every image draw (Image, ImageTrimmed, ImageButton, RenderDraw.Image). Null where
    /// <see cref="ItemImage"/> is.
    /// </summary>
    [AnyThread]
    public static UiImage? ItemImageAsShown(ItemId item) => ItemIcons.View(Items.ShownAs(item));

    /// <summary>Whether <see cref="ItemImage"/> draws the game's icons here (a game client whose overlay draws, with this
    /// Kiln's kiln.ui and kiln.assets). False: item images draw the placeholder, or nothing on a server. Since
    /// 0.2.0-dev.29.15.</summary>
    [AnyThread]
    public static bool ItemIconsAvailable => ItemIcons.Available;
}

/// <summary>Diagnostics of the overlay (<see cref="Ui.Status"/>).</summary>
/// <param name="Hooked">The Vulkan hooks are installed.</param>
/// <param name="Device">The game's Vulkan device has been seen.</param>
/// <param name="Swapchain">A swapchain of the game window exists.</param>
/// <param name="Window">The game window's message handling is hooked.</param>
/// <param name="Width">The swapchain's width in pixels.</param>
/// <param name="Height">The swapchain's height in pixels.</param>
/// <param name="Format">The Vulkan format (<c>VkFormat</c>) of the swapchain.</param>
/// <param name="Presents">Game presents seen.</param>
/// <param name="FramesDrawn">Presents the overlay drew into.</param>
/// <param name="FrameMs">CPU time of the last overlay frame in milliseconds (the UI, the callbacks, recording and submitting).</param>
/// <param name="Scale">The UI scale (DPI).</param>
/// <param name="Error">The last overlay error; empty when there is none.</param>
public readonly record struct UiStatus(bool Hooked, bool Device, bool Swapchain, bool Window, uint Width, uint Height,
    uint Format, long Presents, long FramesDrawn, double FrameMs, float Scale, string Error);
