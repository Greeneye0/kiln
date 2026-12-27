use std::{any::Any, panic::{AssertUnwindSafe, catch_unwind, resume_unwind}, rc::Rc};

use mod_loader::{Capability, Mod, ModManifest, ModRegistry};
use tracing::info;

use crate::{env::{AppFeatures, AppState}, lua::{FunctionArgs, LuaVM}, runner::state::{RunnerLocalState, RunnerState}, util::Held};

mod state;

pub struct LuaModRunner {
    pub(crate) lua: LuaVM,
    state: Rc<RunnerState>,
}

impl LuaModRunner {

    pub fn new(
        context: AppState,
    ) -> mlua::Result<Self> {
        let lua = LuaVM::new()?;
        let state = Rc::new(RunnerState::default());

        lua.set_app_data(context);

        Ok(Self {
            lua,
            state,
        })
    }

    pub fn run(&self) -> mlua::Result<()> {
        let app_state = self.lua.app_data_ref::<AppState>().unwrap();
        // kiln-eml: this run's writes are recorded per entrypoint for the change journal (env/writes.rs)
        let _recording = crate::env::writes::Recording::start();

        for r#mod in self.state.mods().values() {
            let has_patch_capability = r#mod.info().capabilities.contains(&Capability::Patch);
            let has_export_capability = r#mod.info().capabilities.contains(&Capability::Export);
            let should_run =
                has_patch_capability && app_state.has_feature(AppFeatures::PATCH) ||
                has_export_capability && app_state.has_feature(AppFeatures::EXPORT);

            if !should_run {
                continue;
            }

            info!(
                mod_id = r#mod.info().id,
                mod_name = r#mod.info().name,
                "Running mod",
            );

            let _writer = app_state.begin_writer(&r#mod.info().id); // kiln-eml
            // kiln-eml (kiln#472): mlua panics when Rust holds more references than the Lua state has room for. The mod
            // that is running is named then, so that the run can leave it out and load the others.
            let id = &r#mod.info().id;
            let before = Held::kept_so_far(&self.lua);
            let ran = catch_unwind(AssertUnwindSafe(|| self.state.require(
                &format!("mods.{id}"),
                &self.lua
            )));
            let kept = Held::kept_so_far(&self.lua) - before;
            match ran {
                Ok(result) => {
                    result?;
                }
                Err(panic) => return Err(out_of_references(id, kept, panic)),
            }
            info!(mod_id = %id, values = kept, "Mod ran");
        }

        Ok(())
    }

    pub fn setup(
        &self,
        mod_registry: &ModRegistry,
    ) -> mlua::Result<()> {
        for r#mod in mod_registry.values() {
            self.setup_mod(r#mod)?;
        }

        Ok(())
    }

    fn setup_mod(
        &self,
        r#mod: &Mod,
    ) -> mlua::Result<()> {
        let env = self.create_mod_environment(r#mod.info())?;

        crate::env::register(
            &self.lua,
            &env,
            r#mod,
        )?;

        self.state.add_mod(
            r#mod.clone(),
            env,
        );

        Ok(())
    }

    fn create_mod_environment(
        &self,
        mod_info: &ModManifest,
    ) -> mlua::Result<mlua::Table> {
        let env = self.lua.create_base_environment()?;
        let local_state = RunnerLocalState::new(
            &mod_info.id,
            self.state.clone(),
        );

        env.raw_set(
            "require",
            self.lua.create_function(move |lua, args: FunctionArgs| {
                let id = args.get::<String>(0)?;

                local_state.require(&id, lua)
            })?
        )?;

        Ok(env)
    }


}

/// kiln-eml: the error for a mod whose entrypoint ran the Lua state out of references (mlua's panic "cannot create a Lua
/// reference, out of auxiliary stack space (used N slots)"). Any other panic goes on.
fn out_of_references(id: &str, kept: u64, panic: Box<dyn Any + Send>) -> mlua::Error {
    let said = panic.downcast_ref::<String>().map(String::as_str)
        .or_else(|| panic.downcast_ref::<&str>().copied())
        .unwrap_or_default();
    if !said.contains("out of auxiliary stack space") {
        resume_unwind(panic);
    }
    mlua::Error::runtime(format!(
        "mods.{id}: this mod could not be loaded: it needs more Lua references at once than one run has room for. \
         Its author can help. (The room is about 1000000. Values held for this mod: {kept}. {said})"
    ))
}
