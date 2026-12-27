use std::{cell::{Ref, RefCell}, collections::{HashMap, HashSet}, rc::Rc};

use mlua::{Function, Table};
use mod_loader::{FileSystem, Mod, ModManifest, ReadFailure}; // kiln-eml: ReadFailure
use parking_lot::MutexGuard;

use super::ModFailure;
use crate::{log::error, lua::{LuaError, LuaValue}, util::RequirePath}; // kiln-eml: log::error

pub struct ModLuaState {
    r#mod: Mod,
    env: Table,
}

impl ModLuaState {

    #[inline]
    pub fn info(&self) -> &ModManifest {
        self.r#mod.info()
    }

    #[inline]
    pub fn fs(&self) -> MutexGuard<FileSystem> {
        self.r#mod.fs()
    }

}

pub struct RunnerState {
    // kiln-eml: the error handler runs before Lua unwinds the callback that failed.
    pub(super) limit: Rc<RefCell<Option<ModFailure>>>,
    protected: Function,
    handler: Function,
    failed_at: Rc<RefCell<Option<String>>>,
    mods: RefCell<HashMap<String, ModLuaState>>,
    loaded: RefCell<HashMap<String, LuaValue>>,
    is_loading: RefCell<HashSet<String>>,
}

fn active_source(lua: &mlua::Lua) -> Option<String> {
    let mut level = 1;
    while let Some(id) = lua.inspect_stack(level, |frame| {
        let source = frame.source();
        Some(RequirePath::parse_qualified(source.source.as_deref()?).ok()?.mod_id().to_owned())
    }) {
        if id.is_some() { return id; }
        level += 1;
    }
    None
}

// resume leaves the failed thread's frames intact until close. Inspect them
// there, without wrapping its body (which would close its locals too early).
fn thread_source(thread: &mlua::Thread) -> Option<String> {
    use mlua::ffi;
    // SAFETY: the callback holds the Lua lock and the thread reference. Lua
    // 5.4 getstack/getinfo "S" only read frames, without pushing any values.
    unsafe {
        let state = thread.state();
        let mut frame = std::mem::zeroed::<ffi::lua_Debug>();
        let mut level = 0;
        while ffi::lua_getstack(state, level, &mut frame) != 0 {
            if ffi::lua_getinfo(state, c"S".as_ptr(), &mut frame) != 0 && !frame.source.is_null() {
                let name = std::ffi::CStr::from_ptr(frame.source).to_string_lossy();
                if let Ok(path) = RequirePath::parse_qualified(&name) {
                    return Some(path.mod_id().to_owned());
                }
            }
            level += 1;
        }
    }
    None
}

impl RunnerState {

    // kiln-eml: observe failures before unwinding loses the innermost chunk.
    // Nothing runs on ordinary Lua instructions or callback invocations.
    pub fn new(lua: &mlua::Lua) -> mlua::Result<Self> {
        let failed_at = Rc::new(RefCell::new(None));
        let limit = Rc::new(RefCell::new(None));
        let target = failed_at.clone();
        let first = limit.clone();
        let observe = lua.create_function(move |lua, (read, module, thread): (Option<Function>, bool, Option<mlua::Thread>)| {
            let id = thread.as_ref().and_then(thread_source).or_else(|| active_source(lua));
            if module {
                *target.borrow_mut() = id.clone();
            }
            // A panic is opaque userdata in Lua. Asking mlua to read it resumes
            // the unwind. Check it here, even if the script discards the error.
            if let Some(read) = read
                && let Err(panic) = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| read.call::<LuaValue>(())))
            {
                let Some(id) = id else { std::panic::resume_unwind(panic) };
                let failure = super::out_of_references(&id, crate::util::Held::kept_so_far(lua), panic);
                first.borrow_mut().get_or_insert(failure);
            }
            Ok(())
        })?;
        let trace = lua.create_function(|lua, message: String| lua.traceback(Some(&message), 2))?;
        let protected = lua.globals().raw_get("xpcall")?;
        let handler = lua.load(include_str!("protected.lua")).set_name("EML error handler").call((observe, trace))?;
        Ok(Self {
            protected, handler, failed_at, limit,
            mods: RefCell::default(), loaded: RefCell::default(), is_loading: RefCell::default(),
        })
    }

    pub fn take_failed_at(&self) -> Option<String> {
        self.failed_at.take().filter(|id| self.mods.borrow().contains_key(id))
    }

    #[inline]
    pub fn mods(&self) -> Ref<HashMap<String, ModLuaState>> {
        self.mods.borrow()
    }

    pub fn add_mod(
        &self,
        r#mod: Mod,
        env: Table,
    ) {
        let id = r#mod.info().id.clone();
        let state = ModLuaState {
            r#mod,
            env,
        };

        self.mods.borrow_mut().insert(id, state);
    }

    // kiln-eml: logs one error line for a module that could not be read and builds the Lua error naming it: `no such
    // module` when the mod is intact and simply has no such file (the requiring chunk is at fault), else `failed to load
    // module` (the mod's own files are unreadable).
    fn module_load_error(
        r#mod: &Mod,
        mod_id: &str,
        qualified_id: &str,
        path: &str,
        fs: &FileSystem,
        why: ReadFailure,
    ) -> mlua::Error {
        let since_load_ms = r#mod.age().as_millis() as u64;
        let since = format!("{:.1}s", since_load_ms as f64 / 1000.0);

        let what = if why.missing { "does not exist" } else { "could not be read" };

        error!(
            mod_id,
            module = qualified_id,
            path,
            root = fs.root().as_str(),
            since_load_ms,
            "module {qualified_id} {what} {since} after the mod was loaded: {why}",
        );

        let cause = format!("{why}; mod loaded {since} ago");

        if why.missing {
            LuaError::module_missing(qualified_id, path, cause)
        } else {
            mlua::Error::external(ModFailure::from_error(mod_id, LuaError::module_load(qualified_id, path, cause)))
        }
    }

    pub fn require(
        &self,
        qualified_id: &str,
        lua: &mlua::Lua,
    ) -> mlua::Result<LuaValue> {
        if let Some(table) = self.loaded.borrow().get(qualified_id) {
            return Ok(table.clone());
        }

        // check for circular dependencies
        if self.is_loading.borrow().contains(qualified_id) {
            return Err(LuaError::circular_dependency(qualified_id));
        }

        self.is_loading.borrow_mut().insert(qualified_id.to_string());

        // load the module
        let require_path = RequirePath::parse_qualified(qualified_id)?;

        let func = {
            let mods = self.mods.borrow();
            let mod_state = mods.get(require_path.mod_id())
                .ok_or_else(|| LuaError::mod_not_found(require_path.mod_id()))?;

            let mut path = String::new();

            if !require_path.path().is_empty() {
                path.push_str("src");

                for segment in require_path.path().split('.') {
                    path.push('/');
                    path.push_str(segment);
                }

                path.push_str(".lua");
            }

            let mut fs = mod_state.fs();
            // kiln-eml: a failed read says which stage failed (root, folder, file, canonicalize, open, read), whether
            // the mod folder is still there and how long ago the mod was loaded, in eml.log and kiln.log, and names
            // the module in the error (RunnerState::module_load_error).
            let chunk = match fs.read_file(&path).and_then(std::io::read_to_string) {
                Ok(chunk) => chunk,
                Err(e) => {
                    let why = fs.diagnose(&path, &e);
                    return Err(Self::module_load_error(&mod_state.r#mod, require_path.mod_id(), qualified_id, &path, &fs, why));
                }
            };

            drop(fs);

            lua.load(chunk)
                .set_name(qualified_id)
                .set_environment(mod_state.env.clone())
                .into_function()
                .map_err(|e| mlua::Error::external(ModFailure::from_error(require_path.mod_id(), e)))?
        };
        // kiln-eml: a mod's entry module is that mod's code, whoever requires it first (another mod's entrypoint requiring
        // it before its turn runs it here, and its turn then finds it loaded): its writes are its own mod's, for the
        // change journal (env/writes.rs)
        let _writer = if require_path.path() == "mod" {
            lua.app_data_ref::<crate::env::AppState>().map(|state| state.enter_writer(require_path.mod_id()))
        } else {
            None
        };
        self.take_failed_at();
        let call = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            self.protected.call::<(bool, LuaValue)>((func, &self.handler))
        }));
        let owner = self.take_failed_at();
        let id = owner.as_deref().unwrap_or(require_path.mod_id());
        let result = match call {
            Ok(Ok((true, value))) => value,
            Ok(Ok((false, value))) => {
                let error = match value {
                    LuaValue::Error(error) => *error,
                    value => mlua::Error::runtime(value.to_string()?),
                };
                return Err(mlua::Error::external(ModFailure::from_error(id, error)));
            }
            Ok(Err(error)) => return Err(error),
            Err(panic) => {
                let kept = crate::util::Held::kept_so_far(lua);
                let failure = super::out_of_references(id, kept, panic);
                self.limit.borrow_mut().get_or_insert_with(|| failure.clone());
                return Err(mlua::Error::external(failure));
            }
        };

        // register mod as loaded
        let mut loaded_mut = self.loaded.borrow_mut();

        loaded_mut.insert(qualified_id.to_string(), result.clone());

        if require_path.path() == "mod" {
            loaded_mut.insert(format!("mods.{}", require_path.mod_id()), result.clone());
        }

        // cleanup
        self.is_loading.borrow_mut().remove(qualified_id);

        Ok(result)
    }

}

pub struct RunnerLocalState {
    mod_id: String,
    loaded: RefCell<HashMap<String, LuaValue>>,
    global_state: Rc<RunnerState>,
}

impl RunnerLocalState {

    #[inline]
    pub fn new<S: AsRef<str>>(
        mod_id: S,
        global_state: Rc<RunnerState>
    ) -> Self {
        Self {
            mod_id: mod_id.as_ref().to_string(),
            loaded: RefCell::new(HashMap::new()),
            global_state,
        }
    }

    pub fn require(
        &self,
        id: &str,
        lua: &mlua::Lua,
    ) -> mlua::Result<LuaValue> {
        // lookup local cache first
        if let Some(table) = self.loaded.borrow().get(id) {
            return Ok(table.clone());
        }

        // lookup global cache (mods.id.path)
        if let Some(table) = self.global_state.loaded.borrow().get(id) {
            return Ok(table.clone());
        }

        // load the module
        let require_path = RequirePath::parse(id, &self.mod_id)?;
        let qualified_id = require_path.qualified_id();

        let result = self.global_state.require(&qualified_id, lua)?;

        // register mod as loaded in local state
        if require_path.is_local() {
            self.loaded.borrow_mut().insert(require_path.path().to_string(), result.clone());
        }

        Ok(result)
    }

}

