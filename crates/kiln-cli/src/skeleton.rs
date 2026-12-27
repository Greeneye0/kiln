// SPDX-License-Identifier: MIT
//! `kiln skeleton player OUT.glb`: the player's skeleton, read from the installed game, as a glTF to weight a worn model against, with a body in it to model around. The file holds the
//! game's data: it stays on your machine (tools/modelcook, docs/kiln/modding/cosmetics.md). `kiln skeleton glider OUT.glb`: the same for a glider's wing, with its joints as they stand
//! in flight and the flyer in place (docs/kiln/modding/models.md, "A glider's wing").

use crate::out::{self, CliError};
use crate::tools;
use anyhow::Result;
use std::path::PathBuf;

#[derive(clap::Args)]
pub struct SkeletonArgs {
    /// Whose skeleton: player (the one skeleton of both bodies), or glider (a glider's wing in flight, with the flyer in place).
    pub which: String,
    /// The glTF to write: .glb or .gltf.
    pub out: PathBuf,
    /// The body in the file: male, female, or none. A cook leaves it out (its node is named reference_body).
    #[arg(long, default_value = "male")]
    pub body: String,
    /// For glider: which glider of the game, by its name or GUID, such as Tool_Glider_T4 (default: the one a glider block starts from).
    #[arg(long, value_name = "NAME")]
    pub glider: Option<String>,
    /// The installed game (default: KILN_GAME, else the Steam client found).
    #[arg(long)]
    pub game: Option<PathBuf>,
}

pub fn run(a: SkeletonArgs, json: bool) -> Result<i32> {
    let wing = match a.which.as_str() {
        "player" => false,
        "glider" => true,
        other => return Err(CliError::usage(format!("\"{other}\": the skeleton is player or glider")).into()),
    };
    if a.glider.is_some() && !wing {
        return Err(CliError::usage("--glider names a glider of the game: write kiln skeleton glider").into());
    }
    if !matches!(a.body.as_str(), "male" | "female" | "none") {
        return Err(CliError::usage(format!("--body {}: male, female or none", a.body)).into());
    }
    let cook = tools::cook_tools()?;
    let game = a.game.or_else(tools::client_dir).ok_or_else(|| CliError::new("not_found", "the skeleton is read from your installed game; none found (--game or KILN_GAME)"))?;
    let mut cmd = cook.script_command("tools/modelcook/modelcook.py");
    cmd.arg("--game").arg(&game).arg("skeleton").arg(&a.out).arg("--body").arg(&a.body);
    if wing {
        cmd.arg("--of").arg("glider");
    }
    if let Some(name) = &a.glider {
        cmd.arg("--glider").arg(name);
    }
    let ok = tools::run_passthrough(&mut cmd, json)?.success();
    if json {
        out::print_json(&serde_json::json!({"ok": ok, "file": a.out}));
    } else if ok {
        let how = if wing {
            "model the wing in this pose, weight it to the j<index> bones and cook it with \"shapedInPose\": true; the meshes and animations named reference_* are the game's"
        } else {
            "weight to its j<index> bones, model around reference_body"
        };
        out::say(json, format!("kiln: {} written: {how}; keep it out of your mod's repository", a.out.display()));
    }
    Ok(if ok { 0 } else { 1 })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn said(which: &str, glider: Option<&str>, body: &str) -> String {
        let a = SkeletonArgs { which: which.into(), out: "x.glb".into(), body: body.into(), glider: glider.map(str::to_string), game: Some("no-such-game".into()) };
        run(a, true).unwrap_err().to_string()
    }

    /// What can't be meant is said before the game's files are looked for.
    #[test]
    fn wrong_words_are_named() {
        assert!(said("wolf", None, "male").contains("the skeleton is player or glider"));
        assert!(said("player", Some("Tool_Glider_T4"), "male").contains("write kiln skeleton glider"));
        assert!(said("glider", None, "both").contains("male, female or none"));
    }
}
