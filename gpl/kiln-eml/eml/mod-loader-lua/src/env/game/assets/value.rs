use std::any::TypeId;
use kfc::{resource::value::Value, reflection::{PrimitiveType, TypeIndex}};
use mlua::AnyUserData;

use crate::{alias::{MappedValue, TypeHandle}, env::{value::{converter::{value_to_lua, Converter, LuaConversionError}, mapped::{MappedArrayValue, MappedStructValue, MappedVariantValue}, simple::{ArrayValue, StructValue, VariantValue}, validator::{LuaValidationError, Validator}}, writes::{Writes, push_field, push_index}}, lua::LuaValue};

mod converter;
mod validator;
mod mapped;
mod simple;
mod util;

pub fn convert_lua_to_value(
    lua_value: &LuaValue,
    r#type: &TypeHandle,
) -> Result<Value, LuaConversionError> {
    Converter::convert(lua_value, r#type)
}

pub fn convert_value_to_lua(
    value: &MappedValue,
    lua: &mlua::Lua,
) -> mlua::Result<LuaValue> {
    value_to_lua(value, lua)
}

pub fn validate_and_clone_lua_value(
    lua_value: &LuaValue,
    r#type: &TypeHandle,
    lua: &mlua::Lua,
) -> Result<LuaValue, LuaValidationError> {
    Validator::validate_and_clone(lua_value, r#type, lua)
}

pub fn is_dirty_lua_value(
    lua_value: &LuaValue,
) -> mlua::Result<bool> {
    match lua_value {
        LuaValue::UserData(ud) => {
            let type_id = match ud.type_id() {
                Some(type_id) => type_id,
                None => panic!("UserData has no type_id"),
            };

            match type_id {
                id if id == TypeId::of::<StructValue>() => {
                    ud.borrow::<StructValue>()?.is_dirty()
                },
                id if id == TypeId::of::<MappedStructValue>() => {
                    ud.borrow::<MappedStructValue>()?.is_dirty()
                },
                id if id == TypeId::of::<ArrayValue>() => {
                    ud.borrow::<ArrayValue>()?.is_dirty()
                }
                id if id == TypeId::of::<MappedArrayValue>() => {
                    ud.borrow::<MappedArrayValue>()?.is_dirty()
                }
                id if id == TypeId::of::<VariantValue>() => {
                    ud.borrow::<VariantValue>()?.is_dirty()
                },
                id if id == TypeId::of::<MappedVariantValue>() => {
                    ud.borrow::<MappedVariantValue>()?.is_dirty()
                },
                _ => Ok(false)
            }
        },
        _ => Ok(false)
    }
}

/// kiln-eml: the writes logged in `lua_value`'s tree, as (writer, member path from `path`) (env/writes.rs). A plain value
/// logs nothing of its own: its writes are its container's. `path` is the walk's one buffer (writes::push_field): it is
/// as it was when the walk returns.
pub(crate) fn walk_writes(
    lua_value: &LuaValue,
    path: &mut String,
    out: &mut Vec<(u32, String)>,
) -> mlua::Result<()> {
    let LuaValue::UserData(ud) = lua_value else { return Ok(()) };
    match ud.type_id() {
        Some(id) if id == TypeId::of::<StructValue>() => ud.borrow::<StructValue>()?.walk_writes(path, out),
        Some(id) if id == TypeId::of::<MappedStructValue>() => ud.borrow::<MappedStructValue>()?.walk_writes(path, out),
        Some(id) if id == TypeId::of::<ArrayValue>() => ud.borrow::<ArrayValue>()?.walk_writes(path, out),
        Some(id) if id == TypeId::of::<MappedArrayValue>() => ud.borrow::<MappedArrayValue>()?.walk_writes(path, out),
        Some(id) if id == TypeId::of::<VariantValue>() => ud.borrow::<VariantValue>()?.walk_writes(path, out),
        Some(id) if id == TypeId::of::<MappedVariantValue>() => ud.borrow::<MappedVariantValue>()?.walk_writes(path, out),
        _ => Ok(()),
    }
}

/// kiln-eml: an array element `value` was put in place (set or inserted): a value with a log of its own is written whole
/// there (its later index is where it ends up); a plain value is a write of the list's members.
pub(crate) fn note_put(
    list: &Writes,
    value: &LuaValue,
) -> mlua::Result<()> {
    let LuaValue::UserData(ud) = value else {
        list.items();
        return Ok(());
    };
    if log_of(ud, |writes| writes.whole())?.is_none() {
        list.items();
    }
    Ok(())
}

/// kiln-eml: `f` over a value wrapper's write log; None for anything else.
fn log_of<R>(ud: &AnyUserData, f: impl FnOnce(&Writes) -> R) -> mlua::Result<Option<R>> {
    Ok(match ud.type_id() {
        Some(id) if id == TypeId::of::<StructValue>() => Some(f(ud.borrow::<StructValue>()?.writes())),
        Some(id) if id == TypeId::of::<MappedStructValue>() => Some(f(ud.borrow::<MappedStructValue>()?.writes())),
        Some(id) if id == TypeId::of::<ArrayValue>() => Some(f(ud.borrow::<ArrayValue>()?.writes())),
        Some(id) if id == TypeId::of::<MappedArrayValue>() => Some(f(ud.borrow::<MappedArrayValue>()?.writes())),
        Some(id) if id == TypeId::of::<VariantValue>() => Some(f(ud.borrow::<VariantValue>()?.writes())),
        Some(id) if id == TypeId::of::<MappedVariantValue>() => Some(f(ud.borrow::<MappedVariantValue>()?.writes())),
        _ => None,
    })
}

/// kiln-eml: one step from a value to a materialized member of it (a struct field, an array element, a variant's value).
pub(crate) enum Member {
    Key(String),
    Index(usize),
    Same,
}
impl Member {
    fn push(&self, path: &mut String) -> usize {
        match self {
            Member::Key(key) => push_field(path, key),
            Member::Index(i) => push_index(path, *i),
            Member::Same => path.len(),
        }
    }
}

/// kiln-eml: where a wrapper's materialized members that are wrappers themselves are (only those can log writes). The
/// values are fetched one at a time (`member`): a list of them all would hold a reference for each (kiln#472).
fn members(ud: &AnyUserData) -> mlua::Result<Vec<Member>> {
    Ok(match ud.type_id() {
        Some(id) if id == TypeId::of::<StructValue>() => ud.borrow::<StructValue>()?.members(),
        Some(id) if id == TypeId::of::<MappedStructValue>() => ud.borrow::<MappedStructValue>()?.members(),
        Some(id) if id == TypeId::of::<ArrayValue>() => ud.borrow::<ArrayValue>()?.members(),
        Some(id) if id == TypeId::of::<MappedArrayValue>() => ud.borrow::<MappedArrayValue>()?.members(),
        Some(id) if id == TypeId::of::<VariantValue>() => ud.borrow::<VariantValue>()?.members(),
        Some(id) if id == TypeId::of::<MappedVariantValue>() => ud.borrow::<MappedVariantValue>()?.members(),
        _ => Vec::new(),
    })
}
/// kiln-eml: a wrapper's member `at`, when it is materialized.
fn member(ud: &AnyUserData, at: &Member) -> mlua::Result<Option<LuaValue>> {
    Ok(match ud.type_id() {
        Some(id) if id == TypeId::of::<StructValue>() => ud.borrow::<StructValue>()?.member(at)?,
        Some(id) if id == TypeId::of::<MappedStructValue>() => ud.borrow::<MappedStructValue>()?.member(at)?,
        Some(id) if id == TypeId::of::<ArrayValue>() => ud.borrow::<ArrayValue>()?.member(at)?,
        Some(id) if id == TypeId::of::<MappedArrayValue>() => ud.borrow::<MappedArrayValue>()?.member(at)?,
        Some(id) if id == TypeId::of::<VariantValue>() => ud.borrow::<VariantValue>()?.member(at)?,
        Some(id) if id == TypeId::of::<MappedVariantValue>() => ud.borrow::<MappedVariantValue>()?.member(at)?,
        _ => None,
    })
}

/// kiln-eml: `old`, a value about to be replaced by `new` at the same place: the writes logged in `old`'s tree move onto
/// `new`'s, member by member where `new` has that member materialized (a copy has every member its source had), else
/// onto the nearest member of `new` that holds it, as a path from there (env/writes.rs `Member::Kept`). The new value can
/// be a copy of the old one (a mod that copies the data into plain tables and assigns it back): the writers before it stay
/// named on what they wrote, and their writes move with their members afterwards (an element inserted before one moves
/// them too). Returns what could not go on `new` (it is no wrapper) as paths from `at`, for the container to keep.
/// Nothing outside a run.
pub(crate) fn graft(
    old: Option<&LuaValue>,
    new: &LuaValue,
    at: &str,
) -> mlua::Result<Vec<(u32, String)>> {
    let mut left = Vec::new();
    let Some(old @ LuaValue::UserData(old_ud)) = old else { return Ok(left) };
    if !crate::env::writes::recording() {
        return Ok(left);
    }
    match new {
        LuaValue::UserData(new_ud) if log_of(new_ud, |_| ())?.is_some() => graft_into(old_ud, new_ud)?,
        _ => walk_writes(old, &mut at.to_owned(), &mut left)?,
    }
    Ok(left)
}

fn graft_into(old: &AnyUserData, new: &AnyUserData) -> mlua::Result<()> {
    let mut kept = Vec::new();
    log_of(old, |writes| writes.emit("", &mut kept))?;
    let mut path = String::new();
    for at in members(old)? {
        let Some(child) = member(old, &at)? else { continue };
        match (&child, member(new, &at)?) {
            (LuaValue::UserData(from), Some(LuaValue::UserData(to))) if log_of(&to, |_| ())?.is_some() => graft_into(from, &to)?,
            _ => {
                let len = at.push(&mut path);
                let walked = walk_writes(&child, &mut path, &mut kept);
                path.truncate(len);
                walked?;
            }
        }
    }
    log_of(new, |writes| writes.keep(&kept))?;
    Ok(())
}

pub fn push(
    ud: &AnyUserData,
    value: &LuaValue,
    lua: &mlua::Lua,
) -> mlua::Result<bool> {
    let type_id = match ud.type_id() {
        Some(type_id) => type_id,
        None => panic!("UserData has no type_id"),
    };

    match type_id {
        id if id == TypeId::of::<ArrayValue>() => {
            let mut array_value = ud.borrow_mut::<ArrayValue>()?;
            let len = array_value.len();

            array_value.insert(len + 1, value, lua)
                .map(|_| true)
        },
        id if id == TypeId::of::<MappedArrayValue>() => {
            let mut mapped_array_value = ud.borrow_mut::<MappedArrayValue>()?;
            let len = mapped_array_value.len();

            mapped_array_value.insert(len + 1, value, lua)
                .map(|_| true)
        },
        _ => Ok(false)
    }
}

pub fn insert(
    ud: &AnyUserData,
    pos: usize,
    value: &LuaValue,
    lua: &mlua::Lua,
) -> mlua::Result<bool> {
    let type_id = match ud.type_id() {
        Some(type_id) => type_id,
        None => panic!("UserData has no type_id"),
    };

    match type_id {
        id if id == TypeId::of::<ArrayValue>() => {
            ud.borrow_mut::<ArrayValue>()?.insert(pos, value, lua)
                .map(|_| true)
        },
        id if id == TypeId::of::<MappedArrayValue>() => {
            ud.borrow_mut::<MappedArrayValue>()?.insert(pos, value, lua)
                .map(|_| true)
        },
        _ => Ok(false)
    }
}

pub fn pop(
    ud: &AnyUserData,
    lua: &mlua::Lua,
) -> mlua::Result<(Option<LuaValue>, bool)> {
    let type_id = match ud.type_id() {
        Some(type_id) => type_id,
        None => panic!("UserData has no type_id"),
    };

    match type_id {
        id if id == TypeId::of::<ArrayValue>() => {
            let mut array_value = ud.borrow_mut::<ArrayValue>()?;
            let len = array_value.len();

            array_value.remove(len)
                .map(|value| (value, true))
        },
        id if id == TypeId::of::<MappedArrayValue>() => {
            let mut mapped_array_value = ud.borrow_mut::<MappedArrayValue>()?;
            let len = mapped_array_value.len();

            mapped_array_value.remove(len, lua)
                .map(|value| (value, true))
        },
        _ => Ok((None, false))
    }
}

pub fn remove(
    ud: &AnyUserData,
    pos: usize,
    lua: &mlua::Lua,
) -> mlua::Result<(Option<LuaValue>, bool)> {
    let type_id = match ud.type_id() {
        Some(type_id) => type_id,
        None => panic!("UserData has no type_id"),
    };

    match type_id {
        id if id == TypeId::of::<ArrayValue>() => {
            ud.borrow_mut::<ArrayValue>()?.remove(pos)
                .map(|value| (value, true))
        },
        id if id == TypeId::of::<MappedArrayValue>() => {
            ud.borrow_mut::<MappedArrayValue>()?.remove(pos, lua)
                .map(|value| (value, true))
        },
        _ => Ok((None, false))
    }
}

pub fn clear(
    ud: &AnyUserData,
) -> mlua::Result<bool> {
    let type_id = match ud.type_id() {
        Some(type_id) => type_id,
        None => panic!("UserData has no type_id"),
    };

    match type_id {
        id if id == TypeId::of::<ArrayValue>() => {
            ud.borrow_mut::<ArrayValue>()?.clear()
                .map(|_| true)
        },
        id if id == TypeId::of::<MappedArrayValue>() => {
            ud.borrow_mut::<MappedArrayValue>()?.clear()
                .map(|_| true)
        },
        _ => Ok(false)
    }
}

pub fn type_of(
    lua_value: &LuaValue,
) -> mlua::Result<Option<TypeIndex>> {
    match lua_value {
        LuaValue::UserData(ud) => {
            let type_id = match ud.type_id() {
                Some(type_id) => type_id,
                None => panic!("UserData has no type_id"),
            };

            match type_id {
                id if id == TypeId::of::<StructValue>() => {
                    let struct_value = ud.borrow::<StructValue>()?;
                    let r#type = struct_value.r#type();

                    Ok(Some(r#type.index()))
                },
                id if id == TypeId::of::<MappedStructValue>() => {
                    let mapped_struct_value = ud.borrow::<MappedStructValue>()?;
                    let r#type = mapped_struct_value.r#type();

                    Ok(Some(r#type.index()))
                },
                id if id == TypeId::of::<ArrayValue>() => {
                    let array_value = ud.borrow::<ArrayValue>()?;
                    let r#type = array_value.r#type();

                    Ok(Some(r#type.index()))
                }
                id if id == TypeId::of::<MappedArrayValue>() => {
                    let mapped_array_value = ud.borrow::<MappedArrayValue>()?;
                    let r#type = mapped_array_value.r#type();

                    Ok(Some(r#type.index()))
                }
                id if id == TypeId::of::<VariantValue>() => {
                    let variant_value = ud.borrow::<VariantValue>()?;
                    let r#type = variant_value.r#type();

                    Ok(Some(r#type.index()))
                },
                id if id == TypeId::of::<MappedVariantValue>() => {
                    let mapped_variant_value = ud.borrow::<MappedVariantValue>()?;
                    let r#type = mapped_variant_value.r#type();

                    Ok(Some(r#type.index()))
                },
                _ => Ok(None)
            }
        },
        _ => Ok(None)
    }
}

fn name_of(
    r#type: &TypeHandle,
) -> String {
    if r#type.primitive_type == PrimitiveType::Typedef {
        name_of(
            &r#type.inner_type()
                .expect("invalid typedef type"),
        )
    } else {
        r#type.qualified_name.clone()
    }
}

#[cfg(test)]
mod tests;
