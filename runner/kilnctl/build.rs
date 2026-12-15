// Windows resources and the debug CLI stack. Other targets need neither.
#[path = "../../tools/winres/winres.rs"]
mod winres;

fn main() {
    winres::embed("kilnctl", "Kiln server runner (kilnctl)");
    // A Windows debug CLI can exhaust the default main stack during even a single Library import.
    // Reserve space for the unoptimized command and import frames. Release builds keep their usual settings.
    if std::env::var("CARGO_CFG_TARGET_OS").as_deref() == Ok("windows")
        && std::env::var("PROFILE").as_deref() == Ok("debug")
    {
        match std::env::var("CARGO_CFG_TARGET_ENV").as_deref() {
            Ok("msvc") => println!("cargo:rustc-link-arg-bin=kilnctl=/STACK:8388608"),
            Ok("gnu") => println!("cargo:rustc-link-arg-bin=kilnctl=-Wl,--stack,8388608"),
            _ => {}
        }
    }
}
