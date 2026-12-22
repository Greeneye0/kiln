// SPDX-License-Identifier: MIT
// Optional local PNG and animated PNG sprite-sheet previews for the Settings inspector (kiln#304):
//  - SettingPreviewOwner: declares which loaded mod owns the preview asset (identity-tracked per ModContext / ModFiles so
//    same-ID hot reloads never reuse an old texture or stale error state);
//  - SettingPreviewResolver: picks the active ConfigPreview from a choice's own preview (by stable choice value) or the
//    setting's own preview fallback;
//  - SettingPreviewSheet: validates sprite-sheet dimensions against actual PNG dimensions and computes row-major UVs;
//  - SettingPreviewPlayback: deterministic elapsed-time animation clock that pauses when hidden/clipped and locks to frame 0
//    under reduced motion;
//  - SettingPreviewLayout: aspect-preserving fit bounded to the inspector's width and height budget;
//  - SettingPreviewTileBrowse: hover/focus arbitration for swatch/item tile choices (stationary cursor never steals focus);
//  - SettingPreviewCache / SettingPreviewStore: bounded off-render-thread PNG reader + render-thread UiImage LRU cache with
//    epoch/stale-load discard, one-shot diagnostics, and explicit GPU handle release on close, owner switch and mod retire.
#pragma warning disable KILNX033 // experimental preview metadata and widget state

using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>Identifies the loaded mod whose <see cref="ModFiles"/> supplies a setting's preview PNGs. Equality uses the
/// loaded <see cref="ModContext"/> reference (or <see cref="ModFiles"/> reference in tests) so rebuilding the form every
/// 250 ms keeps cache hits while reloading the same mod ID produces a distinct owner.</summary>
internal sealed class SettingPreviewOwner : IEquatable<SettingPreviewOwner>
{
    public SettingPreviewOwner(ModContext? mod, string modId, ModFiles? files, Action<string>? warn = null)
    {
        Mod = mod;
        ModId = modId ?? "";
        Files = files ?? mod?.Files;
        Warn = warn ?? (mod is not null ? msg => mod.Log.Write(LogLevel.Warn, msg) : msg => UiEngine.Log(LogLevel.Warn, msg));
    }

    public ModContext? Mod { get; }
    public string ModId { get; }
    public ModFiles? Files { get; }
    public Action<string> Warn { get; }

    public static SettingPreviewOwner? From(ConfigFile file) =>
        file.Owner is { } mod ? new SettingPreviewOwner(mod, file.ModId, mod.Files) : null;

    public bool Equals(SettingPreviewOwner? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        if (Mod is not null || other.Mod is not null) return ReferenceEquals(Mod, other.Mod);
        if (Files is not null || other.Files is not null) return ReferenceEquals(Files, other.Files);
        return string.Equals(ModId, other.ModId, StringComparison.Ordinal);
    }

    public override bool Equals(object? obj) => obj is SettingPreviewOwner other && Equals(other);

    public override int GetHashCode() =>
        Mod is not null ? RuntimeHelpers.GetHashCode(Mod)
        : Files is not null ? RuntimeHelpers.GetHashCode(Files)
        : StringComparer.Ordinal.GetHashCode(ModId);
}

/// <summary>Resolves which <see cref="ConfigPreview"/> applies to a setting for its shown value and optional transient
/// highlighted choice value.</summary>
internal static class SettingPreviewResolver
{
    public static ConfigPreview? Resolve(SettingField? field, object? shown, string? highlightedChoice = null)
    {
        if (field is null) return null;
        if (field.Kind == SettingControl.Choice && field.Choices.Count > 0)
        {
            var value = highlightedChoice ?? shown as string;
            var idx = field.ChoiceIndex(value);
            if (idx >= 0 && field.Choices[idx].Preview is { } choicePreview)
                return choicePreview;
        }
        return field.Preview;
    }
}

/// <summary>Validated pixel geometry of a static preview or row-major sprite sheet.</summary>
internal readonly record struct SettingPreviewSheet(
    int ImageWidth, int ImageHeight, int FrameWidth, int FrameHeight, int Columns, int Rows, int FrameCount, double FramesPerSecond)
{
    public bool IsAnimated => FrameCount > 1 && double.IsFinite(FramesPerSecond) && FramesPerSecond > 0;
    public double LoopMs => IsAnimated ? FrameCount * 1000.0 / FramesPerSecond : 0.0;

    public static bool TryCreate(ConfigPreview preview, int imageWidth, int imageHeight, out SettingPreviewSheet sheet, out string? error)
    {
        sheet = default;
        error = null;
        if (imageWidth is <= 0 or > SettingPreviewCache.MaxDimension || imageHeight is <= 0 or > SettingPreviewCache.MaxDimension)
        {
            error = $"image dimensions {imageWidth}x{imageHeight} are outside 1..{SettingPreviewCache.MaxDimension}";
            return false;
        }
        var isStatic = preview.FrameWidth == 0 && preview.FrameHeight == 0 && preview.FrameCount == 0 && preview.FramesPerSecond == 0;
        if (isStatic)
        {
            sheet = new SettingPreviewSheet(imageWidth, imageHeight, imageWidth, imageHeight, 1, 1, 1, 0);
            return true;
        }
        if (preview.FrameWidth is <= 0 or > SettingPreviewCache.MaxDimension ||
            preview.FrameHeight is <= 0 or > SettingPreviewCache.MaxDimension ||
            preview.FrameCount <= 0 ||
            !double.IsFinite(preview.FramesPerSecond) || preview.FramesPerSecond <= 0)
        {
            error = $"invalid sprite-sheet frame size (1..{SettingPreviewCache.MaxDimension}), count or fps";
            return false;
        }
        var cols = imageWidth / preview.FrameWidth;
        var rows = imageHeight / preview.FrameHeight;
        if (cols < 1 || rows < 1 || (long)cols * rows < preview.FrameCount)
        {
            error = $"sprite sheet {imageWidth}x{imageHeight} has {cols}x{rows} ({(long)cols * rows}) cells of " +
                    $"{preview.FrameWidth}x{preview.FrameHeight}, fewer than declared {preview.FrameCount} frames";
            return false;
        }
        sheet = new SettingPreviewSheet(imageWidth, imageHeight, preview.FrameWidth, preview.FrameHeight,
            cols, rows, preview.FrameCount, preview.FramesPerSecond);
        return true;
    }

    /// <summary>Texture coordinates (u0, v0, u1, v1) for row-major frame <paramref name="frameIndex"/> (left-to-right,
    /// top-to-bottom from (0, 0), wrapping over <see cref="FrameCount"/>).</summary>
    public (float U0, float V0, float U1, float V1) FrameUv(int frameIndex)
    {
        if (FrameCount <= 1 && FrameWidth == ImageWidth && FrameHeight == ImageHeight)
            return (0f, 0f, 1f, 1f);
        var count = Math.Max(1, FrameCount);
        var f = frameIndex % count;
        if (f < 0) f += count;
        var col = f % Math.Max(1, Columns);
        var row = f / Math.Max(1, Columns);
        var u0 = (float)(col * FrameWidth) / ImageWidth;
        var v0 = (float)(row * FrameHeight) / ImageHeight;
        var u1 = (float)((col + 1) * FrameWidth) / ImageWidth;
        var v1 = (float)((row + 1) * FrameHeight) / ImageHeight;
        return (u0, v0, u1, v1);
    }
}

/// <summary>Deterministic sprite-sheet animation timer for the Settings inspector: resets on preview change, pauses when
/// clipped or hidden, and locks immediately to frame 0 under reduced motion.</summary>
internal sealed class SettingPreviewPlayback
{
    private SettingPreviewOwner? _owner;
    private string? _fieldKey;
    private ConfigPreview? _preview;
    private double _elapsedMs;
    private double? _lastMs;

    public int Frame(SettingPreviewOwner owner, string fieldKey, ConfigPreview preview, SettingPreviewSheet sheet,
        double nowMs, bool visible, bool reducedMotion)
    {
        var same = Equals(_owner, owner) && string.Equals(_fieldKey, fieldKey, StringComparison.Ordinal) && Equals(_preview, preview);
        if (!same)
        {
            _owner = owner;
            _fieldKey = fieldKey;
            _preview = preview;
            _elapsedMs = 0;
            _lastMs = null;
        }
        if (!sheet.IsAnimated) return 0;
        if (reducedMotion)
        {
            _elapsedMs = 0;
            _lastMs = null;
            return 0;
        }
        if (!visible)
        {
            _lastMs = null;
            return FrameAt(_elapsedMs, sheet);
        }
        if (_lastMs is { } prev)
        {
            var dt = nowMs - prev;
            if (dt > 0 && double.IsFinite(dt) && sheet.LoopMs > 0)
                _elapsedMs = (_elapsedMs + dt) % sheet.LoopMs;
        }
        if (double.IsFinite(nowMs)) _lastMs = nowMs;
        return FrameAt(_elapsedMs, sheet);
    }

    public void Pause() => _lastMs = null;

    public void Reset()
    {
        _owner = null;
        _fieldKey = null;
        _preview = null;
        _elapsedMs = 0;
        _lastMs = null;
    }

    private static int FrameAt(double elapsedMs, SettingPreviewSheet sheet)
    {
        var frames = (elapsedMs * sheet.FramesPerSecond + 1e-6) / 1000.0;
        if (!double.IsFinite(frames) || frames < 0) return 0;
        var idx = (int)((long)Math.Floor(frames) % sheet.FrameCount);
        return idx < 0 ? 0 : idx;
    }
}

/// <summary>Aspect-preserving preview layout and visibility rules for <see cref="SettingsInspector"/>.</summary>
internal static class SettingPreviewLayout
{
    public const float TopGapUnits = 16f;
    public const float BottomGapUnits = 38f;
    public const float MaxHeightUnits = 280f;
    public const float MinHeightBudgetUnits = 140f;
    public const float MaxPanelHeightShare = 0.36f;
    public const float MaxUpscale = 2f;

    /// <summary>The scroll bar's gutter (units) the inspector's column gives up while the panel scrolls.</summary>
    public const float ScrollGutterUnits = 14f;

    /// <summary>The width a preview is fitted to in an inspector column <paramref name="columnWidthPx"/> wide without a scroll
    /// bar: the scroll bar's gutter is always left out, so the preview's size never depends on whether the panel scrolls.
    /// (kiln#340: a preview fitted to the column grew when the bar went and shrank when it came; when that crossed the
    /// view's height the bar came and went every frame. The text beside it still narrows with the bar: narrower text only
    /// gets taller, so with the preview fixed the panel's height cannot fall back under the view once the bar shows.)</summary>
    public static float FitWidth(float columnWidthPx, float scale)
    {
        var s = float.IsFinite(scale) && scale > 0f ? scale : 1f;
        return columnWidthPx - ScrollGutterUnits * s;
    }

    /// <summary>Fits a <paramref name="frameWidth"/> x <paramref name="frameHeight"/> frame into
    /// <paramref name="maxWidthPx"/> and a bounded share of <paramref name="panelHeightPx"/> without distortion.</summary>
    public static (float Width, float Height) Fit(int frameWidth, int frameHeight, float maxWidthPx, float panelHeightPx, float scale)
    {
        if (frameWidth <= 0 || frameHeight <= 0 || !(maxWidthPx > 0) || !float.IsFinite(maxWidthPx)) return (0f, 0f);
        var s = float.IsFinite(scale) && scale > 0f ? scale : 1f;
        var maxHPx = panelHeightPx > 0 && float.IsFinite(panelHeightPx)
            ? MathF.Min(panelHeightPx * 0.6f, MathF.Min(MaxHeightUnits * s, MathF.Max(MinHeightBudgetUnits * s, panelHeightPx * MaxPanelHeightShare)))
            : MaxHeightUnits * s;
        var k = MathF.Min(maxWidthPx / frameWidth, maxHPx / frameHeight);
        k = MathF.Min(k, MaxUpscale * MathF.Max(s, 0.5f));
        if (!(k > 0f) || !float.IsFinite(k)) return (0f, 0f);
        return (frameWidth * k, frameHeight * k);
    }

    /// <summary>Whether a preview box at [<paramref name="previewY"/>, <paramref name="previewY"/> + <paramref name="previewHeight"/>]
    /// intersects the inspector scroll viewport.</summary>
    public static bool IsVisible(float previewY, float previewHeight, float viewTop, float viewHeight)
    {
        if (!(previewHeight > 0f)) return false;
        if (!(viewHeight > 0f)) return true;
        return previewY + previewHeight > viewTop && previewY < viewTop + viewHeight;
    }
}

/// <summary>Hover/focus arbitration for swatch and item-slot choice tiles (mirrors native <c>DropdownBrowse</c>):
/// keyboard/controller focus changes beat a stationary pointer, while intentional pointer motion takes over immediately
/// and leaving all tiles falls back to focus or none.</summary>
internal sealed class SettingPreviewTileBrowse
{
    private enum Source { None, Hover, Focus }

    private string? _fieldKey;
    private Source _source;
    private int _lastHover = -1;
    private int _lastFocus = -1;

    public int Step(string fieldKey, int hovered, int focused, bool pointerMoved, int count)
    {
        if (hovered < 0 || hovered >= count) hovered = -1;
        if (focused < 0 || focused >= count) focused = -1;
        var appearing = !string.Equals(_fieldKey, fieldKey, StringComparison.Ordinal);
        if (appearing)
        {
            _fieldKey = fieldKey;
            _source = Source.None;
            if (focused >= 0) _source = Source.Focus;
            else if (pointerMoved && hovered >= 0) _source = Source.Hover;
            _lastHover = hovered;
            _lastFocus = focused;
            return _source == Source.Focus ? focused : _source == Source.Hover ? hovered : -1;
        }
        var focusChanged = focused != _lastFocus;
        var hoverChanged = hovered != _lastHover;
        if (focusChanged && focused >= 0)
            _source = Source.Focus;
        else if (pointerMoved && hovered >= 0)
            _source = Source.Hover;
        else if (_source == Source.Hover && hovered < 0)
            _source = focused >= 0 ? Source.Focus : Source.None;
        else if (_source == Source.Focus && focused < 0)
            _source = pointerMoved && hovered >= 0 ? Source.Hover : Source.None;
        else if (_source == Source.None)
        {
            if (focused >= 0) _source = Source.Focus;
            else if (hoverChanged && hovered >= 0 && pointerMoved) _source = Source.Hover;
        }
        _lastHover = hovered;
        _lastFocus = focused;
        return _source == Source.Focus ? focused : _source == Source.Hover ? hovered : -1;
    }

    public void Reset()
    {
        _fieldKey = null;
        _source = Source.None;
        _lastHover = -1;
        _lastFocus = -1;
    }
}

/// <summary>A ready-to-draw setting preview image and its validated sheet geometry.</summary>
internal readonly record struct SettingPreviewReady(UiImage Image, SettingPreviewSheet Sheet);

/// <summary>Bounded off-render-thread PNG reader and render-thread <see cref="UiImage"/> LRU cache for Settings previews.
/// Never reads files on the render thread, never displays a previous choice while another choice loads, discards stale
/// completions on owner/field/close/retire changes, logs each bad asset once, and explicitly frees every GPU handle on
/// eviction, close, owner switch and mod unload/reload.</summary>
internal sealed class SettingPreviewCache
{
    public const int MaxFileBytes = 32 * 1024 * 1024;
    public const int MaxDimension = 4096;
    public const int MaxInFlight = 2;
    public const int MaxCachedImages = 16;
    private const int MaxDiagnostics = 256;

    private readonly record struct AssetKey(SettingPreviewOwner Owner, string Path);
    private readonly record struct SheetKey(SettingPreviewOwner Owner, string FieldKey, ConfigPreview Preview);
    private readonly record struct WarnKey(SettingPreviewOwner Owner, string Suffix);

    private struct ReadyEntry
    {
        public UiImage Image;
        public long LastUsed;
    }

    private sealed record PendingUpload(AssetKey Key, long Epoch, byte[] Bytes, int Width, int Height);

    private readonly object _gate = new();
    private readonly Dictionary<AssetKey, ReadyEntry> _ready = new();
    private readonly HashSet<AssetKey> _inFlight = new();
    private readonly HashSet<AssetKey> _failed = new();
    private readonly HashSet<SheetKey> _badSheets = new();
    private readonly HashSet<WarnKey> _warned = new();
    private readonly Func<byte[], UiImage?> _decode;
    private readonly bool _usesDefaultDecode;
    private readonly Action<UiImage> _release;
    private readonly Action<Action> _schedule;

    private long _epoch;
    private long _useSeq;
    private AssetKey? _wantedKey;
    private PendingUpload? _pendingUpload;

    public SettingPreviewCache(Func<byte[], UiImage?>? decode = null, Action<UiImage>? release = null, Action<Action>? schedule = null,
        bool register = true)
    {
        _usesDefaultDecode = decode is null;
        _decode = decode ?? DecodeImage;
        _release = release ?? ReleaseImage;
        _schedule = schedule ?? ScheduleBackground;
        if (register) SettingPreviewStore.Register(this);
    }

    private static void ScheduleBackground(Action work) => Task.Run(work);

    internal int ActiveHandleCount { get { lock (_gate) return _ready.Count; } }
    internal int InFlightCount { get { lock (_gate) return _inFlight.Count; } }

    /// <summary>Render thread: resolves <paramref name="preview"/> for <paramref name="owner"/> without blocking on disk I/O.
    /// Returns true only when the requested preview's image is uploaded and sheet-validated; returns false while loading,
    /// when missing/invalid, or when <paramref name="preview"/> is null (never returns a previous choice's texture).</summary>
    public bool TryGet(SettingPreviewOwner? owner, string fieldKey, ConfigPreview? preview, out SettingPreviewReady ready)
    {
        ready = default;
        if (owner is null || owner.Files is null || preview is null || (_usesDefaultDecode && !UiNative.HasGameUi))
        {
            lock (_gate)
            {
                _wantedKey = null;
                _pendingUpload = null;
            }
            return false;
        }
        var path = ConfigSchema.PreviewPath(preview.Path);
        if (path is null)
        {
            WarnOnce(owner, $"path:{fieldKey}:{preview.Path}",
                $"setting preview '{fieldKey}': \"{preview.Path}\" is not a valid mod-relative .png path; preview ignored");
            lock (_gate)
            {
                _wantedKey = null;
                _pendingUpload = null;
            }
            return false;
        }

        var key = new AssetKey(owner, path);
        var sheetKey = new SheetKey(owner, fieldKey, preview);
        PendingUpload? upload = null;
        UiImage? existing = null;
        var shouldStart = false;
        long startEpoch = 0;

        lock (_gate)
        {
            _wantedKey = key;
            if (_pendingUpload is { } pending)
            {
                if (pending.Epoch == _epoch && Equals(pending.Key, key))
                {
                    upload = pending;
                    _pendingUpload = null;
                }
                else
                {
                    _pendingUpload = null;
                }
            }
            if (upload is null && _ready.TryGetValue(key, out var hit))
            {
                if (hit.Image.Handle != 0)
                {
                    hit.LastUsed = ++_useSeq;
                    _ready[key] = hit;
                    existing = hit.Image;
                }
                else
                {
                    _ready.Remove(key);
                }
            }
            if (upload is null && existing is null && !_failed.Contains(key) && !_badSheets.Contains(sheetKey) &&
                !_inFlight.Contains(key) && _inFlight.Count < MaxInFlight)
            {
                _inFlight.Add(key);
                startEpoch = _epoch;
                shouldStart = true;
            }
        }

        if (existing is not null)
        {
            if (SettingPreviewSheet.TryCreate(preview, existing.Width, existing.Height, out var sheet, out var err))
            {
                ready = new SettingPreviewReady(existing, sheet);
                return true;
            }
            RememberBadSheet(sheetKey, owner, fieldKey, path, err);
            return false;
        }

        if (upload is not null)
        {
            if (!SettingPreviewSheet.TryCreate(preview, upload.Width, upload.Height, out var preSheet, out var preErr))
            {
                RememberBadSheet(sheetKey, owner, fieldKey, path, preErr);
                return false;
            }
            UiImage? img;
            string? decodeError = null;
            try { img = _decode(upload.Bytes); }
            catch (Exception e) when (e is not OutOfMemoryException) { img = null; decodeError = $"failed to load image ({e.Message})"; }
            if (img is null || img.Handle == 0)
            {
                MarkFailed(key, owner, fieldKey, path, decodeError ?? "overlay could not decode PNG");
                return false;
            }
            if (!SettingPreviewSheet.TryCreate(preview, img.Width, img.Height, out var finalSheet, out var finalErr))
            {
                _release(img);
                RememberBadSheet(sheetKey, owner, fieldKey, path, finalErr);
                return false;
            }
            UiImage? evicted = null;
            var keep = false;
            lock (_gate)
            {
                if (upload.Epoch == _epoch && Equals(_wantedKey, key))
                {
                    keep = true;
                    if (_ready.TryGetValue(key, out var old)) evicted = old.Image;
                    else if (_ready.Count >= MaxCachedImages) evicted = EvictOldestLocked();
                    _ready[key] = new ReadyEntry { Image = img, LastUsed = ++_useSeq };
                }
            }
            if (evicted is not null) _release(evicted);
            if (!keep)
            {
                _release(img);
                return false;
            }
            ready = new SettingPreviewReady(img, finalSheet);
            return true;
        }

        if (shouldStart)
        {
            var files = owner.Files;
            _schedule(() => LoadWorker(key, fieldKey, startEpoch, files));
        }
        return false;
    }

    /// <summary>Releases every cached GPU handle and invalidates in-flight loads (Settings closed, hidden, reset, or
    /// switched to another owner).</summary>
    public void ReleaseAll()
    {
        List<UiImage>? toFree = null;
        lock (_gate)
        {
            _epoch++;
            _wantedKey = null;
            _pendingUpload = null;
            if (_ready.Count > 0)
            {
                toFree = new List<UiImage>(_ready.Count);
                foreach (var entry in _ready.Values) toFree.Add(entry.Image);
                _ready.Clear();
            }
        }
        if (toFree is not null)
            foreach (var img in toFree)
                _release(img);
    }

    /// <summary>Releases all cached GPU handles and diagnostic/failure memory belonging to a retiring mod so unloading or
    /// hot-reloading with the same mod ID starts completely fresh.</summary>
    public void Retire(ModContext mod)
    {
        List<UiImage>? toFree = null;
        lock (_gate)
        {
            var bumpEpoch = false;
            if (_wantedKey is { } wk && ReferenceEquals(wk.Owner.Mod, mod))
            {
                bumpEpoch = true;
                _wantedKey = null;
                _pendingUpload = null;
            }
            else if (_pendingUpload is { } pu && ReferenceEquals(pu.Key.Owner.Mod, mod))
            {
                bumpEpoch = true;
                _pendingUpload = null;
            }
            if (!bumpEpoch && _inFlight.Any(k => ReferenceEquals(k.Owner.Mod, mod)))
                bumpEpoch = true;
            if (bumpEpoch) _epoch++;
            foreach (var kv in _ready.Where(kv => ReferenceEquals(kv.Key.Owner.Mod, mod)).ToArray())
            {
                (toFree ??= []).Add(kv.Value.Image);
                _ready.Remove(kv.Key);
            }
            _failed.RemoveWhere(k => ReferenceEquals(k.Owner.Mod, mod));
            _badSheets.RemoveWhere(k => ReferenceEquals(k.Owner.Mod, mod));
            _warned.RemoveWhere(k => ReferenceEquals(k.Owner.Mod, mod));
        }
        if (toFree is not null)
            foreach (var img in toFree)
                _release(img);
    }

    private void LoadWorker(AssetKey key, string fieldKey, long epoch, ModFiles files)
    {
        var ok = false;
        byte[]? bytes = null;
        int width = 0, height = 0;
        string? error = null;
        var shouldWarn = false;
        try
        {
            ok = ReadAndValidatePng(files, key.Path, out bytes, out width, out height, out error);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            ok = false;
            error = e.Message;
        }
        finally
        {
            lock (_gate)
            {
                _inFlight.Remove(key);
                if (epoch == _epoch && Equals(_wantedKey, key))
                {
                    if (ok)
                    {
                        _pendingUpload = new PendingUpload(key, epoch, bytes!, width, height);
                    }
                    else
                    {
                        if (_failed.Count >= MaxDiagnostics) _failed.Clear();
                        _failed.Add(key);
                        shouldWarn = true;
                    }
                }
            }
        }
        if (shouldWarn)
            WarnOnce(key.Owner, $"load:{key.Path}", $"setting preview '{fieldKey}' ({key.Path}): {error ?? "cannot load PNG"}; preview ignored");
    }

    private static bool ReadAndValidatePng(ModFiles files, string path, out byte[]? bytes, out int width, out int height, out string? error)
    {
        bytes = null;
        width = height = 0;
        error = null;
        try
        {
            using var stream = files.Open(path);
            if (stream.CanSeek && stream.Length > MaxFileBytes)
            {
                error = $"file exceeds {MaxFileBytes / (1024 * 1024)} MiB preview limit";
                return false;
            }
            var initialCapacity = stream.CanSeek && stream.Length > 0 ? (int)Math.Min(stream.Length, 1024 * 1024) : 0;
            using var ms = new MemoryStream(initialCapacity);
            var buf = new byte[64 * 1024];
            long total = 0;
            int n;
            while ((n = stream.Read(buf, 0, buf.Length)) > 0)
            {
                total += n;
                if (total > MaxFileBytes)
                {
                    error = $"file exceeds {MaxFileBytes / (1024 * 1024)} MiB preview limit";
                    return false;
                }
                ms.Write(buf, 0, n);
            }
            var data = ms.ToArray();
            if (ModIcons.PngSize(data) is not var (w, h))
            {
                error = "not a valid PNG image";
                return false;
            }
            if (w > MaxDimension || h > MaxDimension)
            {
                error = $"PNG dimensions {w}x{h} exceed {MaxDimension}x{MaxDimension} limit";
                return false;
            }
            if (!ModIcons.InflatesWithinSize(data, w, h))
            {
                error = "PNG image data expands past safe bounds";
                return false;
            }
            bytes = data;
            width = w;
            height = h;
            return true;
        }
        catch (FileNotFoundException)
        {
            error = "file not found in mod files";
            return false;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = e.Message;
            return false;
        }
    }

    private UiImage? EvictOldestLocked()
    {
        AssetKey? oldestKey = null;
        var oldestTick = long.MaxValue;
        foreach (var kv in _ready)
        {
            if (kv.Value.LastUsed < oldestTick)
            {
                oldestTick = kv.Value.LastUsed;
                oldestKey = kv.Key;
            }
        }
        if (oldestKey is not { } k) return null;
        var img = _ready[k].Image;
        _ready.Remove(k);
        return img;
    }

    private void MarkFailed(AssetKey key, SettingPreviewOwner owner, string fieldKey, string path, string reason)
    {
        lock (_gate)
        {
            if (_failed.Count >= MaxDiagnostics) _failed.Clear();
            _failed.Add(key);
        }
        WarnOnce(owner, $"load:{path}", $"setting preview '{fieldKey}' ({path}): {reason}; preview ignored");
    }

    private void RememberBadSheet(SheetKey sheetKey, SettingPreviewOwner owner, string fieldKey, string path, string? err)
    {
        lock (_gate)
        {
            if (_badSheets.Count >= MaxDiagnostics) _badSheets.Clear();
            _badSheets.Add(sheetKey);
        }
        WarnOnce(owner, $"sheet:{fieldKey}:{path}:{sheetKey.Preview}",
            $"setting preview '{fieldKey}' ({path}): {err ?? "invalid sprite-sheet bounds"}; preview ignored");
    }

    private void WarnOnce(SettingPreviewOwner owner, string suffix, string message)
    {
        var fullKey = new WarnKey(owner, suffix);
        lock (_gate)
        {
            if (_warned.Count >= MaxDiagnostics) _warned.Clear();
            if (!_warned.Add(fullKey)) return;
        }
        try { owner.Warn(message); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    private static UiImage? DecodeImage(byte[] png)
    {
        if (!UiNative.HasGameUi) return null;
        using var noModFlow = ModAttribution.WithoutModFlow();
        var saved = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // Kiln's cache owns explicit lifetime via Free()
        UiImage? img;
        try { img = Ui.LoadImage(png); }
        finally { ModContext.CurrentMod = saved; }
        if (img is not null) img.KilnOwned = true;
        return img;
    }

    private static void ReleaseImage(UiImage img) => img.Free();
}

/// <summary>Tracks live <see cref="SettingPreviewCache"/> instances weakly so <see cref="UiEngine.Retire"/> releases
/// handles for unloaded or hot-reloaded mods.</summary>
internal static class SettingPreviewStore
{
    private static readonly object Lock = new();
    private static readonly List<WeakReference<SettingPreviewCache>> Caches = new();

    public static void Register(SettingPreviewCache cache)
    {
        lock (Lock)
        {
            Caches.RemoveAll(r => !r.TryGetTarget(out _));
            Caches.Add(new WeakReference<SettingPreviewCache>(cache));
        }
    }

    public static void Retire(ModContext mod)
    {
        List<SettingPreviewCache> live = [];
        lock (Lock)
        {
            for (var i = Caches.Count - 1; i >= 0; i--)
            {
                if (Caches[i].TryGetTarget(out var c)) live.Add(c);
                else Caches.RemoveAt(i);
            }
        }
        foreach (var c in live) c.Retire(mod);
    }
}
