// SPDX-License-Identifier: MIT
// Lab probe for players.secondary-button (mod API 0.2.80 / 33.37):
// Observes PlayerStates.InputOf(session) across lab-agent's real Block press/release, then tests input-mode dispatch
// (KeyboardMouse: Block vs RangedCombatArm; Gamepad: RangedCombatArm vs Block) using reflected PlayerInput offsets.
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln;

namespace SecondaryBtnLab;

public sealed class SecondaryBtnLabMod : Mod
{
    private EntityId _player;
    private PlayerInputSession? _session;
    private ulong _lastSampleStep;
    private bool _sawPressed;
    private bool _sawReleased;
    private PlayerInputSample _lastSample;
    private int _freshCount;

    // Optional Pre injection used only during `secbtn modes`.
    private bool _injectActive;
    private int _digitalOffset;
    private int _modeOffset;
    private ulong _injectMask;
    private ulong _injectBits;
    private byte _injectMode;

    public override void OnLoad()
    {
        Commands.Register("secbtn", OnCommand,
            usage: "<start|check-down|check-up|modes>",
            description: "Probe PlayerInputButtons.SecondaryButton");
        Context.Tick.Pre += OnPre;
        Context.Tick.Post += OnPost;
    }

    public override void OnUnload()
    {
        Context.Tick.Pre -= OnPre;
        Context.Tick.Post -= OnPost;
        _injectActive = false;
    }

    private void Tell(string kind, JsonObject payload) =>
        Log.Info($"secondary-btn-lab: {kind} {payload.ToJsonString(new JsonSerializerOptions { WriteIndented = false })}");

    private void OnPre(in TickInfo tick)
    {
        if (!_injectActive || _player.IsNone) return;
        if (World.ReadBytes(_player, "PlayerInput") is not { } bytes) return;
        if (_digitalOffset + 8 > bytes.Length || _modeOffset + 1 > bytes.Length) return;
        var held = BitConverter.ToUInt64(bytes, _digitalOffset);
        World.WriteRaw(_player, "PlayerInput", _digitalOffset, (held & ~_injectMask) | _injectBits);
        World.WriteRaw(_player, "PlayerInput", _modeOffset, _injectMode);
    }

    private void OnPost(in TickInfo tick)
    {
        if (_session is not { } s) return;
        var sample = PlayerStates.InputOf(s);
        _lastSample = sample;
        if (sample.Status != PlayerInputStatus.Fresh) return;
        if (sample.SampleStep != 0 && sample.SampleStep != _lastSampleStep)
        {
            _lastSampleStep = sample.SampleStep;
            _freshCount++;
            if (sample.Pressed.HasFlag(PlayerInputButtons.SecondaryButton)) _sawPressed = true;
            if (sample.Released.HasFlag(PlayerInputButtons.SecondaryButton)) _sawReleased = true;
        }
    }

    private static EntityId ResolvePlayer(CommandContext ctx)
    {
        if (ctx.Source.IsPlayer && !ctx.Source.Player.IsNone) return ctx.Source.Player;
        foreach (var p in Players.All)
            if (p.InGame && !p.Entity.IsNone) return p.Entity;
        return EntityId.None;
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private void OnCommand(CommandContext ctx)
    {
        var verb = ctx.Args.Count > 0 ? ctx.Args[0].ToLowerInvariant() : "";
        switch (verb)
        {
            case "start":
                HandleStart(ctx);
                break;
            case "check-down":
                HandleCheckDown(ctx);
                break;
            case "check-up":
                HandleCheckUp(ctx);
                break;
            case "modes":
                _ = HandleModes(ctx);
                break;
            default:
                Log.Info($"secondary-btn-lab: FAILED unknown verb '{verb}'");
                break;
        }
    }

    private void HandleStart(CommandContext ctx)
    {
        _player = ResolvePlayer(ctx);
        _session = _player.IsNone ? null : PlayerStates.InputSessionOf(_player);
        _lastSampleStep = 0;
        _sawPressed = false;
        _sawReleased = false;
        _freshCount = 0;
        var sample = _session is { } s ? PlayerStates.InputOf(s) : default;
        _lastSample = sample;
        if (sample.SampleStep != 0) _lastSampleStep = sample.SampleStep;

        Tell("START", new JsonObject
        {
            ["has_field_cap"] = PlayerStates.InputFields.HasFlag(PlayerInputFields.SecondaryButton),
            ["session_ok"] = _session is not null,
            ["status"] = sample.Status.ToString(),
            ["source"] = sample.Source.ToString(),
            ["sample_has_field"] = sample.Fields.HasFlag(PlayerInputFields.SecondaryButton),
            ["held"] = sample.Held.HasFlag(PlayerInputButtons.SecondaryButton),
        });
        Log.Info("secondary-btn-lab: DONE");
    }

    private void HandleCheckDown(CommandContext ctx)
    {
        var held = _lastSample.Held.HasFlag(PlayerInputButtons.SecondaryButton);
        var blocking = !_player.IsNone && PlayerStates.Is(_player, PlayerStateId.Blocking);
        Tell("BLOCK_DOWN", new JsonObject
        {
            ["saw_pressed"] = _sawPressed,
            ["held"] = held,
            ["blocking"] = blocking,
            ["status"] = _lastSample.Status.ToString(),
        });
        _sawReleased = false;
        Log.Info("secondary-btn-lab: DONE");
    }

    private void HandleCheckUp(CommandContext ctx)
    {
        var held = _lastSample.Held.HasFlag(PlayerInputButtons.SecondaryButton);
        var blocking = !_player.IsNone && PlayerStates.Is(_player, PlayerStateId.Blocking);
        Tell("BLOCK_UP", new JsonObject
        {
            ["saw_released"] = _sawReleased,
            ["held"] = held,
            ["blocking"] = blocking,
            ["status"] = _lastSample.Status.ToString(),
        });
        Log.Info("secondary-btn-lab: DONE");
    }

    private async Task HandleModes(CommandContext ctx)
    {
        try
        {
            if (_session is null || _player.IsNone)
            {
                Log.Info("secondary-btn-lab: FAILED no active session");
                return;
            }
            var inputType = GameTypes.Find("PlayerInput");
            var clientField = inputType?.Field("fromClient");
            var digitalField = clientField?.Type.Resolved.Field("digitalInput");
            var modeField = inputType?.Field("fromClientInputMode");
            var buttonEnum = GameTypes.Find("PlayerInputType")?.EnumValues.ToDictionary(v => v.Name, v => (int)v.Value);
            var modeEnum = (GameTypes.Find("InputMode") ?? GameTypes.Find("keen::InputMode"))?.EnumValues.ToDictionary(v => v.Name, v => (byte)v.Value);

            if (clientField is not { } cf || digitalField is not { } df || modeField is not { } mf ||
                buttonEnum is null || modeEnum is null ||
                !buttonEnum.TryGetValue("Block", out var blockIdx) ||
                !buttonEnum.TryGetValue("RangedCombatArm", out var armIdx) ||
                !modeEnum.TryGetValue("KeyboardMouse", out var kbMode))
            {
                Tell("MODES", new JsonObject { ["layout_ok"] = false });
                Log.Info("secondary-btn-lab: DONE");
                return;
            }

            // Pick a non-KeyboardMouse InputMode (e.g. Gamepad).
            byte padMode = modeEnum.Where(kv => kv.Value != kbMode).Select(kv => kv.Value).FirstOrDefault((byte)(kbMode == 0 ? 1 : 0));

            _digitalOffset = cf.Offset + df.Offset;
            _modeOffset = mf.Offset;
            ulong blockBit = 1UL << blockIdx;
            ulong armBit = 1UL << armIdx;
            _injectMask = blockBit | armBit;

            int freshStart = _freshCount;

            // 1. KeyboardMouse + RangedCombatArm only -> SecondaryButton must stay UP.
            _injectMode = kbMode;
            _injectBits = armBit;
            _injectActive = true;
            await Steps(5);
            bool kbArmHeld = _lastSample.Held.HasFlag(PlayerInputButtons.SecondaryButton);

            // Clear bits, switch to controller mode, let neutral up sample pass.
            _injectMode = padMode;
            _injectBits = 0;
            await Steps(4);

            // 2. Controller + Block only -> SecondaryButton must stay UP.
            _injectBits = blockBit;
            await Steps(5);
            bool padBlockHeld = _lastSample.Held.HasFlag(PlayerInputButtons.SecondaryButton);

            // Clear bits before pressing RangedCombatArm.
            _injectBits = 0;
            await Steps(4);
            _sawPressed = false;
            _sawReleased = false;

            // 3. Controller + RangedCombatArm -> SecondaryButton must emit Pressed and be Held.
            _injectBits = armBit;
            await Steps(5);
            bool padArmPressed = _sawPressed;
            bool padArmHeld = _lastSample.Held.HasFlag(PlayerInputButtons.SecondaryButton);

            // 4. Controller release RangedCombatArm -> SecondaryButton must emit Released and clear Held.
            _injectBits = 0;
            await Steps(5);
            bool padArmReleased = _sawReleased;
            bool padArmAfterUp = _lastSample.Held.HasFlag(PlayerInputButtons.SecondaryButton);

            // Restore KeyboardMouse with bits cleared for one step, then stop injecting.
            _injectMode = kbMode;
            _injectBits = 0;
            await Steps(2);
            _injectActive = false;

            Tell("MODES", new JsonObject
            {
                ["layout_ok"] = true,
                ["kb_mode"] = kbMode,
                ["pad_mode"] = padMode,
                ["kb_arm_held"] = kbArmHeld,
                ["pad_block_held"] = padBlockHeld,
                ["pad_arm_pressed"] = padArmPressed,
                ["pad_arm_held"] = padArmHeld,
                ["pad_arm_released"] = padArmReleased,
                ["pad_arm_after_up"] = padArmAfterUp,
                ["fresh_samples"] = _freshCount - freshStart,
            });
            Log.Info("secondary-btn-lab: DONE");
        }
        catch (Exception ex)
        {
            _injectActive = false;
            Log.Info($"secondary-btn-lab: FAILED {ex.GetType().Name}: {ex.Message}");
        }
    }
}
