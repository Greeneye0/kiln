// SPDX-License-Identifier: GPL-3.0-or-later
//! kiln-eml: what a run keeps of Lua for longer than one call: a resource's data and all that hangs off it. mlua gives
//! every string, table and userdata that Rust holds one slot of a stack of about a million and panics past it, so packs
//! that each loaded alone failed together (kiln#472). Such a value is kept in one Lua table instead and Rust holds its
//! place in it: a run takes one slot for all of them.

use std::{cell::{Cell, RefCell}, rc::Rc};

use crate::lua::LuaValue;

/// A value kept for the run. `get` gives it back; dropping this lets the value go.
#[derive(Debug)]
pub struct Held(Kept);

#[derive(Debug)]
enum Kept {
    /// nil, booleans and numbers take no slot: they are kept as they are
    Plain(LuaValue),
    At { at: i64, userdata: bool, store: Rc<Store> },
}

/// The one table, held by the Lua state as its application data.
struct Shared(Rc<Store>);

struct Store {
    lua: mlua::WeakLua,
    values: mlua::Table,
    places: RefCell<Places>,
    /// values put in the table since the state began
    kept: Cell<u64>,
}

#[derive(Debug, Default)]
struct Places {
    /// the highest place given out
    last: i64,
    free: Vec<i64>,
}

impl std::fmt::Debug for Store {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("Store").field("kept", &self.kept).finish_non_exhaustive()
    }
}

impl Held {
    /// Set the state's table up, before anything borrows its application data for long.
    pub fn prepare(lua: &mlua::Lua) -> mlua::Result<()> {
        store(lua).map(drop)
    }

    /// How many values `lua`'s table has been given so far (for the log).
    pub fn kept_so_far(lua: &mlua::Lua) -> u64 {
        lua.app_data_ref::<Shared>().map_or(0, |shared| shared.0.kept.get())
    }

    pub fn keep(lua: &mlua::Lua, value: LuaValue) -> mlua::Result<Self> {
        Ok(Self(match value {
            LuaValue::Nil | LuaValue::Boolean(_) | LuaValue::LightUserData(_) | LuaValue::Integer(_) | LuaValue::Number(_) => {
                Kept::Plain(value)
            }
            value => {
                let store = store(lua)?;
                let userdata = value.is_userdata();
                let at = store.put(value)?;
                Kept::At { at, userdata, store }
            }
        }))
    }

    pub fn get(&self) -> mlua::Result<LuaValue> {
        match &self.0 {
            Kept::Plain(value) => Ok(value.clone()),
            Kept::At { at, store, .. } => store.values.raw_get(*at),
        }
    }

    pub fn is_userdata(&self) -> bool {
        matches!(self.0, Kept::At { userdata: true, .. })
    }
}

impl Drop for Held {
    // This can run inside a Lua 5.4 finalizer. Clear only an existing integer key
    // in our private table (no metamethods or table growth), before lending it out
    // again. During lua_close there is no live state to touch. If the Lua stack
    // is full the next user of the vacant slot overwrites it before reading it.
    fn drop(&mut self) {
        if let Kept::At { at, store, .. } = &self.0
            && let Some(_live) = store.lua.try_upgrade()
        {
            let _ = store.values.raw_set(*at, LuaValue::Nil);
            store.places.borrow_mut().free.push(*at);
        }
    }
}

impl Store {
    fn put(&self, value: LuaValue) -> mlua::Result<i64> {
        // `places` is never borrowed across a Lua call: one can collect, and collecting drops `Held`s
        let at = {
            let mut places = self.places.borrow_mut();
            match places.free.pop() {
                Some(at) => at,
                None => {
                    places.last += 1;
                    places.last
                }
            }
        };
        if let Err(error) = self.values.raw_set(at, value) {
            self.places.borrow_mut().free.push(at);
            return Err(error);
        }
        self.kept.set(self.kept.get() + 1);
        Ok(at)
    }
}

fn store(lua: &mlua::Lua) -> mlua::Result<Rc<Store>> {
    if let Some(shared) = lua.app_data_ref::<Shared>() {
        return Ok(shared.0.clone());
    }
    let store = Rc::new(Store { lua: lua.weak(), values: lua.create_table()?, places: RefCell::default(), kept: Cell::new(0) });
    lua.try_set_app_data(Shared(store.clone()))
        .map_err(|_| mlua::Error::runtime("the run's table of kept values cannot be set up"))?;
    Ok(store)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn drops_release_children_even_if_the_pack_keeps_nothing_else() -> mlua::Result<()> {
        let lua = crate::lua::LuaVM::new()?;
        let weak: mlua::Table = lua.load("return setmetatable({}, {__mode='v'})").eval()?;
        let child = lua.create_table()?;
        weak.raw_set(1, child.clone())?;
        let held = Held::keep(&lua, LuaValue::Table(child))?;
        lua.gc_collect()?;
        assert!(weak.raw_get::<LuaValue>(1)?.is_table());
        drop(held);
        lua.gc_collect()?;
        assert!(weak.raw_get::<LuaValue>(1)?.is_nil());
        Ok(())
    }

    struct Parent(#[allow(dead_code)] Held);
    impl mlua::UserData for Parent {}

    #[test]
    fn collecting_a_parent_releases_its_slot_once_and_leaves_aliases_alive() -> mlua::Result<()> {
        let lua = mlua::Lua::new();
        let store = store(&lua)?;
        let child = lua.create_table()?;
        child.raw_set("self", child.clone())?;
        let other = Held::keep(&lua, LuaValue::Table(child.clone()))?;
        let parent = Parent(Held::keep(&lua, LuaValue::Table(child.clone()))?);
        drop(lua.create_userdata(parent)?);
        lua.gc_collect()?;
        lua.gc_collect()?;
        assert_eq!(store.places.borrow().free, [2]);
        let a = Held::keep(&lua, LuaValue::String(lua.create_string(b"a\0\xff")?))?;
        let b = Held::keep(&lua, LuaValue::Table(lua.create_table()?))?;
        assert_eq!(store.places.borrow().last, 3);
        assert_eq!(a.get()?.as_string().unwrap().as_bytes().as_ref(), b"a\0\xff");
        assert!(b.get()?.is_table());
        assert_eq!(other.get()?.as_table().unwrap().raw_get::<mlua::Table>("self")?, child);
        Ok(())
    }

    #[test]
    fn handles_are_local_to_the_vm_and_keep_exact_lua_values() -> mlua::Result<()> {
        let (lua, second) = (mlua::Lua::new(), mlua::Lua::new());
        let other = Held::keep(&second, LuaValue::Table(second.create_table()?))?;
        let t: mlua::Table = lua.load("return setmetatable({}, {__index = function() return 42 end})").eval()?;
        let one = Held::keep(&lua, LuaValue::Table(t.clone()))?;
        assert_eq!(one.get()?.as_table().unwrap().get::<i64>(1)?, 42);
        assert_eq!(one.get()?, LuaValue::Table(t));
        assert_eq!(other.get()?.as_table().unwrap().get::<LuaValue>(1)?, LuaValue::Nil);
        for v in [LuaValue::Nil, LuaValue::Boolean(false), LuaValue::Integer(i64::MAX),
                  LuaValue::Integer(i64::MIN), LuaValue::Number(1.0), LuaValue::Number(-0.0)] {
            let read = Held::keep(&lua, v.clone())?.get()?;
            assert_eq!(read, v);
            assert_eq!(std::mem::discriminant(&read), std::mem::discriminant(&v));
            if let (LuaValue::Number(a), LuaValue::Number(b)) = (v, read) {
                assert_eq!(a.to_bits(), b.to_bits());
            }
        }
        assert_eq!(Held::kept_so_far(&lua), 1);
        Ok(())
    }
}
