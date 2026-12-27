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

#[derive(Debug)]
struct Store {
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
    /// places whose `Held` was dropped, maybe by the garbage collector: emptied at the next `keep`
    dropped: Vec<i64>,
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
    // no Lua call here: this runs inside the garbage collector too
    fn drop(&mut self) {
        if let Kept::At { at, store, .. } = &self.0 {
            store.places.borrow_mut().dropped.push(*at);
        }
    }
}

impl Store {
    fn put(&self, value: LuaValue) -> mlua::Result<i64> {
        // `places` is never borrowed across a Lua call: one can collect, and collecting drops `Held`s
        let dropped = std::mem::take(&mut self.places.borrow_mut().dropped);
        for at in &dropped {
            self.values.raw_set(*at, LuaValue::Nil)?;
        }
        let at = {
            let mut places = self.places.borrow_mut();
            places.free.extend(dropped);
            match places.free.pop() {
                Some(at) => at,
                None => {
                    places.last += 1;
                    places.last
                }
            }
        };
        self.values.raw_set(at, value)?;
        self.kept.set(self.kept.get() + 1);
        Ok(at)
    }
}

fn store(lua: &mlua::Lua) -> mlua::Result<Rc<Store>> {
    if let Some(shared) = lua.app_data_ref::<Shared>() {
        return Ok(shared.0.clone());
    }
    let store = Rc::new(Store { values: lua.create_table()?, places: RefCell::default(), kept: Cell::new(0) });
    lua.try_set_app_data(Shared(store.clone()))
        .map_err(|_| mlua::Error::runtime("the run's table of kept values cannot be set up"))?;
    Ok(store)
}
