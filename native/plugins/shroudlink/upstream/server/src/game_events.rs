//! Game events for mods: every event the server's ECS raises, read from the game's own
//! event queues right before the game dispatches them.
//!
//! Events are reserved with `FUN_1405f6bb0(queue, typeHash, size, extra)`, which appends
//! a record to a per-thread queue `{ data, capacity, used: u32 }` (0x18 bytes):
//! `[u32 typeHash][u16 extra][u8 size][u8 0][payload, padded to 8]`. The caller fills the
//! payload afterwards. Once per frame `FUN_1406ba490(scheduler)` walks all queues
//! (`scheduler + 0xeb9ef0`: array, `+ 0xeb9ef8`: count, read from its own instruction),
//! calls the handlers registered per type and empties them; we read the queues on entry,
//! when every record is complete. Found with a hardware write watchpoint on a queue's
//! `used` field (the only code that sets it to 0).

use std::sync::{Mutex, OnceLock};

use chestsort_common::log;
use retour::GenericDetour;

use crate::hooks;
use crate::mods;

type DispatchFn = unsafe extern "system" fn(scheduler: *mut u8);

static HOOK: OnceLock<GenericDetour<DispatchFn>> = OnceLock::new();
/// Offset of the queue count in the scheduler; the array pointer sits 8 bytes before it.
static COUNT_OFFSET: OnceLock<usize> = OnceLock::new();
/// `cmp qword ptr [rcx + disp32], r13` at this offset of the dispatcher holds the count offset.
const COUNT_DISP_AT: usize = 0x16;
const QUEUE_SIZE: usize = 0x18;
/// Records larger than this are not events (the allocator refuses them).
const MAX_PAYLOAD: usize = 0x100;

/// The records of one queue's bytes: (type hash, payload).
pub fn records(bytes: &[u8]) -> Vec<(u32, &[u8])> {
    let mut out = Vec::new();
    let mut at = 0;
    while at + 8 <= bytes.len() {
        let hash = u32::from_le_bytes(bytes[at..at + 4].try_into().unwrap());
        let size = bytes[at + 6] as usize;
        let padded = (size + 7) & !7;
        if size >= MAX_PAYLOAD || at + 8 + padded > bytes.len() {
            break; // not a record layout we know: stop rather than misread
        }
        out.push((hash, &bytes[at + 8..at + 8 + size]));
        at += 8 + padded;
    }
    out
}

/// Research: with a `shroudlink_probe` file, log each player's component types at login.
pub fn probing() -> bool {
    static PROBE: OnceLock<bool> = OnceLock::new();
    *PROBE.get_or_init(|| chestsort_common::game_dir().join("shroudlink_probe").exists())
}

/// Logins feed the core's player list; with a probe file the components are logged too.
fn track_logins(events: &[(u32, &[u8])]) {
    let login = shroudlink_sdk::events::hash_of("LoginEvent");
    for (hash, data) in events {
        if Some(*hash) != login || data.len() < 4 {
            continue;
        }
        let player = u32::from_le_bytes(data[..4].try_into().unwrap());
        crate::world::on_login(player);
        if !probing() {
            continue;
        }
        crate::world_ctx::with(|ctx| unsafe {
            let game = crate::events::game();
            if let Some(record) = game.entity_record(ctx, player) {
                let list: Vec<String> = (0..crate::game::MAX_COMPONENT_TYPES).filter_map(|i| record.component(i).map(|(_, size)| format!("{i}:{size}"))).collect();
                log!("probe: player {player} components {}", list.join(" "));
                let words: Vec<String> = (0..0x20usize)
                    .map(|i| {
                        let w = *(ctx as *const usize).add(i);
                        let idx = if w > 0x10000 { *(w as *const u16) as i64 } else { -1 };
                        format!("{i:#x}={w:#x}/{idx}")
                    })
                    .collect();
                log!("probe: ctx {}", words.join(" "));
            }
        });
    }
}

/// Research (probe file): which event types go by, logged every 5 s.
fn count_types(events: &[(u32, &[u8])]) {
    static SEEN: std::sync::Mutex<Option<(std::time::Instant, std::collections::BTreeMap<u32, u32>)>> = std::sync::Mutex::new(None);
    let mut seen = SEEN.lock().unwrap();
    let (since, counts) = seen.get_or_insert_with(|| (std::time::Instant::now(), Default::default()));
    for (hash, _) in events {
        *counts.entry(*hash).or_default() += 1;
    }
    if since.elapsed() >= std::time::Duration::from_secs(5) && !counts.is_empty() {
        let list: Vec<String> = counts.iter().map(|(h, n)| format!("{}:{n}", shroudlink_sdk::events::name_of(*h).unwrap_or("?"))).collect();
        log!("probe: events {}", list.join(" "));
        *seen = None;
    }
}

/// Events mods raised (type hash, payload), appended to the game's queues right before
/// its next dispatch.
#[cfg(not(feature = "kiln"))] // kiln: Kiln's build queues `Raised` (below)
static RAISED: Mutex<Vec<(u32, Vec<u8>)>> = Mutex::new(Vec::new());

/// kiln: an event a mod raised, waiting for the next dispatch, where kiln.types posts it.
#[cfg(feature = "kiln")]
struct Raised {
    hash: u32,
    payload: Vec<u8>,
    /// dispatches that found no room for it in the game's queue
    tries: u8,
}
#[cfg(feature = "kiln")]
static RAISED: Mutex<Vec<Raised>> = Mutex::new(Vec::new());
/// kiln: raised events waiting at most (Kiln's own bound; upstream's queue has none).
#[cfg(feature = "kiln")]
const MAX_RAISED: usize = 256;
/// kiln: dispatches a raised event waits for room in the game's queue before it is dropped (upstream: forever).
#[cfg(feature = "kiln")]
const MAX_TRIES: u8 = 8;
/// kiln: raised events kiln.types posted, per type hash (the self-test reads it).
#[cfg(feature = "kiln")]
static POSTS: Mutex<std::collections::BTreeMap<u32, u32>> = Mutex::new(std::collections::BTreeMap::new());

/// SDK `Game::raise_event`: only known types, with the size the game gives them.
/// kiln: the event types and their sizes are kiln.types' for the running build (upstream: the SDK's table for one
/// build); kiln.types posts the event at the next dispatch (`post_raised`), checking it against the world's streams.
#[cfg(feature = "kiln")]
pub unsafe extern "C" fn api_raise_event(hash: u32, data: *const u8, len: usize) -> bool {
    if HOOK.get().is_none() || data.is_null() || len == 0 || len >= MAX_PAYLOAD {
        return false;
    }
    let Some(types) = crate::kiln_svc::types() else { return false };
    let payload = std::slice::from_raw_parts(data, len);
    RAISED.lock().is_ok_and(|mut raised| queue(&mut raised, &types, types.events(), hash, payload))
}

/// kiln: queues `payload` when `hash` is an ECS event type of this build and the payload is all of it.
#[cfg(feature = "kiln")]
fn queue(raised: &mut Vec<Raised>, types: &crate::kiln_svc::Types, events: &std::collections::HashSet<crate::kiln_svc::TypeRef>, hash: u32, payload: &[u8]) -> bool {
    if payload.is_empty() || payload.len() >= MAX_PAYLOAD || raised.len() >= MAX_RAISED {
        return false;
    }
    if types.event_size(hash, events) != Some(payload.len() as u32) {
        return false;
    }
    raised.push(Raised { hash, payload: payload.to_vec(), tries: 0 });
    true
}

/// kiln: posts every raised event in order with `post` (Kiln's result code). One the game's queue has no room for
/// waits for the next dispatch, up to [`MAX_TRIES`]; every other one is done: `done(hash, result)`.
#[cfg(feature = "kiln")]
fn post_all(raised: &mut Vec<Raised>, mut post: impl FnMut(u32, &[u8]) -> i32, mut done: impl FnMut(u32, i32)) {
    raised.retain_mut(|e| {
        let rc = post(e.hash, &e.payload);
        if rc == crate::kiln_svc::KILN_ERR_BUFFER_TOO_SMALL {
            e.tries += 1;
            if e.tries < MAX_TRIES {
                return true;
            }
        }
        done(e.hash, rc);
        false
    });
}

/// kiln: where upstream appends the raised events to the game's queues: after the mods got this dispatch's events,
/// before the game's dispatcher runs (on the server tick thread: SimStep calls the dispatcher). kiln.types appends
/// to the queue this dispatcher walks, so the game handles them in this pass, as upstream's.
#[cfg(feature = "kiln")]
unsafe fn post_raised() {
    let Ok(mut raised) = RAISED.try_lock() else { return };
    if raised.is_empty() {
        return;
    }
    let Some(types) = crate::kiln_svc::types() else {
        raised.clear();
        return;
    };
    let world = crate::kiln_svc::server_world();
    post_all(&mut raised, |hash, payload| types.post(world, hash, payload), |hash, rc| {
        let name = shroudlink_sdk::events::name_of(hash).unwrap_or("event");
        if rc == crate::kiln::KILN_OK {
            let Ok(mut posted) = POSTS.lock() else { return };
            let n = posted.entry(hash).or_default();
            *n += 1;
            if *n == 1 {
                log!("game events: kiln.types posted the first raised {name} ({hash:#010x})");
            }
        } else {
            static SAID: Mutex<Vec<(u32, i32)>> = Mutex::new(Vec::new());
            if SAID.lock().is_ok_and(|mut said| !said.contains(&(hash, rc)) && {
                said.push((hash, rc));
                true
            }) {
                log!("game events: a raised {name} ({hash:#010x}) was dropped: kiln.types did not post it ({})", crate::kiln_svc::result_text(rc));
            }
        }
    });
}

/// kiln: how many raised events of this type kiln.types posted so far.
#[cfg(feature = "kiln")]
pub fn posted(hash: u32) -> u32 {
    POSTS.lock().map_or(0, |p| p.get(&hash).copied().unwrap_or(0))
}

#[cfg(not(feature = "kiln"))]
pub unsafe extern "C" fn api_raise_event(hash: u32, data: *const u8, len: usize) -> bool {
    if HOOK.get().is_none() || data.is_null() || len >= MAX_PAYLOAD {
        return false;
    }
    let known = shroudlink_sdk::events::EVENT_TYPES.iter().find(|e| e.0 == hash);
    if known.is_none_or(|e| e.2 as usize != len) {
        return false;
    }
    let payload = std::slice::from_raw_parts(data, len).to_vec();
    RAISED.lock().map(|mut r| r.push((hash, payload))).is_ok()
}

/// Appends the raised events to a queue with room, as `FUN_1405f6bb0` reserves records:
/// the header's `extra` (the raising system) is copied from a record already in that
/// queue. An event that finds no room waits for the next dispatch.
#[cfg(not(feature = "kiln"))]
unsafe fn append_raised(array: *const u8, count: usize) {
    let Ok(mut raised) = RAISED.try_lock() else { return };
    raised.retain(|(hash, payload)| {
        let padded = (payload.len() + 7) & !7;
        for i in 0..count.min(256) {
            let queue = array.add(i * QUEUE_SIZE) as *mut u8;
            let data = *(queue as *const *mut u8);
            let capacity = *(queue.add(8) as *const u64) as usize; // kiln-game-value: kept: upstream's standalone build only (cfg not kiln); Kiln's build posts raised events through kiln.types
            let used = *(queue.add(0x10) as *const u32) as usize; // kiln-game-value: kept: upstream's standalone build only (cfg not kiln); Kiln's build posts raised events through kiln.types
            if data.is_null() || used == 0 || used + 8 + padded > capacity {
                continue;
            }
            let extra = *(data.add(4) as *const u16); // kiln-game-value: kept: upstream's standalone build only (cfg not kiln); Kiln's build posts raised events through kiln.types
            let at = data.add(used);
            *(at as *mut u32) = *hash;
            *(at.add(4) as *mut u16) = extra; // kiln-game-value: kept: upstream's standalone build only (cfg not kiln); Kiln's build posts raised events through kiln.types
            *at.add(6) = payload.len() as u8; // kiln-game-value: kept: upstream's standalone build only (cfg not kiln); Kiln's build posts raised events through kiln.types
            *at.add(7) = 0; // kiln-game-value: kept: upstream's standalone build only (cfg not kiln); Kiln's build posts raised events through kiln.types
            std::ptr::write_bytes(at.add(8), 0, padded); // kiln-game-value: kept: upstream's standalone build only (cfg not kiln); Kiln's build posts raised events through kiln.types
            std::ptr::copy_nonoverlapping(payload.as_ptr(), at.add(8), payload.len()); // kiln-game-value: kept: upstream's standalone build only (cfg not kiln); Kiln's build posts raised events through kiln.types
            *(queue.add(0x10) as *mut u32) = (used + 8 + padded) as u32; // kiln-game-value: kept: upstream's standalone build only (cfg not kiln); Kiln's build posts raised events through kiln.types
            return false;
        }
        true
    });
}

unsafe extern "system" fn dispatch_hook(scheduler: *mut u8) {
    // always read: logins feed the player list
    {
        let offset = *COUNT_OFFSET.get().unwrap();
        let count = *(scheduler.add(offset) as *const usize);
        let array = *(scheduler.add(offset - 8) as *const *const u8);
        let mut events = Vec::new();
        for i in 0..count.min(256) {
            let queue = array.add(i * QUEUE_SIZE);
            let data = *(queue as *const *const u8);
            let used = *(queue.add(0x10) as *const u32) as usize;
            if data.is_null() || used == 0 {
                continue;
            }
            let all = records(std::slice::from_raw_parts(data, used));
            track_logins(&all);
            if probing() {
                count_types(&all);
            }
            events.extend(all.into_iter().filter(|(hash, _)| mods::wants_game_event(*hash)));
        }
        if !events.is_empty() {
            mods::game_events(&events);
        }
        #[cfg(not(feature = "kiln"))]
        append_raised(array, count);
        #[cfg(feature = "kiln")] // kiln: kiln.types posts the raised events
        post_raised();
    }
    HOOK.get().unwrap().call(scheduler)
}

pub fn install() -> Result<(), String> {
    let target = hooks::address("dispatch_events")?;
    unsafe {
        let disp = *((target + COUNT_DISP_AT) as *const u32) as usize;
        let _ = COUNT_OFFSET.set(disp);
        let hook = GenericDetour::<DispatchFn>::new(std::mem::transmute::<usize, DispatchFn>(target), dispatch_hook).map_err(|e| e.to_string())?;
        hook.enable().map_err(|e| e.to_string())?;
        let _ = HOOK.set(hook);
        log!("game events: dispatcher hooked, queues at scheduler +{:#x}", disp - 8);
    }
    #[cfg(feature = "kiln")]
    log!("game events: {}", raise_status());
    Ok(())
}

/// kiln: kiln_types.h KilnTypesStatus (Kiln's ABI)
#[cfg(feature = "kiln")]
#[repr(C)]
struct TypesStatus {
    size: u32,
    types: u8,
    systems: u8,
    events: u8,
    profiling: u8,
    type_count: u32,
    component_count: u32,
    event_type_count: u32,
    system_count: u32,
    systems_off: u32,
    profile_seconds: f64,
    detail: crate::kiln::KilnStr,
}

/// kiln: whether raise_event can post on this Kiln (kiln.types found the game's event streams), in words.
#[cfg(feature = "kiln")]
fn raise_status() -> String {
    use crate::kiln_svc::{service, types, KilnTypesFull};
    let table = service::<KilnTypesFull>("kiln.types", 1, std::mem::offset_of!(KilnTypesFull, type_count));
    let (Some(table), Some(_)) = (table, types()) else { return "raise_event refuses every event: Kiln has no kiln.types".into() };
    if table.status.is_null() {
        return "raise_event refuses every event: kiln.types has no status".into();
    }
    unsafe {
        let status: unsafe extern "C" fn(*mut TypesStatus) -> i32 = std::mem::transmute(table.status);
        let mut s: TypesStatus = std::mem::zeroed();
        s.size = std::mem::size_of::<TypesStatus>() as u32;
        match status(&mut s) {
            crate::kiln::KILN_OK if s.events != 0 => format!("raise_event posts through kiln.types ({} event types)", s.event_type_count),
            crate::kiln::KILN_OK => format!("raise_event: kiln.types found no event streams, every raised event is dropped ({})", s.detail.text()),
            rc => format!("raise_event: kiln.types has no status ({})", crate::kiln_svc::result_text(rc)),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn record(hash: u32, payload: &[u8]) -> Vec<u8> {
        let mut r = hash.to_le_bytes().to_vec();
        r.extend_from_slice(&[0, 0, payload.len() as u8, 0]);
        r.extend_from_slice(payload);
        r.resize(8 + ((payload.len() + 7) & !7), 0);
        r
    }

    #[test]
    fn queue_records_are_read_in_order() {
        let mut queue = record(0xd8ec982a, &[1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);
        queue.extend(record(0x554be244, &[7, 0, 0, 0]));
        let got = records(&queue);
        assert_eq!(got.len(), 2);
        assert_eq!(got[0].0, 0xd8ec982a);
        assert_eq!(got[0].1.len(), 16);
        assert_eq!(got[1], (0x554be244, &[7u8, 0, 0, 0][..]));
    }

    #[test]
    fn a_broken_queue_stops_reading() {
        let mut queue = record(1, &[0; 8]);
        queue.extend_from_slice(&[9, 9, 9, 9, 0, 0, 200, 0]); // claims 200 bytes that are not there
        assert_eq!(records(&queue).len(), 1);
    }

    /// kiln: raise_event's queue over a fake kiln.types: TestEvent1 (4 bytes) and LevelUpEvent (56) are events, the
    /// 56-byte CurrentTransform is a component.
    #[cfg(feature = "kiln")]
    mod kiln {
        use super::super::*;
        use crate::kiln_svc::fake::*;
        use crate::kiln_svc::{kind, TypeRef, Types, KILN_ERR_BUFFER_TOO_SMALL, KILN_ERR_WRONG_THREAD};
        use std::collections::HashSet;

        const TEST_EVENT: u32 = 0xbdb78cd0;
        const LEVEL_UP: u32 = 0x4183785e;
        const TRANSFORM: u32 = 0x2b8a6a43;

        fn reflection() -> (Types, HashSet<TypeRef>) {
            let mut test = ty("keen::ecs::TestEvent1", 4, kind::STRUCT);
            test.hash = TEST_EVENT;
            let mut level = ty("keen::ecs::LevelUpEvent", 56, kind::STRUCT);
            level.hash = LEVEL_UP;
            let mut transform = ty("keen::ecs::CurrentTransform", 56, kind::STRUCT);
            transform.hash = TRANSFORM;
            let t = crate::kiln_svc::fake::install(vec![test, level, transform]);
            let events = ["keen::ecs::TestEvent1", "keen::ecs::LevelUpEvent"].iter().filter_map(|n| t.by_name(n)).collect();
            (t, events)
        }

        #[test]
        fn raised_events_need_a_dispatch_hook_and_this_build_s_event_type_and_size() {
            unsafe { assert!(!api_raise_event(TEST_EVENT, [0u8; 4].as_ptr(), 4), "no dispatch hook") };
            let (t, events) = reflection();
            let mut raised = Vec::new();
            assert!(queue(&mut raised, &t, &events, TEST_EVENT, &[1, 2, 3, 4]));
            assert!(queue(&mut raised, &t, &events, LEVEL_UP, &[7; 56]));
            assert!(!queue(&mut raised, &t, &events, TEST_EVENT, &[1, 2, 3]), "not the whole event");
            assert!(!queue(&mut raised, &t, &events, TEST_EVENT, &[]));
            assert!(!queue(&mut raised, &t, &events, TRANSFORM, &[0; 56]), "a component is no event");
            assert!(!queue(&mut raised, &t, &events, 0x5eed_0001, &[0; 4]), "unknown type");
            assert_eq!(raised.iter().map(|e| e.hash).collect::<Vec<_>>(), [TEST_EVENT, LEVEL_UP]);
            while raised.len() < MAX_RAISED {
                assert!(queue(&mut raised, &t, &events, TEST_EVENT, &[0; 4]));
            }
            assert!(!queue(&mut raised, &t, &events, TEST_EVENT, &[0; 4]), "the queue is full");
        }

        #[test]
        fn kiln_types_posts_them_in_order_and_a_full_game_queue_waits_a_few_dispatches() {
            let (t, events) = reflection();
            let mut raised = Vec::new();
            assert!(queue(&mut raised, &t, &events, TEST_EVENT, &[1, 0, 0, 0]));
            assert!(queue(&mut raised, &t, &events, LEVEL_UP, &[2; 56]));
            let mut done = Vec::new();
            post_all(&mut raised, |hash, data| t.post(0, hash, data), |hash, rc| done.push((hash, rc)));
            assert!(raised.is_empty());
            assert_eq!(done, [(TEST_EVENT, 0), (LEVEL_UP, 0)]);
            assert_eq!(POSTED.with(|p| p.borrow().clone()), [(TEST_EVENT, vec![1, 0, 0, 0]), (LEVEL_UP, vec![2; 56])]);

            assert!(queue(&mut raised, &t, &events, TEST_EVENT, &[3, 0, 0, 0]));
            POST_RESULT.with(|r| *r.borrow_mut() = KILN_ERR_BUFFER_TOO_SMALL);
            let mut done = Vec::new();
            for _ in 1..MAX_TRIES {
                post_all(&mut raised, |hash, data| t.post(0, hash, data), |hash, rc| done.push((hash, rc)));
                assert_eq!(raised.len(), 1, "waits for room");
            }
            post_all(&mut raised, |hash, data| t.post(0, hash, data), |hash, rc| done.push((hash, rc)));
            assert!(raised.is_empty(), "dropped after {MAX_TRIES} dispatches");
            assert_eq!(done, [(TEST_EVENT, KILN_ERR_BUFFER_TOO_SMALL)]);

            assert!(queue(&mut raised, &t, &events, TEST_EVENT, &[4, 0, 0, 0]));
            POST_RESULT.with(|r| *r.borrow_mut() = KILN_ERR_WRONG_THREAD);
            let mut done = Vec::new();
            post_all(&mut raised, |hash, data| t.post(0, hash, data), |hash, rc| done.push((hash, rc)));
            assert!(raised.is_empty(), "any other refusal drops it at once");
            assert_eq!(done, [(TEST_EVENT, KILN_ERR_WRONG_THREAD)]);
            assert_eq!(POSTED.with(|p| p.borrow().len()), 2);
        }
    }
}
