// SPDX-License-Identifier: MIT
//! kiln: Kiln's own (not upstream's). shroudlink's movement feature in Kiln's build: HostApi v10 `set_movement` (extra
//! glider updrafts per air time) and v12 `set_updraft_recharge` (a used one comes back while gliding).
//!
//! Upstream detours the update of the game's ECS program `player_control_action_sequence` by its bytes (hooks.rs
//! `glider`) and runs common's `movement` rule with offsets compiled in. Here kiln.world wraps that program by name with
//! a Before stage in the server world (`game_program_wrap`, as Kiln's players/progression.cpp does on `player_level`):
//! the program's own iterator hands over each player's `Actor`, `DynamicLocomotion` and `PlayerInput`
//! (`game_slice_slot`), a component is marked (`game_slice_mark`) before the rule writes it, and every offset, size and
//! enum number comes from kiln.types by name ([`Layout::resolve`]). The recharge is measured in time and kept here per
//! entity, not in `DynamicLocomotion`'s padding as upstream does.
//!
//! The rule is a port of common's `movement` (its doc says why it works): an extra updraft is given back on the Jump
//! release while gliding, CanJump is put back into the mask in use, and the glide's updraft opportunity (a follow-up) is
//! restored. shroudlink's count of given-back updrafts stays in bits 12-14 of `DynamicLocomotion.flags`: the client addon
//! reads it from the replicated flags and runs the same rule on its prediction (an addon protocol), so
//! [`Layout::resolve`] refuses a build whose `LocomotionFlags` reach those bits. Extra jumps are logged, not applied, as
//! upstream does.

use std::collections::HashMap;
use std::ffi::c_void;
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicU32, Ordering};
use std::sync::{LazyLock, Mutex, OnceLock, RwLock};
use std::time::{Duration, Instant};

use chestsort_common::log;

use crate::hooks::{self, Feature};
use crate::kiln::{owner, Fp, KilnServiceHeader, KilnStr, KILN_ERR_UNAVAILABLE, KILN_OK};
use crate::kiln_svc::{self, kind, result_text, KilnTickInfo, TypeRef, Types, KILN_TICK_PRE};

/// shroudlink's count of extra updrafts given back in this air time, in `DynamicLocomotion.flags` (common's
/// `movement::USED_SHIFT` / `USED_MASK` upstream; the client addon reads the same bits)
// kiln-game-value: kiln.types keen::ecs::LocomotionFlags (shroudlink's own updraft count in bits 12-14, shared with the client addon; start checks every LocomotionFlags value is below 12)
pub(crate) const USED_SHIFT: u16 = 12;
// kiln-game-value: kiln.types keen::ecs::LocomotionFlags (shroudlink's own updraft count in bits 12-14, shared with the client addon; start checks every LocomotionFlags value is below 12)
pub(crate) const USED_MASK: u16 = 0b111 << USED_SHIFT;
/// Most extra updrafts per air time the count holds.
pub(crate) const MAX_EXTRA_UPDRAFTS: u32 = (USED_MASK >> USED_SHIFT) as u32;
/// Longest gap between two runs of one player that counts toward a recharge (shroudlink's own bound: a stalled step
/// hands out no updraft).
const MAX_RUN_GAP: Duration = Duration::from_millis(250);
/// How often, and over how long, a player's runs per second are logged (for the lab).
const MAX_RATE_LOGS: u8 = 3;
const MAX_RATE_SPAN: Duration = Duration::from_secs(20);

/// The game's program whose update decides the updraft (upstream's `glider` hook point is its update).
const PROGRAM: &str = "player_control_action_sequence";
const LOCOMOTION: &str = "keen::ecs::DynamicLocomotion";
const ACTOR: &str = "keen::ecs::Actor";
const INPUT: &str = "keen::ecs::PlayerInput";

// ---- the layout ------------------------------------------------------------------------------------------------------

/// Every game value the rule uses, from kiln.types on the running build. Offsets are into the component the slot
/// gives; the enum values are masks where the game uses them as bits.
#[derive(Clone, Debug, PartialEq)]
pub(crate) struct Layout {
    /// `keen::ecs::DynamicLocomotion`: size, `state` (`LocomotionState`), `flags` (`LocomotionMask`)
    pub loco_size: u32,
    pub state: usize,
    pub flags: usize,
    /// `keen::ecs::Actor` (`BaseActor` first): size, `currentAction.playbackContext.state` (`ActionSequenceState`), its
    /// `abilityMask`, `currentAbilityMask`
    pub actor_size: u32,
    pub seq_state: usize,
    pub seq_abilities: usize,
    pub abilities: usize,
    /// `currentAction.playbackContext.followUps`: a static array of `keen::actor::FollowUp`
    pub follow_ups: usize,
    pub fu_size: usize,
    pub fu_count: usize,
    /// `FollowUp`: `context.triggerType`, `preconfiguredSequence`, `eventGuid` (and its size), `requiredSkill`,
    /// `wasTriggered`
    pub fu_trigger: usize,
    pub fu_sequence: usize,
    pub fu_guid: usize,
    pub fu_guid_len: usize,
    pub fu_skill: usize,
    pub fu_triggered: usize,
    /// `keen::ecs::PlayerInput`: size, `fromClient.digitalInput` (`PlayerDigitalInput`)
    pub input_size: u32,
    pub digital_input: usize,
    /// `LocomotionState` Falling, Flying, HangGliding and its highest value
    pub falling: u8,
    pub flying: u8,
    pub gliding: u8,
    pub last_state: u8,
    /// `1 << LocomotionFlags::IsUpdraftDepleted`
    pub depleted: u16,
    /// `1 << actor::AbilityFlag::CanJump`
    pub can_jump: u32,
    /// `1 << actor::ActionSequenceFlags::IsActive`
    pub seq_active: u8,
    /// `actor::ActionSequenceTrigger::Jump`
    pub trigger_jump: u16,
    /// `1 << ecs::PlayerInputType::Jump`
    pub input_jump: u64,
}

/// `name.path` in `root`, exactly as wide as `T`.
fn field_of<T>(t: &Types, root: (TypeRef, &str), path: &str) -> Result<usize, String> {
    let n = t.walk(root.0, path).ok_or_else(|| format!("{}.{path} is not in this build's reflection", root.1))?;
    let want = std::mem::size_of::<T>();
    if n.size as usize != want {
        return Err(format!("{}.{path} is {} bytes here, not {want}", root.1, n.size));
    }
    usize::try_from(n.offset).map_err(|_| format!("{}.{path} is out of reach", root.1))
}

fn type_of(t: &Types, name: &'static str) -> Result<(TypeRef, &'static str), String> {
    t.by_name(name).map(|r| (r, name)).ok_or_else(|| format!("{name} is not in this build's reflection"))
}

fn enum_of(t: &Types, name: &str, value: &str) -> Result<i64, String> {
    t.enum_value(name, value).ok_or_else(|| format!("{name}::{value} is not in this build's reflection"))
}

/// A bit of a mask `bits` wide, as the mask.
fn bit_of(t: &Types, name: &str, value: &str, bits: u32) -> Result<u64, String> {
    let v = enum_of(t, name, value)?;
    u32::try_from(v).ok().filter(|&b| b < bits).map(|b| 1u64 << b).ok_or_else(|| format!("{name}::{value} = {v} is no bit of a {bits}-bit mask"))
}

fn small<T: TryFrom<i64>>(name: &str, value: &str, v: i64) -> Result<T, String> {
    T::try_from(v).map_err(|_| format!("{name}::{value} = {v} does not fit its field"))
}

impl Layout {
    /// Reads the layout from kiln.types, or says what this build lacks (the feature is off then, never guessed).
    pub(crate) fn resolve(t: &Types) -> Result<Layout, String> {
        let loco = type_of(t, LOCOMOTION)?;
        let actor = type_of(t, ACTOR)?;
        let input = type_of(t, INPUT)?;
        let size = |r: (TypeRef, &str)| t.info(r.0).map(|i| i.type_size).filter(|&s| s > 0).ok_or_else(|| format!("{} has no size here", r.1));

        let follow_ups = "currentAction.playbackContext.followUps";
        let array = t.walk(actor.0, follow_ups).ok_or_else(|| format!("{ACTOR}.{follow_ups} is not in this build's reflection"))?;
        let element = array.inner.filter(|_| array.kind == kind::STATIC_ARRAY).ok_or_else(|| format!("{ACTOR}.{follow_ups} is no static array here"))?;
        let fu_size = t.info(element).map_or(0, |i| i.type_size) as usize;
        let fu_count = array.count as usize;
        if fu_size == 0 || fu_count == 0 || fu_size * fu_count != array.size as usize {
            return Err(format!("{ACTOR}.{follow_ups} is {} bytes, not {fu_count} follow-ups of {fu_size}", array.size));
        }
        let fu = (element, "keen::actor::FollowUp");
        let guid = t.walk(element, "eventGuid").filter(|n| n.kind == kind::GUID && n.size > 0).ok_or("FollowUp.eventGuid is no Guid in this build's reflection")?;

        let states = "keen::ecs::LocomotionState";
        let state = |v: &str| enum_of(t, states, v).and_then(|n| small::<u8>(states, v, n));
        let last = t.enum_values(states).and_then(|all| all.iter().map(|&(_, v)| v).max()).ok_or_else(|| format!("{states} has no values here"))?;
        let flags = "keen::ecs::LocomotionFlags";
        let all_flags = t.enum_values(flags).filter(|all| !all.is_empty()).ok_or_else(|| format!("{flags} has no values here"))?;
        if let Some((name, v)) = all_flags.iter().find(|&&(_, v)| !(0..i64::from(USED_SHIFT)).contains(&v)) {
            return Err(format!("{flags}::{name} = {v} reaches the bits shroudlink counts extra updrafts in"));
        }
        let trigger = "keen::actor::ActionSequenceTrigger";

        let l = Layout {
            loco_size: size(loco)?,
            state: field_of::<u8>(t, loco, "state")?,
            flags: field_of::<u16>(t, loco, "flags")?,
            actor_size: size(actor)?,
            seq_state: field_of::<u8>(t, actor, "currentAction.playbackContext.state")?,
            seq_abilities: field_of::<u32>(t, actor, "currentAction.playbackContext.abilityMask")?,
            abilities: field_of::<u32>(t, actor, "currentAbilityMask")?,
            follow_ups: usize::try_from(array.offset).map_err(|e| e.to_string())?,
            fu_size,
            fu_count,
            fu_trigger: field_of::<u16>(t, fu, "context.triggerType")?,
            fu_sequence: field_of::<u32>(t, fu, "preconfiguredSequence")?,
            fu_guid: usize::try_from(guid.offset).map_err(|e| e.to_string())?,
            fu_guid_len: guid.size as usize,
            fu_skill: field_of::<u32>(t, fu, "requiredSkill")?,
            fu_triggered: field_of::<u8>(t, fu, "wasTriggered")?,
            input_size: size(input)?,
            digital_input: field_of::<u64>(t, input, "fromClient.digitalInput")?,
            falling: state("Falling")?,
            flying: state("Flying")?,
            gliding: state("HangGliding")?,
            last_state: small::<u8>(states, "(highest)", last)?,
            depleted: bit_of(t, flags, "IsUpdraftDepleted", u16::BITS)? as u16,
            can_jump: bit_of(t, "keen::actor::AbilityFlag", "CanJump", u32::BITS)? as u32,
            seq_active: bit_of(t, "keen::actor::ActionSequenceFlags", "IsActive", u8::BITS)? as u8,
            trigger_jump: enum_of(t, trigger, "Jump").and_then(|v| small::<u16>(trigger, "Jump", v))?,
            input_jump: bit_of(t, "keen::ecs::PlayerInputType", "Jump", u64::BITS)?,
        };
        Ok(l)
    }

    /// In the air: falling, flying or gliding.
    fn airborne(&self, state: u8) -> bool {
        state == self.falling || state == self.flying || state == self.gliding
    }

    /// Whether Jump is held in a `PlayerInput`.
    ///
    /// # Safety
    /// `input` must point at a live `PlayerInput` of this layout.
    pub(crate) unsafe fn jump_held(&self, input: *const u8) -> bool {
        input.add(self.digital_input).cast::<u64>().read_unaligned() & self.input_jump != 0
    }
}

// ---- the rule (common's movement, on a Layout) -------------------------------------------------------------------------

/// The two components the rule writes.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(crate) enum Part {
    Locomotion = 0,
    Actor = 1,
}

/// A component could not be marked for the save and replication: nothing was written to it.
#[derive(Debug, PartialEq)]
pub(crate) struct Unmarked;

/// One player's components in the program's view; each is marked once before its first write.
pub(crate) struct Player<'a> {
    loco: *mut u8,
    /// null: abilities and follow-ups are left alone
    actor: *mut u8,
    marked: [bool; 2],
    mark: &'a mut dyn FnMut(Part) -> bool,
}

impl<'a> Player<'a> {
    pub(crate) fn new(loco: *mut u8, actor: *mut u8, mark: &'a mut dyn FnMut(Part) -> bool) -> Self {
        Self { loco, actor, marked: [false; 2], mark }
    }

    fn base(&self, part: Part) -> *mut u8 {
        match part {
            Part::Locomotion => self.loco,
            Part::Actor => self.actor,
        }
    }

    unsafe fn read<T: Copy>(&self, part: Part, at: usize) -> T {
        self.base(part).add(at).cast::<T>().read_unaligned()
    }

    fn ensure(&mut self, part: Part) -> Result<(), Unmarked> {
        let i = part as usize;
        if !self.marked[i] {
            if !(self.mark)(part) {
                return Err(Unmarked);
            }
            self.marked[i] = true;
        }
        Ok(())
    }

    unsafe fn write<T: Copy>(&mut self, part: Part, at: usize, value: T) -> Result<(), Unmarked> {
        self.ensure(part)?;
        self.base(part).add(at).cast::<T>().write_unaligned(value);
        Ok(())
    }

    unsafe fn write_bytes(&mut self, part: Part, at: usize, bytes: &[u8]) -> Result<(), Unmarked> {
        self.ensure(part)?;
        std::ptr::copy_nonoverlapping(bytes.as_ptr(), self.base(part).add(at), bytes.len());
        Ok(())
    }
}

/// What the rule keeps per player entity between runs (upstream kept the recharge counter in the component's padding
/// and the opportunity copy per actor address).
#[derive(Default)]
pub(crate) struct EntityState {
    /// the glide's updraft opportunity (a `FollowUp`), copied before the first updraft
    opportunity: Option<Vec<u8>>,
    /// gliding time toward the next recharged updraft
    pub progress: Duration,
    last_run: Option<Instant>,
    /// once-only log lines said (bit 0: found in a slice, 1-3: the restore kinds)
    logged: u8,
    /// runs counted since, and rate lines logged
    rate: Option<(Instant, u32)>,
    rate_logs: u8,
}

impl EntityState {
    /// The time since this player's previous run (0 at the first), capped at [`MAX_RUN_GAP`]; counts the run.
    fn run_gap(&mut self, entity: u32, now: Instant) -> Duration {
        let gap = self.last_run.map_or(Duration::ZERO, |t| now.saturating_duration_since(t)).min(MAX_RUN_GAP);
        self.last_run = Some(now);
        if self.rate_logs < MAX_RATE_LOGS {
            let (since, runs) = self.rate.get_or_insert((now, 0));
            *runs += 1;
            let span = now.saturating_duration_since(*since);
            if span >= MAX_RATE_SPAN {
                log!("movement: {PROGRAM} runs {:.1} times per second for player {entity}", f64::from(*runs) / span.as_secs_f64());
                self.rate = None;
                self.rate_logs += 1;
            }
        }
        gap
    }

    fn once(&mut self, bit: u8, text: impl FnOnce() -> String) {
        if self.logged & (1 << bit) == 0 {
            self.logged |= 1 << bit;
            log!("movement: {}", text());
        }
    }
}

/// common's `updraft_rule_at`: the flags after the rule, None when they stay. `jump_held` None (not known) only
/// resets the count on the ground.
pub(crate) fn updraft_flags(l: &Layout, state: u8, f: u16, jump_held: Option<bool>, extra: u32) -> Option<u16> {
    if state > l.last_state {
        return None;
    }
    if !l.airborne(state) {
        // on the ground (or climbing, swimming): a new air time
        return (f & USED_MASK != 0).then_some(f & !USED_MASK);
    }
    let used = ((f & USED_MASK) >> USED_SHIFT) as u32;
    (state == l.gliding && f & l.depleted != 0 && jump_held == Some(false) && used < extra.min(MAX_EXTRA_UPDRAFTS))
        .then(|| (f & !(l.depleted | USED_MASK)) | (((used + 1) as u16) << USED_SHIFT))
}

/// common's `recharge_rule`, in time: every `recharge` of gliding one used extra updraft comes back. `gap` is the time
/// since the player's previous run. The flags after it (None: they stay) and the progress after it.
pub(crate) fn recharge_flags(l: &Layout, state: u8, f: u16, extra: u32, recharge: Option<Duration>, progress: Duration, gap: Duration) -> (Option<u16>, Duration) {
    let used = (f & USED_MASK) >> USED_SHIFT;
    let Some(every) = recharge.filter(|_| state == l.gliding && extra != 0 && used != 0) else {
        // nothing to recharge; in the air without the glider the progress is kept
        let keep = l.airborne(state) && used != 0 && recharge.is_some();
        return (None, if keep { progress } else { Duration::ZERO });
    };
    let progress = progress + gap.min(MAX_RUN_GAP);
    if progress >= every {
        (Some((f & !USED_MASK) | ((used - 1) << USED_SHIFT)), Duration::ZERO)
    } else {
        (None, progress)
    }
}

/// common's `updraft_rule` on one player, right before the program's update.
///
/// # Safety
/// The player's pointers must be live components of `l`'s layout (the actor may be null).
pub(crate) unsafe fn updraft_rule(l: &Layout, p: &mut Player, jump_held: Option<bool>, extra: u32, recharge: Option<Duration>, s: &mut EntityState, gap: Duration) -> Result<(), Unmarked> {
    let state: u8 = p.read(Part::Locomotion, l.state);
    if state <= l.last_state && !l.airborne(state) {
        // A new glide may use a different skill or have no updraft follow-up at all.
        s.opportunity = None;
    }
    let before: u16 = p.read(Part::Locomotion, l.flags);
    let mut f = updraft_flags(l, state, before, jump_held, extra).unwrap_or(before);
    let (recharged, progress) = recharge_flags(l, state, f, extra, recharge, s.progress, gap);
    s.progress = progress;
    f = recharged.unwrap_or(f);
    if f != before {
        p.write(Part::Locomotion, l.flags, f)?;
    }
    if p.actor.is_null() || state != l.gliding || f & l.depleted != 0 {
        return Ok(());
    }
    if f & USED_MASK == 0 {
        learn_opportunity(l, p, s);
        return Ok(());
    }
    restore_opportunity(l, p, s)?;
    let at = if p.read::<u8>(Part::Actor, l.seq_state) & l.seq_active != 0 { l.seq_abilities } else { l.abilities };
    let mask: u32 = p.read(Part::Actor, at);
    if mask & l.can_jump == 0 {
        p.write(Part::Actor, at, mask | l.can_jump)?;
    }
    Ok(())
}

fn follow_up(l: &Layout, i: usize) -> usize {
    l.follow_ups + i * l.fu_size
}

/// The glide's updraft opportunity: Jump, needs a skill, has a sequence.
unsafe fn is_updraft_opportunity(l: &Layout, p: &Player, fu: usize) -> bool {
    p.read::<u16>(Part::Actor, fu + l.fu_trigger) == l.trigger_jump && p.read::<u32>(Part::Actor, fu + l.fu_skill) != 0 && p.read::<u32>(Part::Actor, fu + l.fu_sequence) != 0
}

unsafe fn learn_opportunity(l: &Layout, p: &Player, s: &mut EntityState) {
    for i in 0..l.fu_count {
        let fu = follow_up(l, i);
        if is_updraft_opportunity(l, p, fu) && p.read::<u8>(Part::Actor, fu + l.fu_triggered) == 0 {
            let bytes = std::slice::from_raw_parts(p.actor.add(fu), l.fu_size);
            if s.opportunity.as_deref() != Some(bytes) {
                if s.opportunity.is_none() {
                    log!("movement: updraft opportunity in follow-up slot {i} (sequence {:#x}, skill {:#x})", p.read::<u32>(Part::Actor, fu + l.fu_sequence), p.read::<u32>(Part::Actor, fu + l.fu_skill));
                }
                s.opportunity = Some(bytes.to_vec());
            }
            return;
        }
    }
}

unsafe fn restore_opportunity(l: &Layout, p: &mut Player, s: &mut EntityState) -> Result<(), Unmarked> {
    let Some(copy) = s.opportunity.clone() else { return Ok(()) };
    let guid = &copy[l.fu_guid..l.fu_guid + l.fu_guid_len];
    let sequence = copy.as_ptr().add(l.fu_sequence).cast::<u32>().read_unaligned();
    for i in 0..l.fu_count {
        let fu = follow_up(l, i);
        let here = std::slice::from_raw_parts(p.actor.add(fu + l.fu_guid), l.fu_guid_len);
        if here == guid && p.read::<u32>(Part::Actor, fu + l.fu_sequence) == sequence {
            if p.read::<u8>(Part::Actor, fu + l.fu_triggered) != 0 {
                p.write(Part::Actor, fu + l.fu_triggered, 0u8)?;
                s.once(1, || format!("updraft opportunity in follow-up slot {i} marked unused again"));
            }
            return Ok(());
        }
    }
    for i in 0..l.fu_count {
        let fu = follow_up(l, i);
        if p.read::<u32>(Part::Actor, fu + l.fu_sequence) == 0 && p.read::<u16>(Part::Actor, fu + l.fu_trigger) == 0 {
            p.write_bytes(Part::Actor, fu, &copy)?;
            p.write(Part::Actor, fu + l.fu_triggered, 0u8)?;
            s.once(2, || format!("updraft opportunity written into free follow-up slot {i}"));
            return Ok(());
        }
    }
    s.once(3, || "no free follow-up slot for the updraft opportunity".into());
    Ok(())
}

// ---- grants (HostApi v10, v12) -----------------------------------------------------------------------------------------

#[derive(Clone, Copy, Default, Debug, PartialEq)]
pub(crate) struct Grant {
    pub extra: u32,
    pub recharge: Option<Duration>,
}

/// per player entity
static GRANTS: LazyLock<RwLock<HashMap<u32, Grant>>> = LazyLock::new(|| RwLock::new(HashMap::new()));
/// any grant of extra updrafts: the stage's whole cost without one is this load
static ANY: AtomicBool = AtomicBool::new(false);
static STATES: LazyLock<Mutex<HashMap<u32, EntityState>>> = LazyLock::new(|| Mutex::new(HashMap::new()));

fn grants() -> std::sync::RwLockWriteGuard<'static, HashMap<u32, Grant>> {
    GRANTS.write().unwrap_or_else(|e| e.into_inner())
}

fn states() -> std::sync::MutexGuard<'static, HashMap<u32, EntityState>> {
    STATES.lock().unwrap_or_else(|e| e.into_inner())
}

/// Sets a player's extra updrafts (at most [`MAX_EXTRA_UPDRAFTS`]); 0 takes the grant back.
fn set_movement(player: u32, extra_jumps: u32, extra_updrafts: u32) {
    let updrafts = extra_updrafts.min(MAX_EXTRA_UPDRAFTS);
    let mut all = grants();
    let grant = all.entry(player).or_default();
    let before = std::mem::replace(&mut grant.extra, updrafts);
    if grant.extra == 0 && grant.recharge.is_none() {
        all.remove(&player);
    }
    if updrafts == 0 {
        states().remove(&player);
    }
    if before != updrafts {
        log!("movement: player {player} gets {updrafts} extra updraft(s) ({extra_jumps} extra jump(s) asked, not applied yet)");
    }
    ANY.store(all.values().any(|g| g.extra > 0), Ordering::Relaxed);
}

/// A used extra updraft of `player` comes back every `seconds` while gliding (0 or less: never).
fn set_recharge(player: u32, seconds: f32) {
    let every = Some(seconds).filter(|s| *s > 0.0).and_then(|s| Duration::try_from_secs_f32(s).ok());
    let mut all = grants();
    let grant = all.entry(player).or_default();
    let before = std::mem::replace(&mut grant.recharge, every);
    if grant.extra == 0 && grant.recharge.is_none() {
        all.remove(&player);
    }
    if before != every {
        log!("movement: player {player}: an extra updraft comes back every {seconds} s while gliding");
    }
}

/// HostApi v10: extra air jumps (not applied) and extra updrafts per glide for a player; zeros remove the grant. False
/// if the server cannot (the feature "movement").
pub unsafe extern "C" fn api_set_movement(player: u32, extra_jumps: u32, extra_updrafts: u32) -> bool {
    if !hooks::available(Feature::Movement) {
        return false;
    }
    set_movement(player, extra_jumps, extra_updrafts);
    true
}

/// HostApi v12: a used extra updraft comes back every `seconds` while the player glides.
pub unsafe extern "C" fn api_set_updraft_recharge(player: u32, seconds: f32) -> bool {
    if !hooks::available(Feature::Movement) {
        return false;
    }
    set_recharge(player, seconds);
    true
}

// ---- kiln.world --------------------------------------------------------------------------------------------------------

// kiln-game-value: not a game value: kiln_api.h KILN_WORLD_SERVER and kiln_world.h KILN_WRAP_* / KILN_GAME_* (Kiln's ABI)
const KILN_WORLD_SERVER: u32 = 0;
const KILN_WRAP_BEFORE: i32 = 0;
const KILN_WRAP_PENDING: u32 = 0;
const KILN_WRAP_ACTIVE: u32 = 1;
const KILN_WRAP_OK: u32 = 0;
// kiln-game-value: not a game value: kiln_world.h KILN_GAME_LIST_* (Kiln's ABI)
const KILN_GAME_LIST_READ: i32 = 2;
// kiln-game-value: not a game value: kiln_world.h KILN_GAME_LIST_* (Kiln's ABI)
const KILN_GAME_LIST_WRITE: i32 = 4;
// kiln-game-value: not a game value: kiln_world.h KILN_GAME_PROGRAM_* (Kiln's ABI)
const KILN_GAME_PROGRAM_NO_UPDATE: u32 = 0x02;
// kiln-game-value: not a game value: kiln_world.h KILN_GAME_PROGRAM_* (Kiln's ABI)
const KILN_GAME_PROGRAM_NO_VIEW: u32 = 0x04;
/// kiln_world.h KILN_WORLD_VERSION with the program wraps and the per-entity slice functions
const WORLD_VERSION: u32 = 4;
/// names asked of a program list at most (progression.cpp asks 64)
const MAX_LIST_NAMES: usize = 64;

/// kiln_world.h KilnGameSlice: what a stage gets.
#[repr(C)]
#[allow(dead_code)] // a mirror: its layout matters
pub(crate) struct GameSlice {
    pub size: u32,
    pub world_kind: u32,
    pub program_ctx: *mut c_void,
    pub count: u32,
    pub thread_is_world: u32,
    pub entity_ids: *const u32,
    pub entity_stride: u32,
    pub program_index: i32,
    pub step: u64,
    pub program: KilnStr,
    pub stage: i32,
    pub reserved: u32,
    pub internal: *mut c_void,
}

/// kiln_world.h KilnGameProgramInfo
#[repr(C)]
#[allow(dead_code)] // a mirror: its layout matters
pub(crate) struct GameProgramInfo {
    pub size: u32,
    pub world_kind: u32,
    pub index: i32,
    pub id: u16,
    pub reserved: u16,
    pub name: KilnStr,
    pub desc_flags: u32,
    pub entry_flags: u32,
    pub update_rva: u64,
    pub flags: u32,
    pub wraps: u32,
    pub faults: u32,
    pub reserved2: u32,
    pub slices: u64,
    pub entities: u64,
    pub forwarded: u64,
}

/// kiln_world.h KilnGameWrapInfo
#[repr(C)]
#[allow(dead_code)] // a mirror: its layout matters
pub(crate) struct GameWrapInfo {
    pub size: u32,
    pub state: u32,
    pub disabled: u32,
    pub reason: u32,
    pub world_kind: u32,
    pub stage: i32,
    pub priority: i32,
    pub program_index: i32,
    pub program: KilnStr,
    pub calls: u64,
    pub entities: u64,
    pub faults: u64,
    pub overruns: u64,
    pub total_ns: u64,
    pub threads: u32,
    pub fault_code: u32,
    pub remove_queued: u8,
    pub gone: u8,
    pub reserved: u16,
    pub running: u32,
    pub detail: [u8; 128],
}

type StageFn = unsafe extern "C" fn(*mut GameSlice, *mut c_void);
type EntityFn = unsafe extern "C" fn(*mut u64, u32, u32, *mut c_void) -> u32;

/// kiln_world.h KilnWorldApi v4, in order through `game_slice_mark` (appended within v4: check `header.size`).
#[repr(C)]
#[allow(dead_code)] // a mirror: its layout matters
pub(crate) struct KilnWorldApi {
    pub header: KilnServiceHeader,
    /// register_program .. write_declare
    pub before: [Fp; 34],
    pub game_program_find: Option<unsafe extern "C" fn(u32, KilnStr) -> i32>,
    pub game_program_info: Option<unsafe extern "C" fn(u32, i32, *mut GameProgramInfo) -> i32>,
    pub game_programs_status: Fp,
    pub lab_parallel: Fp,
    pub game_program_wrap: Option<unsafe extern "C" fn(u64, u32, i32, i32, i32, StageFn, *mut c_void, *mut u64) -> i32>,
    pub game_program_unwrap: Option<unsafe extern "C" fn(u64) -> i32>,
    pub game_wrap_info: Option<unsafe extern "C" fn(u64, *mut GameWrapInfo) -> i32>,
    pub game_wraps_release: Option<unsafe extern "C" fn(u64, *mut u32) -> i32>,
    pub game_slice_run_original: Fp,
    pub wrap_original: Fp,
    pub in_program: Fp,
    pub game_program_list: Option<unsafe extern "C" fn(u32, i32, i32, *mut KilnStr, u32) -> i32>,
    pub game_slice_iterate: Option<unsafe extern "C" fn(*mut GameSlice, EntityFn, *mut c_void) -> i32>,
    pub game_slice_slot: Option<unsafe extern "C" fn(*mut GameSlice, *const u64, i32, i32, *mut u32, *mut u8) -> *mut c_void>,
    pub game_slice_mark: Option<unsafe extern "C" fn(*mut GameSlice, *const u64, i32, i32) -> i32>,
}

/// The functions of a kiln.world table this port calls, when every one is there.
pub(crate) struct World {
    find: unsafe extern "C" fn(u32, KilnStr) -> i32,
    info: unsafe extern "C" fn(u32, i32, *mut GameProgramInfo) -> i32,
    wrap: unsafe extern "C" fn(u64, u32, i32, i32, i32, StageFn, *mut c_void, *mut u64) -> i32,
    unwrap: unsafe extern "C" fn(u64) -> i32,
    wrap_info: unsafe extern "C" fn(u64, *mut GameWrapInfo) -> i32,
    list: unsafe extern "C" fn(u32, i32, i32, *mut KilnStr, u32) -> i32,
    iterate: unsafe extern "C" fn(*mut GameSlice, EntityFn, *mut c_void) -> i32,
    slot: unsafe extern "C" fn(*mut GameSlice, *const u64, i32, i32, *mut u32, *mut u8) -> *mut c_void,
    mark: unsafe extern "C" fn(*mut GameSlice, *const u64, i32, i32) -> i32,
}

impl World {
    /// As progression.cpp's `wraps_api()`: v4, long enough for `game_slice_mark`, and every function used set.
    pub(crate) fn of(t: &KilnWorldApi) -> Option<World> {
        if t.header.version < WORLD_VERSION || (t.header.size as usize) < std::mem::size_of::<KilnWorldApi>() {
            return None;
        }
        Some(World {
            find: t.game_program_find?,
            info: t.game_program_info?,
            wrap: t.game_program_wrap?,
            unwrap: t.game_program_unwrap?,
            wrap_info: t.game_wrap_info?,
            list: t.game_program_list?,
            iterate: t.game_slice_iterate?,
            slot: t.game_slice_slot?,
            mark: t.game_slice_mark?,
        })
    }
}

static WORLD: OnceLock<Option<World>> = OnceLock::new();

fn world() -> Option<&'static World> {
    WORLD.get_or_init(|| kiln_svc::service::<KilnWorldApi>("kiln.world", WORLD_VERSION).and_then(World::of)).as_ref()
}

// ---- the stage ---------------------------------------------------------------------------------------------------------

static LAYOUT: OnceLock<Layout> = OnceLock::new();
/// The program's list indices of `DynamicLocomotion`, `Actor` (WRITE) and `PlayerInput` (READ), set before the wrap.
static LOCO_SLOT: AtomicI32 = AtomicI32::new(-1);
static ACTOR_SLOT: AtomicI32 = AtomicI32::new(-1);
static INPUT_SLOT: AtomicI32 = AtomicI32::new(-1);
/// Set by a stage that could not use the program's view (1, 3) or mark a component (2); Pre then gives up.
static BROKEN: AtomicU32 = AtomicU32::new(0);

struct Slice<'a> {
    slice: *mut GameSlice,
    w: &'a World,
    l: &'a Layout,
    grants: HashMap<u32, Grant>,
    slots: [i32; 3],
    broken: u32,
}

/// A Before stage of `player_control_action_sequence`, per slice, on the world's thread or a task worker.
unsafe extern "C" fn stage(slice: *mut GameSlice, _user: *mut c_void) {
    if !ANY.load(Ordering::Relaxed) {
        return;
    }
    let (Some(s), Some(l), Some(w)) = (slice.as_ref(), LAYOUT.get(), world()) else { return };
    if s.world_kind != KILN_WORLD_SERVER || s.count == 0 {
        return;
    }
    let grants: HashMap<u32, Grant> = GRANTS.read().unwrap_or_else(|e| e.into_inner()).iter().filter(|(_, g)| g.extra > 0).map(|(&e, &g)| (e, g)).collect();
    if grants.is_empty() {
        return;
    }
    let slots = [LOCO_SLOT.load(Ordering::Relaxed), ACTOR_SLOT.load(Ordering::Relaxed), INPUT_SLOT.load(Ordering::Relaxed)];
    let mut c = Slice { slice, w, l, grants, slots, broken: 0 };
    if (w.iterate)(slice, each, (&mut c as *mut Slice).cast()) != KILN_OK && c.broken == 0 {
        c.broken = 3;
    }
    if c.broken != 0 {
        BROKEN.store(c.broken, Ordering::Relaxed);
    }
}

/// One entity of the slice: runs the rule when it has a grant.
unsafe extern "C" fn each(iter: *mut u64, _row: u32, entity: u32, user: *mut c_void) -> u32 {
    let c = &mut *user.cast::<Slice>();
    let Some(&grant) = c.grants.get(&entity) else { return 0 };
    let (w, l, slice) = (c.w, c.l, c.slice);
    let [loco_i, actor_i, input_i] = c.slots;
    let slot = |list: i32, i: i32, want: u32| {
        let (mut size, mut writable) = (0u32, 0u8);
        let p = (w.slot)(slice, iter, list, i, &mut size, &mut writable).cast::<u8>();
        (!p.is_null() && (size == 0 || size == want) && (list != KILN_GAME_LIST_WRITE || writable != 0)).then_some(p)
    };
    let found = (slot(KILN_GAME_LIST_WRITE, loco_i, l.loco_size), slot(KILN_GAME_LIST_WRITE, actor_i, l.actor_size), slot(KILN_GAME_LIST_READ, input_i, l.input_size));
    let (Some(loco), Some(actor), Some(input)) = found else {
        c.broken = 1;
        return 1;
    };
    let held = l.jump_held(input);
    let mut mark = |part: Part| (w.mark)(slice, iter, KILN_GAME_LIST_WRITE, if part == Part::Locomotion { loco_i } else { actor_i }) == KILN_OK;
    let mut all = states();
    let s = all.entry(entity).or_default();
    s.once(0, || format!("player {entity}: in a slice of {PROGRAM} (locomotion at {:#x}, actor at {:#x}, input at {:#x})", loco as usize, actor as usize, input as usize));
    let gap = s.run_gap(entity, Instant::now());
    let used = |f: u16| (f & USED_MASK) >> USED_SHIFT;
    let before = used(loco.add(l.flags).cast::<u16>().read_unaligned());
    if updraft_rule(l, &mut Player::new(loco, actor, &mut mark), Some(held), grant.extra, grant.recharge, s, gap).is_err() {
        c.broken = 2;
        return 1;
    }
    let after = used(loco.add(l.flags).cast::<u16>().read_unaligned());
    // an extra updraft given (up) or recharged (down, while gliding); a landing resets the count and is not news
    if after > before || (after + 1 == before && after > 0) || (after == 0 && before == 1) {
        log!("movement: player {entity}: extra updrafts used {before} -> {after} of {}", grant.extra);
    }
    0
}

// ---- install (tick thread) ---------------------------------------------------------------------------------------------

#[derive(Default)]
struct Wrap {
    handle: u64,
    active_said: bool,
    off: bool,
}

static WRAP: Mutex<Wrap> = Mutex::new(Wrap { handle: 0, active_said: false, off: false });

/// Resolves the layout and asks for the server world's Pre, where the Before stage is made once the world's program
/// directory is read. An error turns the feature off.
pub fn install() -> Result<(), String> {
    let types = kiln_svc::types().ok_or("kiln.types is not here (the movement rule reads its layout from the game's reflection)")?;
    let layout = Layout::resolve(&types).map_err(|e| format!("{e} on this game build"))?;
    world().ok_or("kiln.world has no program wraps here (needs kiln.world v4 with game_slice_iterate, game_slice_slot and game_slice_mark)")?;
    let _ = LAYOUT.set(layout);
    kiln_svc::subscribe_tick(KILN_TICK_PRE, on_pre, std::ptr::null_mut())?;
    log!("movement: layout read from kiln.types; a Before stage on {PROGRAM} follows in the server world's Pre");
    Ok(())
}

unsafe extern "C" fn on_pre(_info: *const KilnTickInfo, _user: *mut c_void) {
    let mut wrap = WRAP.lock().unwrap_or_else(|e| e.into_inner());
    if wrap.off {
        return;
    }
    let Some(w) = world() else { return };
    if let Err(why) = follow(w, &mut wrap) {
        if wrap.handle != 0 {
            (w.unwrap)(wrap.handle);
            wrap.handle = 0;
        }
        wrap.off = true;
        hooks::disable(Feature::Movement, why);
    }
}

fn name_is(s: KilnStr, want: &str) -> bool {
    let v = unsafe { s.text() };
    v == want || v.strip_prefix("keen::ecs::") == Some(want)
}

unsafe fn list_index(w: &World, index: i32, list: i32, name: &str) -> i32 {
    let mut names = [KilnStr::lit(""); MAX_LIST_NAMES];
    let n = (w.list)(KILN_WORLD_SERVER, index, list, names.as_mut_ptr(), MAX_LIST_NAMES as u32);
    names.iter().take(n.clamp(0, MAX_LIST_NAMES as i32) as usize).position(|&s| name_is(s, name)).map_or(-1, |i| i as i32)
}

fn detail(info: &GameWrapInfo) -> String {
    let end = info.detail.iter().position(|&b| b == 0).unwrap_or(info.detail.len());
    String::from_utf8_lossy(&info.detail[..end]).into_owned()
}

unsafe fn wrap_info(w: &World, handle: u64) -> Option<GameWrapInfo> {
    let mut info: GameWrapInfo = std::mem::zeroed();
    info.size = std::mem::size_of::<GameWrapInfo>() as u32;
    ((w.wrap_info)(handle, &mut info) == KILN_OK).then_some(info)
}

/// One Pre: make the stage, or follow it. An error is why the feature goes off.
unsafe fn follow(w: &World, wrap: &mut Wrap) -> Result<(), String> {
    if wrap.handle == 0 {
        return make_wrap(w, wrap);
    }
    match BROKEN.swap(0, Ordering::Relaxed) {
        0 => {}
        2 => return Err(format!("the stage could not mark {PROGRAM}'s Actor or DynamicLocomotion for the save and replication")),
        _ => return Err(format!("the stage could not use {PROGRAM}'s view of Actor, DynamicLocomotion and PlayerInput")),
    }
    let info = wrap_info(w, wrap.handle).ok_or("kiln.world no longer knows the Before stage")?;
    match info.state {
        KILN_WRAP_ACTIVE if info.disabled == KILN_WRAP_OK => {
            if !wrap.active_said {
                wrap.active_said = true;
                log!("movement: the Before stage on {PROGRAM} is active (program {})", info.program_index);
            }
            Ok(())
        }
        // queued, or again after a world stop: kiln.world applies it in the next world by name
        KILN_WRAP_PENDING => Ok(()),
        _ => Err(format!("kiln.world stopped the Before stage on {PROGRAM}: {}", detail(&info))),
    }
}

// A negative lookup can mean either that the directory is still loading or the program is absent.
// Once the first entry is visible, retry the lookup to cover publication between calls.
fn program_index(find: impl Fn() -> i32, directory_ready: impl FnOnce() -> bool) -> Result<Option<i32>, String> {
    let index = find();
    if index >= 0 {
        return Ok(Some(index));
    }
    if !directory_ready() {
        return Ok(None);
    }
    let index = find();
    (index >= 0).then_some(Some(index)).ok_or_else(|| format!("the server world's program directory has no {PROGRAM}"))
}

unsafe fn make_wrap(w: &World, wrap: &mut Wrap) -> Result<(), String> {
    let mut info: GameProgramInfo = std::mem::zeroed();
    info.size = std::mem::size_of::<GameProgramInfo>() as u32;
    let Some(index) = program_index(
        || (w.find)(KILN_WORLD_SERVER, KilnStr::lit(PROGRAM)),
        || (w.info)(KILN_WORLD_SERVER, 0, &mut info) == KILN_OK,
    )? else { return Ok(()) };
    info.size = std::mem::size_of::<GameProgramInfo>() as u32;
    if (w.info)(KILN_WORLD_SERVER, index, &mut info) != KILN_OK {
        return Ok(());
    }
    if info.flags & (KILN_GAME_PROGRAM_NO_UPDATE | KILN_GAME_PROGRAM_NO_VIEW) != 0 {
        return Err(format!("{PROGRAM} has no update or no slot view in the server world"));
    }
    let loco = list_index(w, index, KILN_GAME_LIST_WRITE, "DynamicLocomotion");
    let actor = list_index(w, index, KILN_GAME_LIST_WRITE, "Actor");
    let input = list_index(w, index, KILN_GAME_LIST_READ, "PlayerInput");
    if loco < 0 || actor < 0 || input < 0 {
        return Err(format!("{PROGRAM} does not write DynamicLocomotion and Actor or read PlayerInput on this game build"));
    }
    LOCO_SLOT.store(loco, Ordering::Relaxed);
    ACTOR_SLOT.store(actor, Ordering::Relaxed);
    INPUT_SLOT.store(input, Ordering::Relaxed);
    let mut handle = 0u64;
    let rc = (w.wrap)(owner(), KILN_WORLD_SERVER, index, KILN_WRAP_BEFORE, 0, stage, std::ptr::null_mut(), &mut handle);
    if rc != KILN_OK || handle == 0 {
        return Err(if rc == KILN_ERR_UNAVAILABLE {
            "kiln.world's wraps are off (native SET is loaded, or wraps do not work here)".into()
        } else {
            format!("kiln.world refused the Before stage on {PROGRAM} ({})", result_text(rc))
        });
    }
    wrap.handle = handle;
    log!("movement: Before stage on {PROGRAM} (program {index}) asked of kiln.world");
    Ok(())
}

/// For the self-test: the stage's state in words; Ok once it is active.
pub(crate) fn stage_status() -> Result<String, String> {
    if !hooks::available(Feature::Movement) {
        return Err(hooks::problem(Feature::Movement).unwrap_or_default());
    }
    let handle = WRAP.lock().unwrap_or_else(|e| e.into_inner()).handle;
    let w = world().ok_or("no kiln.world")?;
    if handle == 0 {
        return Err(format!("the Before stage on {PROGRAM} is not made yet (the server world's program directory is not read)"));
    }
    let info = unsafe { wrap_info(w, handle) }.ok_or("kiln.world does not know the Before stage")?;
    if info.state != KILN_WRAP_ACTIVE || info.disabled != KILN_WRAP_OK {
        return Err(format!("the Before stage on {PROGRAM} is not active yet (state {}, {})", info.state, detail(&info)));
    }
    Ok(format!("Before stage on {PROGRAM} active: {} slice(s), {} entity(s), {} fault(s)", info.calls, info.entities, info.faults))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::kiln_svc::fake::{install, ty, FakeType};

    /// Fake kiln.types over the layout of the reflection of server 27235125 (and 26404334's PlayerInput when `old_input`):
    /// `keen::ecs::Actor : BaseActor`, a `StaticArray<FollowUp, 6>`, typedefs over the bitmasks and enums.
    fn types(old_input: bool, tweak: impl FnOnce(&mut Vec<FakeType>)) -> Types {
        let mut v: Vec<FakeType> = Vec::new();
        let mut add = |t: FakeType| {
            v.push(t);
            v.len() - 1
        };
        let u8_ = add(ty("u8", 1, kind::U8));
        let u16_ = add(ty("u16", 2, kind::U16));
        let u32_ = add(ty("u32", 4, kind::U32));
        let u64_ = add(ty("u64", 8, kind::U64));
        let b = add(ty("bool", 1, kind::BOOL));
        let guid = add(ty("keen::Guid", 16, kind::GUID));
        let state = add(ty("keen::ecs::LocomotionState", 1, kind::ENUM));
        let flags = add(ty("keen::ecs::LocomotionFlags", 1, kind::ENUM));
        let mut mask = ty("keen::ecs::LocomotionMask", 2, kind::TYPEDEF);
        mask.inner = Some(u16_);
        let mask = add(mask);
        let mut loco = ty("keen::ecs::DynamicLocomotion", 456, kind::STRUCT);
        loco.fields = vec![("state", state, 0x59), ("flags", mask, 0xf8)];
        add(loco);

        let mut context = ty("keen::actor::ActionContext", 0x170, kind::STRUCT);
        context.fields = vec![("triggerType", u16_, 0x18)];
        let context = add(context);
        let mut fu = ty("keen::actor::FollowUp", 0x1a8, kind::STRUCT);
        fu.fields = vec![("context", context, 0), ("preconfiguredSequence", u32_, 0x170), ("eventGuid", guid, 0x174), ("requiredSkill", u32_, 0x190), ("wasTriggered", b, 0x1a4)];
        let fu = add(fu);
        let mut array = ty("keen::StaticArray<keen::actor::FollowUp,6>", 0x1a8 * 6, kind::STATIC_ARRAY);
        array.inner = Some(fu);
        array.count = 6;
        let array = add(array);
        let mut seq_state = ty("keen::actor::ActionSequenceState", 1, kind::TYPEDEF);
        seq_state.inner = Some(u8_);
        let seq_state = add(seq_state);
        let mut playback = ty("keen::actor::ActionSequencePlaybackContext", 0xa20, kind::STRUCT);
        playback.fields = vec![("state", seq_state, 0x1), ("followUps", array, 0x28), ("abilityMask", u32_, 0xa18)];
        let playback = add(playback);
        let mut action = ty("keen::actor::ActionSequence", 0xc00, kind::STRUCT);
        action.fields = vec![("playbackContext", playback, 0x1b0)];
        let action = add(action);
        let mut base = ty("keen::ecs::BaseActor", 0xc20, kind::STRUCT);
        base.fields = vec![("currentAction", action, 0), ("currentAbilityMask", u32_, 0xc00)];
        let base = add(base);
        let mut actor = ty("keen::ecs::Actor", 3832, kind::STRUCT);
        actor.inner = Some(base);
        add(actor);

        let mut from_client = ty("keen::ecs::PlayerInputFromClient", 0x400, kind::STRUCT);
        from_client.fields = vec![("digitalInput", u64_, if old_input { 0x3b0 } else { 0x3b8 })];
        let from_client = add(from_client);
        let mut input = ty("keen::ecs::PlayerInput", 1480, kind::STRUCT);
        input.fields = vec![("fromClient", from_client, 0)];
        add(input);

        let enums: [(&'static str, Vec<(&'static str, i64)>); 6] = [
            ("keen::ecs::LocomotionState", vec![("Walking", 0), ("Falling", 2), ("Flying", 3), ("HangGliding", 4), ("Swimming", 9), ("BuildingFlying", 11)]),
            ("keen::ecs::LocomotionFlags", vec![("Sprinting", 1), ("IsUpdraftDepleted", 6), ("OnVoxelStairs", 8)]),
            ("keen::actor::AbilityFlag", vec![("CanJump", 9), ("CanCancel", 28)]),
            ("keen::actor::ActionSequenceFlags", vec![("IsActive", 0), ("SelfDestruct", 5)]),
            ("keen::actor::ActionSequenceTrigger", vec![("Jump", 10), ("ClearAll", 65535)]),
            ("keen::ecs::PlayerInputType", vec![("Jump", 32), ("Count", 57)]),
        ];
        for (name, values) in enums {
            match v.iter_mut().find(|t| t.name == name) {
                Some(t) => t.values = values,
                None => {
                    let mut t = ty(name, 1, kind::ENUM);
                    t.values = values;
                    v.push(t);
                }
            }
        }
        let _ = (state, flags);
        tweak(&mut v);
        install(v)
    }

    fn layout(old_input: bool) -> Layout {
        Layout::resolve(&types(old_input, |_| {})).unwrap()
    }

    fn both() -> [Layout; 2] {
        [layout(false), layout(true)]
    }

    fn loco(l: &Layout, state: u8, flags: u16) -> Vec<u8> {
        let mut b = vec![0u8; l.loco_size as usize];
        b[l.state] = state;
        b[l.flags..l.flags + 2].copy_from_slice(&flags.to_le_bytes());
        b
    }

    fn flags(l: &Layout, b: &[u8]) -> u16 {
        u16::from_le_bytes([b[l.flags], b[l.flags + 1]])
    }

    /// The rule once, marks counted; the input's Jump bit decides `held` (None: not known).
    fn rule(l: &Layout, lo: &mut [u8], actor: Option<&mut [u8]>, held: Option<bool>, extra: u32, recharge: Option<Duration>, s: &mut EntityState, gap: Duration) -> Vec<Part> {
        let mut input = vec![0u8; l.input_size as usize];
        if held == Some(true) {
            input[l.digital_input..l.digital_input + 8].copy_from_slice(&l.input_jump.to_le_bytes());
        }
        let held = held.map(|_| unsafe { l.jump_held(input.as_ptr()) });
        let mut marked = Vec::new();
        let mut mark = |p: Part| {
            marked.push(p);
            true
        };
        let actor = actor.map_or(std::ptr::null_mut(), |a| a.as_mut_ptr());
        unsafe { updraft_rule(l, &mut Player::new(lo.as_mut_ptr(), actor, &mut mark), held, extra, recharge, s, gap) }.unwrap();
        marked
    }

    #[test]
    fn layout_follows_the_reflection_on_both_input_layouts() {
        let [new, old] = both();
        assert_eq!((new.state, new.flags, new.loco_size), (0x59, 0xf8, 456));
        assert_eq!((new.seq_state, new.seq_abilities, new.abilities, new.actor_size), (0x1b1, 0xbc8, 0xc00, 3832));
        assert_eq!((new.follow_ups, new.fu_size, new.fu_count), (0x1d8, 0x1a8, 6));
        assert_eq!((new.fu_trigger, new.fu_sequence, new.fu_guid, new.fu_guid_len, new.fu_skill, new.fu_triggered), (0x18, 0x170, 0x174, 16, 0x190, 0x1a4));
        assert_eq!((new.falling, new.flying, new.gliding, new.last_state), (2, 3, 4, 11));
        assert_eq!((new.depleted, new.can_jump, new.seq_active, new.trigger_jump, new.input_jump), (1 << 6, 1 << 9, 1, 10, 1 << 32));
        assert_eq!((new.digital_input, old.digital_input), (0x3b8, 0x3b0));
        assert_eq!(Layout { digital_input: 0x3b8, ..old }, new, "only digitalInput moved");
        for l in both() {
            let mut input = vec![0u8; l.input_size as usize];
            assert!(!unsafe { l.jump_held(input.as_ptr()) });
            input[l.digital_input + 4] = 1; // bit 32
            assert!(unsafe { l.jump_held(input.as_ptr()) }, "{:#x}", l.digital_input);
        }
        assert_eq!(MAX_EXTRA_UPDRAFTS, 7);
    }

    #[test]
    fn layout_refuses_what_it_cannot_use() {
        let refused = |what: &str, tweak: &dyn Fn(&mut Vec<FakeType>)| {
            let e = Layout::resolve(&types(false, |v| tweak(v))).unwrap_err();
            assert!(e.contains(what), "{what}: {e}");
        };
        let named = |v: &mut Vec<FakeType>, name: &str| v.iter().position(|t| t.name == name).unwrap();
        refused("LocomotionFlags::Future = 12", &|v| {
            let i = named(v, "keen::ecs::LocomotionFlags");
            v[i].values.push(("Future", 12));
        });
        refused("LocomotionFlags has no values", &|v| {
            let i = named(v, "keen::ecs::LocomotionFlags");
            v[i].values.clear();
        });
        refused("DynamicLocomotion.flags is 4 bytes", &|v| {
            let i = named(v, "keen::ecs::LocomotionMask");
            let u32_ = named(v, "u32");
            v[i].size = 4;
            v[i].inner = Some(u32_);
        });
        refused("currentAbilityMask is not in", &|v| {
            let i = named(v, "keen::ecs::BaseActor");
            v[i].fields.retain(|f| f.0 != "currentAbilityMask");
        });
        refused("AbilityFlag::CanJump is not in", &|v| {
            let i = named(v, "keen::actor::AbilityFlag");
            v[i].values.retain(|x| x.0 != "CanJump");
        });
        refused("ActionSequenceFlags::IsActive = 8", &|v| {
            let i = named(v, "keen::actor::ActionSequenceFlags");
            v[i].values[0].1 = 8;
        });
        refused("PlayerInputType::Jump = 64", &|v| {
            let i = named(v, "keen::ecs::PlayerInputType");
            v[i].values[0].1 = 64;
        });
        refused("not 5 follow-ups of 424", &|v| {
            let i = named(v, "keen::StaticArray<keen::actor::FollowUp,6>");
            v[i].count = 5;
        });
        refused("eventGuid is no Guid", &|v| {
            let i = named(v, "keen::Guid");
            v[i].kind = kind::U64;
        });
        refused("PlayerInput is not in", &|v| {
            let i = named(v, "keen::ecs::PlayerInput");
            v[i].name = "keen::ecs::PlayerInputOld";
        });
    }

    #[test]
    fn gives_back_on_release_up_to_the_grant() {
        for l in both() {
            let s = &mut EntityState::default();
            let mut lo = loco(&l, l.gliding, l.depleted);
            assert!(rule(&l, &mut lo, None, Some(true), 2, None, s, Duration::ZERO).is_empty(), "held: nothing");
            assert_eq!(flags(&l, &lo), l.depleted);
            assert_eq!(rule(&l, &mut lo, None, Some(false), 2, None, s, Duration::ZERO), vec![Part::Locomotion], "marked before the write");
            assert_eq!(flags(&l, &lo), 1 << USED_SHIFT, "released: one back");
            lo[l.flags] |= l.depleted as u8; // the game releases it again
            rule(&l, &mut lo, None, Some(false), 2, None, s, Duration::ZERO);
            assert_eq!(flags(&l, &lo), 2 << USED_SHIFT);
            lo[l.flags] |= l.depleted as u8;
            rule(&l, &mut lo, None, Some(false), 2, None, s, Duration::ZERO);
            assert_eq!(flags(&l, &lo), (2 << USED_SHIFT) | l.depleted, "grant used up");
            lo[l.state] = 0;
            rule(&l, &mut lo, None, None, 2, None, s, Duration::ZERO);
            assert_eq!(flags(&l, &lo), l.depleted, "landing resets the count");
        }
    }

    #[test]
    fn gives_can_jump_back_while_an_updraft_waits() {
        for l in both() {
            let s = &mut EntityState::default();
            let mut actor = vec![0u8; l.actor_size as usize];
            actor[l.seq_state] = l.seq_active;
            let mut lo = loco(&l, l.gliding, l.depleted);
            rule(&l, &mut lo, Some(&mut actor), Some(true), 2, None, s, Duration::ZERO);
            assert_eq!(actor[l.seq_abilities + 1] & 2, 0, "nothing given back yet");
            let marked = rule(&l, &mut lo, Some(&mut actor), Some(false), 2, None, s, Duration::ZERO);
            assert_eq!(actor[l.seq_abilities + 1] & 2, 2, "CanJump in the sequence's mask");
            assert_eq!(actor[l.abilities + 1] & 2, 0);
            assert_eq!(marked, vec![Part::Locomotion, Part::Actor], "each component marked once, before its write");
        }
    }

    #[test]
    fn leaves_other_states_and_unknown_input_alone() {
        for l in both() {
            let s = &mut EntityState::default();
            let mut lo = loco(&l, l.falling, l.depleted);
            assert!(rule(&l, &mut lo, None, Some(false), 2, None, s, Duration::ZERO).is_empty());
            assert_eq!(flags(&l, &lo), l.depleted);
            let mut lo = loco(&l, l.gliding, l.depleted);
            rule(&l, &mut lo, None, None, 2, None, s, Duration::ZERO);
            assert_eq!(flags(&l, &lo), l.depleted);
            let mut lo = loco(&l, l.last_state + 1, l.depleted | (1 << USED_SHIFT));
            assert!(rule(&l, &mut lo, None, Some(false), 2, None, s, Duration::ZERO).is_empty(), "an unknown state");
        }
    }

    #[test]
    fn recharges_used_updrafts_while_gliding() {
        let tick = Duration::from_millis(100);
        let every = Some(tick * 3);
        for l in both() {
            let s = &mut EntityState::default();
            let mut lo = loco(&l, l.gliding, (2 << USED_SHIFT) | l.depleted);
            for _ in 0..2 {
                rule(&l, &mut lo, None, Some(true), 2, every, s, tick);
            }
            assert_eq!(flags(&l, &lo), (2 << USED_SHIFT) | l.depleted, "not yet");
            assert_eq!(s.progress, tick * 2);
            lo[l.state] = l.falling;
            rule(&l, &mut lo, None, Some(true), 2, every, s, tick);
            assert_eq!(s.progress, tick * 2, "falling without the glider keeps the progress");
            lo[l.state] = l.gliding;
            rule(&l, &mut lo, None, Some(true), 2, every, s, Duration::from_secs(60));
            assert_eq!(flags(&l, &lo), (1 << USED_SHIFT) | l.depleted, "one back: a long gap counts as MAX_RUN_GAP");
            assert_eq!(s.progress, Duration::ZERO);
            rule(&l, &mut lo, None, Some(false), 2, every, s, tick);
            assert_eq!(flags(&l, &lo) & l.depleted, 0, "the release frees it");
            rule(&l, &mut lo, None, Some(true), 2, every, s, tick);
            assert_eq!(s.progress, tick * 2, "the next one recharges from the release on");
            lo[l.state] = 0;
            rule(&l, &mut lo, None, None, 2, every, s, tick);
            assert_eq!(s.progress, Duration::ZERO, "the ground starts over");
            assert_eq!(flags(&l, &lo), 0);
        }
    }

    #[test]
    fn keeps_and_restores_the_updraft_opportunity_per_entity() {
        let l = layout(false);
        let s = &mut EntityState::default();
        let mut actor = vec![0u8; l.actor_size as usize];
        let fu = l.follow_ups + 2 * l.fu_size;
        actor[fu + l.fu_trigger..fu + l.fu_trigger + 2].copy_from_slice(&l.trigger_jump.to_le_bytes());
        actor[fu + l.fu_sequence] = 0x11;
        actor[fu + l.fu_skill] = 0x22;
        actor[fu + l.fu_guid] = 0x33;
        let mut lo = loco(&l, l.gliding, 0);
        assert!(rule(&l, &mut lo, Some(&mut actor), Some(true), 2, None, s, Duration::ZERO).is_empty(), "learning writes nothing");
        assert_eq!(s.opportunity.as_deref(), Some(&actor[fu..fu + l.fu_size]));
        // the updraft used it up and the game moved the follow-ups: the copy goes into a free slot
        let copy = actor[fu..fu + l.fu_size].to_vec();
        actor[fu..fu + l.fu_size].fill(0);
        lo = loco(&l, l.gliding, l.depleted);
        rule(&l, &mut lo, Some(&mut actor), Some(false), 2, None, s, Duration::ZERO);
        assert_eq!(&actor[l.follow_ups..l.follow_ups + l.fu_size], &copy[..], "written into the first free slot");
        // used again in place: marked unused
        actor[l.follow_ups + l.fu_triggered] = 1;
        rule(&l, &mut lo, Some(&mut actor), Some(true), 2, None, s, Duration::ZERO);
        assert_eq!(actor[l.follow_ups + l.fu_triggered], 0);
    }

    #[test]
    fn missing_program_only_waits_while_directory_is_unavailable() {
        assert_eq!(program_index(|| -1, || false), Ok(None));
        assert!(program_index(|| -1, || true).is_err_and(|why| why.contains(PROGRAM)));
        assert_eq!(program_index(|| 4, || panic!()), Ok(Some(4)));
        let index = std::cell::Cell::new(-1);
        assert_eq!(program_index(|| index.get(), || { index.set(3); true }), Ok(Some(3)));
    }

    #[test]
    fn landing_drops_the_previous_glides_follow_up() {
        let l = layout(false);
        let mut s = EntityState { opportunity: Some(vec![1; l.fu_size]), ..Default::default() };
        let mut lo = loco(&l, 0, 1 << USED_SHIFT);
        rule(&l, &mut lo, None, Some(false), 2, None, &mut s, Duration::ZERO);
        assert!(s.opportunity.is_none(), "a later glide must learn its own follow-up");
    }

    #[test]
    fn a_refused_mark_writes_nothing() {
        let l = layout(false);
        let mut lo = loco(&l, l.gliding, l.depleted);
        let mut refuse = |_| false;
        let r = unsafe { updraft_rule(&l, &mut Player::new(lo.as_mut_ptr(), std::ptr::null_mut(), &mut refuse), Some(false), 2, None, &mut EntityState::default(), Duration::ZERO) };
        assert_eq!(r, Err(Unmarked));
        assert_eq!(flags(&l, &lo), l.depleted);
    }

    #[test]
    fn grants_and_recharges_are_per_player() {
        set_movement(901, 1, 9);
        assert_eq!(grants().get(&901).copied(), Some(Grant { extra: MAX_EXTRA_UPDRAFTS, recharge: None }));
        assert!(ANY.load(Ordering::Relaxed));
        set_recharge(901, 10.0);
        set_recharge(902, f32::INFINITY);
        assert_eq!(grants().get(&901).and_then(|g| g.recharge), Some(Duration::from_secs(10)));
        assert!(!grants().contains_key(&902), "no recharge from an endless interval");
        set_movement(901, 0, 0);
        assert_eq!(grants().get(&901).copied(), Some(Grant { extra: 0, recharge: Some(Duration::from_secs(10)) }), "the recharge stays");
        set_recharge(901, 0.0);
        assert!(!grants().contains_key(&901));
    }

    /// The mirrors of kiln.world's structs have the offsets Kiln's ABI crate asserts (crates/sfi/kiln-abi, generated
    /// from native/core/abi/services/kiln_world.h), and `before` covers the header's functions up to game_program_find.
    #[test]
    fn kiln_world_mirrors_match_kiln_abi() {
        let abi = include_str!("../../../../../../crates/sfi/kiln-abi/src/layout.rs");
        let header = include_str!("../../../../../../native/core/abi/services/kiln_world.h");
        let want = |ty: &str, field: &str| -> usize {
            let key = format!("offset_of!(crate::services::kiln_world::{ty}, {field}) == ");
            let at = abi.find(&key).unwrap_or_else(|| panic!("kiln-abi has no {ty}.{field}")) + key.len();
            abi[at..].split(')').next().unwrap().trim().parse().unwrap()
        };
        let size = |ty: &str| -> usize {
            let key = format!("size_of::<crate::services::kiln_world::{ty}>() == ");
            let at = abi.find(&key).unwrap() + key.len();
            abi[at..].split(')').next().unwrap().trim().parse().unwrap()
        };
        macro_rules! check {
            ($mirror:ty, $abi:literal, $($field:ident),+) => {
                $(assert_eq!(std::mem::offset_of!($mirror, $field), want($abi, stringify!($field)), concat!($abi, ".", stringify!($field)));)+
            };
        }
        check!(KilnWorldApi, "KilnWorldApi", header, game_program_find, game_program_info, game_programs_status, lab_parallel, game_program_wrap, game_program_unwrap, game_wrap_info, game_wraps_release, game_slice_run_original, wrap_original, in_program, game_program_list, game_slice_iterate, game_slice_slot, game_slice_mark);
        check!(GameSlice, "KilnGameSlice", size, world_kind, program_ctx, count, thread_is_world, entity_ids, entity_stride, program_index, step, program, stage, reserved, internal);
        check!(GameProgramInfo, "KilnGameProgramInfo", size, world_kind, index, id, name, desc_flags, entry_flags, update_rva, flags, wraps, faults, slices, entities, forwarded);
        check!(GameWrapInfo, "KilnGameWrapInfo", size, state, disabled, reason, world_kind, stage, priority, program_index, program, calls, entities, faults, overruns, total_ns, threads, fault_code, remove_queued, gone, running, detail);
        assert_eq!(std::mem::size_of::<GameSlice>(), size("KilnGameSlice"));
        assert_eq!(std::mem::size_of::<GameProgramInfo>(), size("KilnGameProgramInfo"));
        assert_eq!(std::mem::size_of::<GameWrapInfo>(), size("KilnGameWrapInfo"));
        // the C header: `before` is every function pointer of KilnWorldApi ahead of game_program_find
        let body = &header[header.find("typedef struct KilnWorldApi {").unwrap()..];
        let body = &body[..body.find("game_program_find)").unwrap()];
        let body = &body[..body.rfind('\n').unwrap()];
        let before = (std::mem::offset_of!(KilnWorldApi, game_program_find) - std::mem::offset_of!(KilnWorldApi, before)) / std::mem::size_of::<Fp>();
        assert_eq!(body.matches("(KILN_CALL*").count(), before);
        let api = include_str!("../../../../../../native/core/abi/kiln_api.h");
        assert!(api.contains(&format!("KILN_WORLD_SERVER = {KILN_WORLD_SERVER},")));
        // the ABI values used here
        for (name, value) in [("KILN_WRAP_BEFORE", KILN_WRAP_BEFORE as i64), ("KILN_WRAP_PENDING", KILN_WRAP_PENDING as i64), ("KILN_WRAP_ACTIVE", KILN_WRAP_ACTIVE as i64), ("KILN_WRAP_OK", KILN_WRAP_OK as i64), ("KILN_GAME_LIST_READ", KILN_GAME_LIST_READ as i64), ("KILN_GAME_LIST_WRITE", KILN_GAME_LIST_WRITE as i64), ("KILN_GAME_PROGRAM_NO_UPDATE", KILN_GAME_PROGRAM_NO_UPDATE as i64), ("KILN_GAME_PROGRAM_NO_VIEW", KILN_GAME_PROGRAM_NO_VIEW as i64)] {
            let key = format!("{name} = ");
            let at = header.find(&key).unwrap_or_else(|| panic!("kiln_world.h has no {name}")) + key.len();
            let text: String = header[at..].chars().take_while(|c| c.is_ascii_alphanumeric()).collect();
            let text = text.trim_end_matches('u');
            let got = text.strip_prefix("0x").map_or_else(|| text.parse().unwrap(), |h| i64::from_str_radix(h, 16).unwrap());
            assert_eq!(got, value, "{name}");
        }
        assert!(header.contains(&format!("#define KILN_WORLD_VERSION {WORLD_VERSION}u")));
    }
}
