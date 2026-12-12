//! The extra-updraft rule, shared by the addon (the client's predicted copy of its player)
//! and the core (the server's copy, which decides: a lift the server's copy refuses never
//! happens). Both run it on their copy right before the game's glider system, from the
//! same tick's input, so both decide the same. Research: docs/research/locomotion.md.
//!
//! `keen::ecs::DynamicLocomotion` (456 bytes): +0x59 `state` (`LocomotionState`), +0xf8
//! `flags` (`LocomotionMask` u16; bit 6 IsUpdraftDepleted). The glider system releases the
//! updraft on a new Jump press while the actor glides and IsUpdraftDepleted is clear, then
//! sets it; while it is clear the updraft charges by itself (the HUD icon fills). So an
//! extra updraft is given back on release: gliding, flag set, Jump up: clear the flag, and
//! the next charge starts. The count lives in unused bits of the flags (`LocomotionFlags`
//! ends at bit 8), which the client's rollback saves and restores with the simulated state;
//! the rule is a level, not an edge, so a replayed tick decides the same.
//!
//! The updraft also needs the actor's ability CanJump (`FUN_..21bb70(actor, 9)`), and the
//! updraft sequence (`Movement_Tool_HangGlider_Updraft_Skill`) leaves the glide without it:
//! its EnableAbilityEvents set a list without CanJump, then an empty one at 1.6 s. So while
//! a given-back updraft waits, the rule puts CanJump back into the mask in use: while a
//! sequence plays (`currentAction.playbackContext.state` bit 0) the game reads
//! `currentAction.playbackContext.abilityMask`, otherwise `currentAbilityMask`.
//!
//! And the Jump press only plays the updraft through an action opportunity: the glide's
//! start sequence (`Movement_Tool_HangGlider_Start`) runs `SetActionOportunity` at 0.3 s
//! (triggered by Jump, needs the Updraft skill, follow-up: the updraft sequence, with its
//! cost). It lands in `currentAction.playbackContext.followUps` (6 `actor::FollowUp` of
//! 0x1a8 bytes) and is used up by the updraft. The rule keeps a copy of it per actor from
//! before the first updraft and puts it back while a given-back updraft waits.

/// `DynamicLocomotion` size, state and flags offsets
pub const LOCOMOTION_SIZE: usize = 456;
pub const STATE: usize = 0x59;
pub const FLAGS: usize = 0xf8;
pub const UPDRAFT_DEPLETED: u16 = 1 << 6;
/// unused bits of the flags: extra updrafts given in this air time (12-14)
pub const USED_SHIFT: u16 = 12;
pub const USED_MASK: u16 = 0b111 << USED_SHIFT;
/// most extra updrafts per air time the count can hold
pub const MAX_EXTRA_UPDRAFTS: u32 = 7;
/// Glider-system runs since the last extra updraft came back (u16), in the padding after
/// `isFastEnoughForTurn` (+0xfa) and before +0x100: the recharge of [`updraft_rule`].
pub const RECHARGE: usize = 0xfc;
/// Glider-system runs per second: the simulation's fixed tick (measured in game, see
/// docs/research/locomotion.md). Recharge intervals are counted in runs, so the client's
/// prediction and the server's copy decide the same.
pub const RUNS_PER_SECOND: f32 = 60.0;

/// A recharge interval in glider-system runs (0: none).
pub fn recharge_runs(seconds: f32) -> u32 {
    if seconds > 0.0 && seconds.is_finite() {
        ((seconds * RUNS_PER_SECOND).round() as u32).clamp(1, u16::MAX as u32)
    } else {
        0
    }
}
/// `keen::ecs::BaseActor` / server `Actor` (same layout): +0x1b1
/// `currentAction.playbackContext.state` (bit 0: a sequence plays), +0xbc8 its `abilityMask`,
/// +0xc00 `currentAbilityMask`; `actor::AbilityFlag::CanJump` = 9
pub const ACTOR_SIZE: usize = 0xc08;
pub const ACTOR_SEQUENCE_STATE: usize = 0x1b1;
pub const ACTOR_SEQUENCE_ABILITIES: usize = 0xbc8;
pub const ACTOR_ABILITIES: usize = 0xc00;
pub const CAN_JUMP: u32 = 9;
/// `currentAction.playbackContext.followUps`: 6 `actor::FollowUp` (0x1a8 bytes): +0x18
/// `context.triggerType` (u16 `ActionSequenceTrigger`, Jump = 10), +0x170
/// `preconfiguredSequence`, +0x174 `eventGuid`, +0x190 `requiredSkill`, +0x1a4 `wasTriggered`
pub const FOLLOW_UPS: usize = 0x1d8;
pub const FOLLOW_UP_SIZE: usize = 0x1a8;
pub const FOLLOW_UP_COUNT: usize = 6;
const FU_TRIGGER: usize = 0x18;
const FU_SEQUENCE: usize = 0x170;
const FU_GUID: usize = 0x174;
const FU_SKILL: usize = 0x190;
const FU_TRIGGERED: usize = 0x1a4;
const TRIGGER_JUMP: u16 = 10;
/// the updraft opportunity of each actor, copied before its first updraft (actor address,
/// bytes); restores logged per actor and kind
static OPPORTUNITIES: std::sync::Mutex<Vec<(usize, Vec<u8>)>> = std::sync::Mutex::new(Vec::new());
static RESTORES_LOGGED: std::sync::Mutex<Vec<(usize, u8)>> = std::sync::Mutex::new(Vec::new());
/// `ecs::PlayerInputType::Jump`: a bit of the digital input mask
pub const INPUT_JUMP: u32 = 32;

/// `LocomotionState` values
pub const FALLING: u8 = 2;
pub const FLYING: u8 = 3;
pub const HANG_GLIDING: u8 = 4;
pub const LAST_STATE: u8 = 11;

/// Runs the rule on a `DynamicLocomotion`. `jump_held`: Jump is down in this tick's input
/// (None if unknown: then only the reset on the ground runs).
///
/// # Safety
/// `locomotion` must point at a live `DynamicLocomotion` of the simulation about to run.
/// `actor`: the player's `BaseActor` (null: abilities are left alone).
pub unsafe fn updraft_rule(locomotion: *mut u8, actor: *mut u8, jump_held: Option<bool>, extra: u32, recharge: u32) {
    updraft_rule_at(locomotion.add(STATE), locomotion.add(FLAGS) as *mut u16, jump_held, extra);
    recharge_rule(locomotion, extra, recharge);
    let f = *(locomotion.add(FLAGS) as *const u16);
    if !actor.is_null() && *locomotion.add(STATE) == HANG_GLIDING && f & UPDRAFT_DEPLETED == 0 && f & USED_MASK == 0 {
        learn_opportunity(actor);
    }
    if !actor.is_null() && *locomotion.add(STATE) == HANG_GLIDING && f & UPDRAFT_DEPLETED == 0 && f & USED_MASK != 0 {
        restore_opportunity(actor);
        let mask = if *actor.add(ACTOR_SEQUENCE_STATE) & 1 != 0 { ACTOR_SEQUENCE_ABILITIES } else { ACTOR_ABILITIES };
        let abilities = actor.add(mask) as *mut u32;
        if *abilities & (1 << CAN_JUMP) == 0 {
            *abilities |= 1 << CAN_JUMP;
        }
    }
}

/// [`updraft_rule`] on any copy of the state and flags (the server keeps them in
/// `DynamicNetworkLocomotion`: +0x24 state, +0x26 flags).
///
/// # Safety
/// Both pointers must be live.
pub unsafe fn updraft_rule_at(state: *const u8, flags: *mut u16, jump_held: Option<bool>, extra: u32) {
    let state = *state;
    if state > LAST_STATE {
        return;
    }
    let f = *flags;
    if !matches!(state, FALLING | FLYING | HANG_GLIDING) {
        // on the ground (or climbing, swimming): a new air time
        if f & USED_MASK != 0 {
            *flags = f & !USED_MASK;
        }
        return;
    }
    let used = ((f & USED_MASK) >> USED_SHIFT) as u32;
    if state == HANG_GLIDING && f & UPDRAFT_DEPLETED != 0 && jump_held == Some(false) && used < extra.min(MAX_EXTRA_UPDRAFTS) {
        *flags = (f & !(UPDRAFT_DEPLETED | USED_MASK)) | (((used + 1) as u16) << USED_SHIFT);
    }
}

/// Gives used extra updrafts back over time while the player glides: every `recharge`
/// glider-system runs one comes back (the count of used ones drops by one), so the next
/// release frees it ([`updraft_rule_at`]). On the ground the counter starts over.
///
/// # Safety
/// `locomotion` must point at a live `DynamicLocomotion`.
pub unsafe fn recharge_rule(locomotion: *mut u8, extra: u32, recharge: u32) {
    let counter = locomotion.add(RECHARGE) as *mut u16;
    let state = *locomotion.add(STATE);
    let flags = locomotion.add(FLAGS) as *mut u16;
    let used = (*flags & USED_MASK) >> USED_SHIFT;
    if state != HANG_GLIDING || recharge == 0 || extra == 0 || used == 0 {
        // nothing to recharge; in the air without the glider the progress is kept
        if !matches!(state, FALLING | FLYING | HANG_GLIDING) || used == 0 || recharge == 0 {
            *counter = 0;
        }
        return;
    }
    let runs = *counter as u32 + 1;
    if runs >= recharge {
        *flags = (*flags & !USED_MASK) | ((used - 1) << USED_SHIFT);
        *counter = 0;
    } else {
        *counter = runs as u16;
    }
}

/// What the HUD shows while the player is in the air with extra updrafts: updrafts left
/// (the game's own one counts while it is not depleted) and the recharge progress of the
/// next one (0 to 1; 0 when nothing recharges).
///
/// # Safety
/// `locomotion` must point at a live `DynamicLocomotion`.
pub unsafe fn updraft_status(locomotion: *const u8, extra: u32, recharge: u32) -> Option<(u32, f32)> {
    let state = *locomotion.add(STATE);
    if extra == 0 || !matches!(state, FALLING | FLYING | HANG_GLIDING) {
        return None;
    }
    let flags = *(locomotion.add(FLAGS) as *const u16);
    let used = ((flags & USED_MASK) >> USED_SHIFT) as u32;
    let left = extra.min(MAX_EXTRA_UPDRAFTS).saturating_sub(used) + u32::from(flags & UPDRAFT_DEPLETED == 0);
    let progress = if recharge > 0 && used > 0 { *(locomotion.add(RECHARGE) as *const u16) as f32 / recharge as f32 } else { 0.0 };
    Some((left, progress.min(1.0)))
}

unsafe fn follow_up(actor: *mut u8, i: usize) -> *mut u8 {
    actor.add(FOLLOW_UPS + i * FOLLOW_UP_SIZE)
}

/// The glide's updraft opportunity: Jump, needs a skill, not used yet.
unsafe fn is_updraft_opportunity(fu: *const u8) -> bool {
    *(fu.add(FU_TRIGGER) as *const u16) == TRIGGER_JUMP && *(fu.add(FU_SKILL) as *const u32) != 0 && *(fu.add(FU_SEQUENCE) as *const u32) != 0
}

unsafe fn learn_opportunity(actor: *mut u8) {
    for i in 0..FOLLOW_UP_COUNT {
        let fu = follow_up(actor, i);
        if is_updraft_opportunity(fu) && *fu.add(FU_TRIGGERED) == 0 {
            let bytes = std::slice::from_raw_parts(fu, FOLLOW_UP_SIZE).to_vec();
            let mut all = OPPORTUNITIES.lock().unwrap();
            match all.iter_mut().find(|o| o.0 == actor as usize) {
                Some(o) if o.1 == bytes => {}
                Some(o) => o.1 = bytes,
                None => {
                    crate::log!("movement: actor {:#x}: updraft opportunity in slot {i} (sequence {:#x}, skill {:#x})", actor as usize, *(fu.add(FU_SEQUENCE) as *const u32), *(fu.add(FU_SKILL) as *const u32));
                    all.push((actor as usize, bytes));
                }
            }
            return;
        }
    }
}

unsafe fn restore_opportunity(actor: *mut u8) {
    let Some(copy) = OPPORTUNITIES.lock().unwrap().iter().find(|o| o.0 == actor as usize).map(|o| o.1.clone()) else { return };
    let guid = &copy[FU_GUID..FU_GUID + 16];
    let log_once = |kind: u8, text: String| {
        let mut logged = RESTORES_LOGGED.lock().unwrap();
        if !logged.contains(&(actor as usize, kind)) {
            logged.push((actor as usize, kind));
            crate::log!("movement: actor {:#x}: {text}", actor as usize);
        }
    };
    for i in 0..FOLLOW_UP_COUNT {
        let fu = follow_up(actor, i);
        if std::slice::from_raw_parts(fu.add(FU_GUID), 16) == guid && *(fu.add(FU_SEQUENCE) as *const u32) == *(copy.as_ptr().add(FU_SEQUENCE) as *const u32) {
            if *fu.add(FU_TRIGGERED) != 0 {
                *fu.add(FU_TRIGGERED) = 0;
                log_once(1, format!("updraft opportunity in slot {i} marked unused again"));
            }
            return;
        }
    }
    for i in 0..FOLLOW_UP_COUNT {
        let fu = follow_up(actor, i);
        if *(fu.add(FU_SEQUENCE) as *const u32) == 0 && *(fu.add(FU_TRIGGER) as *const u16) == 0 {
            std::ptr::copy_nonoverlapping(copy.as_ptr(), fu, FOLLOW_UP_SIZE);
            *fu.add(FU_TRIGGERED) = 0;
            log_once(2, format!("updraft opportunity written into free slot {i}"));
            return;
        }
    }
    log_once(3, "no free follow-up slot for the updraft opportunity".into());
}

#[cfg(test)]
mod tests {
    use super::*;

    fn loco(state: u8, flags: u16) -> Vec<u8> {
        let mut l = vec![0u8; LOCOMOTION_SIZE];
        l[STATE] = state;
        l[FLAGS..FLAGS + 2].copy_from_slice(&flags.to_le_bytes());
        l
    }

    fn flags(l: &[u8]) -> u16 {
        u16::from_le_bytes([l[FLAGS], l[FLAGS + 1]])
    }

    #[test]
    fn gives_back_on_release_up_to_the_grant() {
        let mut l = loco(HANG_GLIDING, UPDRAFT_DEPLETED);
        unsafe { updraft_rule(l.as_mut_ptr(), std::ptr::null_mut(), Some(true), 2, 0) };
        assert_eq!(flags(&l), UPDRAFT_DEPLETED, "held: nothing");
        unsafe { updraft_rule(l.as_mut_ptr(), std::ptr::null_mut(), Some(false), 2, 0) };
        assert_eq!(flags(&l), 1 << USED_SHIFT, "released: one back");
        l[FLAGS] |= UPDRAFT_DEPLETED as u8; // the game releases it again
        unsafe { updraft_rule(l.as_mut_ptr(), std::ptr::null_mut(), Some(false), 2, 0) };
        assert_eq!(flags(&l), 2 << USED_SHIFT);
        l[FLAGS] |= UPDRAFT_DEPLETED as u8;
        unsafe { updraft_rule(l.as_mut_ptr(), std::ptr::null_mut(), Some(false), 2, 0) };
        assert_eq!(flags(&l), (2 << USED_SHIFT) | UPDRAFT_DEPLETED, "grant used up");
        l[STATE] = 0;
        unsafe { updraft_rule(l.as_mut_ptr(), std::ptr::null_mut(), None, 2, 0) };
        assert_eq!(flags(&l), UPDRAFT_DEPLETED, "landing resets the count");
    }

    #[test]
    fn gives_can_jump_back_while_an_updraft_waits() {
        let mut actor = vec![0u8; ACTOR_SIZE];
        actor[ACTOR_SEQUENCE_STATE] = 1;
        let mut l = loco(HANG_GLIDING, UPDRAFT_DEPLETED);
        unsafe { updraft_rule(l.as_mut_ptr(), actor.as_mut_ptr(), Some(true), 2, 0) };
        assert_eq!(actor[ACTOR_SEQUENCE_ABILITIES + 1] & 2, 0, "nothing given back yet");
        unsafe { updraft_rule(l.as_mut_ptr(), actor.as_mut_ptr(), Some(false), 2, 0) };
        assert_eq!(actor[ACTOR_SEQUENCE_ABILITIES + 1] & 2, 2, "CanJump in the sequence's mask");
        assert_eq!(actor[ACTOR_ABILITIES + 1] & 2, 0);
    }

    #[test]
    fn leaves_other_states_and_unknown_input_alone() {
        let mut l = loco(FALLING, UPDRAFT_DEPLETED);
        unsafe { updraft_rule(l.as_mut_ptr(), std::ptr::null_mut(), Some(false), 2, 0) };
        assert_eq!(flags(&l), UPDRAFT_DEPLETED);
        let mut l = loco(HANG_GLIDING, UPDRAFT_DEPLETED);
        unsafe { updraft_rule(l.as_mut_ptr(), std::ptr::null_mut(), None, 2, 0) };
        assert_eq!(flags(&l), UPDRAFT_DEPLETED);
    }

    #[test]
    fn recharges_used_updrafts_while_gliding() {
        let mut l = loco(HANG_GLIDING, (2 << USED_SHIFT) | UPDRAFT_DEPLETED);
        assert_eq!(unsafe { updraft_status(l.as_ptr(), 2, 3) }, Some((0, 0.0)), "all used");
        for _ in 0..2 {
            unsafe { updraft_rule(l.as_mut_ptr(), std::ptr::null_mut(), Some(true), 2, 3) };
        }
        assert_eq!(flags(&l), (2 << USED_SHIFT) | UPDRAFT_DEPLETED, "not yet");
        let (left, progress) = unsafe { updraft_status(l.as_ptr(), 2, 3) }.unwrap();
        assert_eq!(left, 0);
        assert!((progress - 2.0 / 3.0).abs() < 1e-6);
        unsafe { updraft_rule(l.as_mut_ptr(), std::ptr::null_mut(), Some(true), 2, 3) };
        assert_eq!(flags(&l), (1 << USED_SHIFT) | UPDRAFT_DEPLETED, "one back after 3 runs");
        assert_eq!(unsafe { updraft_status(l.as_ptr(), 2, 3) }, Some((1, 0.0)));
        unsafe { updraft_rule(l.as_mut_ptr(), std::ptr::null_mut(), Some(false), 2, 3) };
        assert_eq!(flags(&l) & UPDRAFT_DEPLETED, 0, "the release frees it");
        l[STATE] = 0;
        unsafe { updraft_rule(l.as_mut_ptr(), std::ptr::null_mut(), None, 2, 3) };
        assert_eq!(u16::from_le_bytes([l[RECHARGE], l[RECHARGE + 1]]), 0, "the ground starts over");
        assert_eq!(unsafe { updraft_status(l.as_ptr(), 2, 3) }, None);
        assert_eq!(recharge_runs(10.0), 600);
        assert_eq!(recharge_runs(0.0), 0);
    }
}
