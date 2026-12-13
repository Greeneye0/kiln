// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>A character preview's state. Since 0.2.0-dev.32.2.</summary>
public enum UiCharacterPreviewState
{
    /// <summary>Waiting for the backend's first completed frame. Since 0.2.0-dev.32.2.</summary>
    Waiting = 0,
    /// <summary>A completed frame is available. Since 0.2.0-dev.32.2.</summary>
    Ready = 1,
    /// <summary>Released, or its session/world/player changed. Terminal; never rebinds. Since 0.2.0-dev.32.2.</summary>
    Ended = 2,
    /// <summary>The backend failed; Detail explains why. Terminal. Since 0.2.0-dev.32.2.</summary>
    Failed = 3,
    /// <summary>No backend on this build or side. Since 0.2.0-dev.32.2.</summary>
    Unavailable = 4,
}

/// <summary>A disposable local-character preview for Kiln UI/render callbacks, bound to the current client session and
/// local player. It never rebinds after a world/player change. Kiln renders the player's character into its own picture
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
    internal ModContext? Owner { get; }
    internal bool Disposed => Volatile.Read(ref _disposed);

    private readonly bool _local;

    internal UiCharacterPreview(PreviewNative.Table* table, ulong handle, int width, int height, ModContext? owner,
        string detail = PreviewNative.NoBackend, EntityId subject = default, bool local = true)
    {
        _table = table; _handle = handle; Owner = owner; _detail = detail; Subject = subject; _local = local;
        _info = new() { Size = (uint)sizeof(PreviewNative.Info), State = (uint)UiCharacterPreviewState.Unavailable,
            Reason = 1, Width = (uint)width, Height = (uint)height };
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
    /// <summary>The entity this preview shows, fixed at creation. For <see cref="Ui.CreateCharacterPreview(EntityId, int, int)"/>, the subject it was
    /// given. For <see cref="Ui.CreateCharacterPreview(int, int)"/>, the local player's entity when the preview was created, or
    /// <see cref="EntityId.None"/> where Kiln can't tell. Since 0.2.0-dev.33.</summary>
    public EntityId Subject { get; }
    /// <summary>A readable name, never null or empty: "Local character preview", or "Character preview of entity 1234" for another
    /// entity. Since 0.2.0-dev.33.</summary>
    public string DisplayName => _local ? "Local character preview" : $"Character preview of entity {Subject.Value}";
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
    /// <exception cref="InvalidOperationException">The preview has ended or failed.</exception>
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
                if (_info.State is (uint)UiCharacterPreviewState.Ended or (uint)UiCharacterPreviewState.Failed)
                    throw new InvalidOperationException("the character preview has ended or failed");
                if (_handle != 0 && PreviewNative.TrySetRotation(_table, _handle, value) is int rc && rc != 0)
                    throw new InvalidOperationException("the character preview rotation could not be set");
                _rotation = value;
            }
        }
    }

    /// <summary>Queues a size (each dimension 1..4096). Last size wins at the next safe backend tick; an ended/failed
    /// handle cannot be resized. Any thread. Since 0.2.0-dev.32.2.</summary>
    public void Resize(int width, int height)
    {
        ValidateSize(width, height);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Refresh();
            if (_info.State is (uint)UiCharacterPreviewState.Ended or (uint)UiCharacterPreviewState.Failed)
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
    /// inspect and dispose may be called on any thread; engine work belongs to the backend's main-loop stage.
    /// Since 0.2.0-dev.32.2.</summary>
    public static UiCharacterPreview CreateCharacterPreview(int width, int height)
    {
        UiCharacterPreview.ValidateSize(width, height);
        return CreateLocalPreview(width, height, LocalPlayer() ?? EntityId.None);
    }

    /// <summary>The capability of a preview of an entity other than the local player
    /// (<see cref="CreateCharacterPreview(EntityId, int, int)"/>): a villager or NPC drawn wearing its own visible gear. Off on this
    /// build (reason policy): Kiln has not yet proved where the game keeps another character's appearance, skeleton, dyes, hidden
    /// slots and equipment for its preview renderer, and it never copies an inventory or changes an actor to stage a picture.
    /// The local player's own entity is previewed under <see cref="CharacterPreviewCapability"/>. Since 0.2.0-dev.33.</summary>
    public const string CharacterPreviewEntityCapability = "ui.character_preview.entity";

    internal const string EntityPreviewOff = "ui.character_preview.entity is off: Kiln previews the local player's own character only; " +
        "another entity's appearance and equipment are not proved on this game build";

    /// <summary>Creates a preview of <paramref name="subject"/> wearing its visible gear (each dimension 1..4096), drawn as
    /// <see cref="CreateCharacterPreview(int, int)"/>'s is. For the local player's own entity this is the local-character preview
    /// (<see cref="CharacterPreviewCapability"/>), and it ends when that player or the session changes. For any other entity the preview is
    /// <see cref="UiCharacterPreviewState.Unavailable"/> while <see cref="CharacterPreviewEntityCapability"/> is off, and its
    /// <see cref="UiCharacterPreview.Detail"/> says so. It never shows another character in the local player's place. A dedicated
    /// server's preview is Unavailable too. Dispose it when finished; mod unload also disposes it. Any thread. Since 0.2.0-dev.33.</summary>
    /// <param name="subject">The entity to show: a player, villager or NPC in this client's world.</param>
    /// <param name="width">Pixels, 1..4096.</param>
    /// <param name="height">Pixels, 1..4096.</param>
    /// <exception cref="ArgumentException"><paramref name="subject"/> is <see cref="EntityId.None"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A dimension is outside 1..4096.</exception>
    public static UiCharacterPreview CreateCharacterPreview(EntityId subject, int width, int height)
    {
        UiCharacterPreview.ValidateSize(width, height);
        if (subject.IsNone) throw new ArgumentException("a preview of an entity needs an entity: EntityId.None names none", nameof(subject));
        if (LocalPlayer() == subject) return CreateLocalPreview(width, height, subject);
        var owner = UiModCalls.Caller;
        UiModCalls.RequireAlive(owner);
        UiCaps.Rows.Ensure();
        var preview = new UiCharacterPreview(null, 0, width, height, owner, EntityPreviewOff, subject, local: false);
        UiEngine.TrackPreview(preview);
        return preview;
    }

    // The local player's entity on this client, when kiln.client knows it. Tests replace it.
    internal static Func<EntityId?> LocalPlayer = static () => Client.HasLocalPlayer && !Client.LocalPlayer.IsNone ? Client.LocalPlayer : null;

    private static UiCharacterPreview CreateLocalPreview(int width, int height, EntityId subject)
    {
        var owner = UiModCalls.Caller;
        UiModCalls.RequireAlive(owner);
        UiCaps.Rows.Ensure();
        var table = PreviewNative.T;
        ulong handle = 0;
        var detail = PreviewNative.NoBackend;
        if (table != null)
        {
            var rc = table->Create(UiModCalls.OwnerId(owner), (uint)width, (uint)height, &handle);
            if (rc == 6) throw new InvalidOperationException("the mod is unloading");
            if (rc != 0 || handle == 0) detail = $"kiln.preview could not create a preview (result {rc})";
        }
        var preview = new UiCharacterPreview(table, handle, width, height, owner, detail, subject);
        UiEngine.TrackPreview(preview);
        return preview;
    }
}
