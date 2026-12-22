// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>A character preview's state. Since 0.2.0-dev.32.2.</summary>
public enum UiCharacterPreviewState
{
    /// <summary>Waiting for a completed frame or the character's model. Since 0.2.0-dev.32.2.</summary>
    Waiting = 0,
    /// <summary>A completed frame is available. Since 0.2.0-dev.32.2.</summary>
    Ready = 1,
    /// <summary>Released, or the subject or client binding changed. Never rebinds. Since 0.2.0-dev.32.2.</summary>
    Ended = 2,
    /// <summary>The backend failed; Detail explains why. Terminal. Since 0.2.0-dev.32.2.</summary>
    Failed = 3,
    /// <summary>The backend or requested subject is unavailable. See Detail. Since 0.2.0-dev.32.2.</summary>
    Unavailable = 4,
}

/// <summary>A disposable character preview for Kiln UI/render callbacks, bound to the current client session and
/// local player. It never rebinds after a world/player change. Kiln renders the selected character into its own picture
/// inside the game's frame and Kiln's overlay draws it with <c>UiDraw.CharacterPreview(preview)</c> and
/// <c>RenderDraw.CharacterPreview(preview, x0, y0, x1, y1)</c> once <see cref="Ui.CharacterPreviewCapability"/> is available; until a frame is ready (<see cref="State"/> is not Ready)
/// drawing it draws nothing. Where there is no backend (a dedicated server, another game build) its state is Unavailable
/// and <see cref="Detail"/> says why. Mod unload disposes it. Since 0.2.0-dev.32.2.</summary>
public sealed unsafe class UiCharacterPreview : IDisposable
{
    private readonly object _lock = new();
    private readonly PreviewNative.Table* _table;
    private ulong _handle;
    private PreviewNative.Info _info;
    private string _detail;
    private float _rotation;
    private bool _disposed;
    private bool _late;  // a late call's (OfUnloadedMod): Ended for good, its members take their values and never throw for it
    internal ModContext? Owner { get; }
    internal bool Disposed => Volatile.Read(ref _disposed);

    internal UiCharacterPreview(PreviewNative.Table* table, ulong handle, int width, int height, ModContext? owner,
        string detail = PreviewNative.NoBackend, EntityId? subject = null)
    {
        Subject = subject;
        _table = table; _handle = handle; Owner = owner; _detail = detail;
        _info = new() { Size = (uint)sizeof(PreviewNative.Info), State = (uint)UiCharacterPreviewState.Unavailable,
            Reason = 1, Width = (uint)width, Height = (uint)height };
    }

    /// <summary>A late call's preview (since 1.0): Ended with reason 4 (owner revoked), as the unload ends a preview it made;
    /// no native preview, never drawn, not kept. It stays so through every later member: <see cref="Rotation"/> and
    /// <see cref="Resize"/> keep the value and never throw for its state (before 1.0 a late call got a preview Kiln kept,
    /// whose rotation and size could be set), and <see cref="Dispose"/> keeps its reason and detail.</summary>
    internal static UiCharacterPreview OfUnloadedMod(int width, int height, EntityId? subject)
    {
        var p = new UiCharacterPreview(null, 0, width, height, null, UiModCalls.Unloaded, subject);
        p._info.State = (uint)UiCharacterPreviewState.Ended;
        p._info.Reason = 4;
        p._late = true;
        return p;
    }
    private PreviewNative.Info Read()
    {
        lock (_lock)
        {
            Refresh();
            return _info;
        }
    }
    private void Refresh()
    {
        if (_handle == 0 || _disposed || _table == null) return;
        PreviewNative.Info info = default; info.Size = (uint)sizeof(PreviewNative.Info);
        var rc = _table->GetInfo(_handle, &info);
        if (rc == 0) { _info = info; _detail = PreviewNative.DetailOf(in info); }
        else
        {
            _info.State = (uint)UiCharacterPreviewState.Ended;
            _info.Reason = 4;
            _detail = "the preview's native record is no longer available";
        }
    }
    /// <summary>The requested client entity, or null for a local preview. Kept even after disposal.
    /// Since 0.2.0-dev.33.7.</summary>
    public EntityId? Subject { get; }
    /// <summary>A nonempty label for the chosen subject. It does not look up a name on the render thread.
    /// Since 0.2.0-dev.33.3.</summary>
    public string DisplayName => Subject is { } id ? $"Character preview of entity {id.Value}" : "Local character preview";
    /// <summary>The current state, also after disposal. Since 0.2.0-dev.32.2.</summary>
    public UiCharacterPreviewState State => (UiCharacterPreviewState)Read().State;
    /// <summary>Native reason code (0 none, 1 no backend, 2 released, 3 binding changed, 4 owner revoked, 5 backend failed).
    /// Since 0.2.0-dev.32.2.</summary>
    public uint Reason => Read().Reason;
    /// <summary>A non-null diagnostic; empty when nothing is wrong. Since 0.2.0-dev.32.2.</summary>
    public string Detail { get { lock (_lock) { Refresh(); return _detail; } } }
    /// <summary>The latest requested width in pixels, 1..4096. Since 0.2.0-dev.32.2.</summary>
    public int Width => (int)Read().Width;
    /// <summary>The latest requested height in pixels, 1..4096. Since 0.2.0-dev.32.2.</summary>
    public int Height => (int)Read().Height;
    /// <summary>The last completed backend frame; 0 before a frame exists. Since 0.2.0-dev.32.2.</summary>
    public ulong Frame => Read().Frame;
    /// <summary>The client session this preview was created in; never rebinds. Since 0.2.0-dev.32.2.</summary>
    public ulong Session => Read().Session;
    /// <summary>The character's yaw rotation in radians (0 = default front-facing view). Any finite float is accepted;
    /// setting a new value updates the next rendered frame without dropping <see cref="UiCharacterPreviewState.Ready"/>.
    /// On an older native runtime without rotation support, setting keeps the value in memory. Any thread.
    /// Since 0.2.0-dev.32.30.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is NaN or infinity.</exception>
    /// <exception cref="ObjectDisposedException">The preview was disposed.</exception>
    /// <exception cref="InvalidOperationException">The preview has ended or failed (not one a late call got: it keeps the
    /// value).</exception>
    public float Rotation
    {
        get { lock (_lock) return _rotation; }
        set
        {
            if (!float.IsFinite(value))
                throw new ArgumentOutOfRangeException(nameof(value), value, "preview rotation must be finite");
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                Refresh();
                if (_late)
                {
                    _rotation = value;
                    return;
                }
                if (_info.State is (uint)UiCharacterPreviewState.Ended or (uint)UiCharacterPreviewState.Failed)
                    throw new InvalidOperationException("the character preview has ended or failed");
                if (_handle != 0 && PreviewNative.TrySetRotation(_table, _handle, value) is int rc && rc != 0)
                    throw new InvalidOperationException("the character preview rotation could not be set");
                _rotation = value;
            }
        }
    }

    /// <summary>Queues a size (each dimension 1..4096). Last size wins at the next safe backend tick; an ended/failed
    /// handle cannot be resized (one a late call got keeps the size, since 1.0). Any thread. Since 0.2.0-dev.32.2.</summary>
    public void Resize(int width, int height)
    {
        ValidateSize(width, height);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Refresh();
            if (!_late && _info.State is (uint)UiCharacterPreviewState.Ended or (uint)UiCharacterPreviewState.Failed)
                throw new InvalidOperationException("the character preview has ended or failed");
            if (_handle != 0 && _table != null && _table->Resize(_handle, (uint)width, (uint)height) != 0)
                throw new InvalidOperationException("the character preview could not be resized");
            _info.Width = (uint)width; _info.Height = (uint)height;
        }
    }
    internal static void ValidateSize(int width, int height)
    {
        if (width is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(width), width, "preview width is 1..4096");
        if (height is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(height), height, "preview height is 1..4096");
    }
    internal ulong ImageHandle
    {
        get
        {
            lock (_lock)
            {
                if (_disposed || _handle == 0 || _table == null) return 0;
                ulong image = 0;
                return _table->Image(_handle, &image) == 0 ? image : 0;
            }
        }
    }
    /// <summary>Ends the handle immediately; backend resources retire only when their last use completes. Idempotent,
    /// any thread; also called on mod unload. Since 0.2.0-dev.32.2.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            Refresh();
            _disposed = true;
            if (_handle != 0 && _table != null) _table->Release(_handle);
            _handle = 0;
            if (_late) return;  // a late call's: Ended, reason 4, "the mod has unloaded" stay
            _info.State = (uint)UiCharacterPreviewState.Ended; _info.Reason = 2;
            _detail = "the preview was released";
        }
    }
}

public static unsafe partial class Ui
{
    /// <summary>The local-character preview's capability: available on a game client whose build has every engine site
    /// the preview needs once Kiln's overlay draws with Vulkan on the game's device; pending before that, unavailable with
    /// the reason otherwise (<see cref="Capabilities.Why"/>). Table presence alone is not availability.
    /// Since 0.2.0-dev.32.2.</summary>
    public const string CharacterPreviewCapability = "ui.character_preview";

    /// <summary>Creates a session/local-player-bound character preview (each dimension 1..4096). On a dedicated server,
    /// older runtime or contract-only build returns an Unavailable preview, never an engine pointer. Drawing it draws
    /// nothing until a backend produces a frame. Dispose it when finished; mod unload also disposes it. Create, resize,
    /// inspect and dispose may be called on any thread; engine work belongs to the backend's main-loop stage. A late call
    /// (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) gets a preview that has already
    /// Ended, with reason 4 (owner revoked) and the detail "the mod has unloaded" (since 1.0). Since 0.2.0-dev.32.2.</summary>
    public static UiCharacterPreview CreateCharacterPreview(int width, int height) => CreatePreview(null, width, height);

    /// <summary>Client support for previews of equipped characters. A particular entity still needs to be present
    /// in the client's equipment renderer. Since 0.2.0-dev.33.7.</summary>
    public const string CharacterPreviewEntityCapability = "ui.character_preview.entity";

    /// <summary>Preview a live client entity with its resolved equipment. Entities without an equipped character
    /// model (such as fixed-model villagers, props or non-character entities), missing subjects, servers and older
    /// runtimes return an <see cref="UiCharacterPreviewState.Unavailable"/> preview immediately. Equipped characters
    /// wait until the client resolves their gear and never fall back to the local player. An incompatible model
    /// skeleton causes <see cref="UiCharacterPreviewState.Failed"/>. A despawn, reused id, changed generation
    /// or template, loss of equipment components, or changed client binding ends the preview.
    /// Each dimension must be 1..4096. Dispose when finished. A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload)
    /// gets a preview that has already Ended, with reason 4 (owner revoked) and the detail "the mod has unloaded" (since 1.0).
    /// Since 0.2.0-dev.33.7.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The entity id is zero or a dimension is outside 1..4096.</exception>
    public static UiCharacterPreview CreateEntityPreview(EntityId subject, int width, int height)
    {
        if (subject.Value == 0) throw new ArgumentOutOfRangeException(nameof(subject), "a live client entity is required");
        return CreatePreview(subject, width, height);
    }

    private static UiCharacterPreview CreatePreview(EntityId? subject, int width, int height)
    {
        UiCharacterPreview.ValidateSize(width, height);
        // a late call: an Ended preview (owner revoked) Kiln does not keep, not even as Kiln's own
        if (!UiModCalls.TryCaller(subject is null ? "Ui.CreateCharacterPreview" : "Ui.CreateEntityPreview", out var owner))
            return UiCharacterPreview.OfUnloadedMod(width, height, subject);
        UiModCalls.RequireAlive(owner);
        UiCaps.Rows.Ensure();
        var table = PreviewNative.T;
        ulong handle = 0;
        var detail = PreviewNative.NoBackend;
        if (subject.HasValue && !PreviewNative.HasEntity(table))
            detail = "this runtime has no equipped character preview service";
        else if (table != null)
        {
            var id = UiModCalls.OwnerId(owner);
            var rc = subject is { } entity
                ? ((PreviewNative.EntityTable*)table)->CreateEntity(id, entity.Value, (uint)width, (uint)height, &handle)
                : table->Create(id, (uint)width, (uint)height, &handle);
            if (rc == 6)
            {
                UiModCalls.Refuse(owner);
                return UiCharacterPreview.OfUnloadedMod(width, height, subject);
            }
            if (rc != 0 || handle == 0)
            {
                handle = 0;
                detail = subject is { } missing
                    ? rc switch
                    {
                        2 => $"preview unavailable because client entity {missing.Value} was not found",
                        3 => $"preview unavailable for entity {missing.Value}. Check the client world, the preview service and the character's equipped model.",
                        _ => $"the equipped preview or client entity is unavailable (result {rc})",
                    }
                    : $"kiln.preview could not create a preview (result {rc})";
            }
        }
        var preview = new UiCharacterPreview(table, handle, width, height, owner, detail, subject);
        UiEngine.TrackPreview(preview);
        return preview;
    }
}
