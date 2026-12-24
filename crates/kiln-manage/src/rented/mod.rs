//! Rented servers (AlphaNovaLight, 0.2.0-dev.31.33): a dedicated server at a game host (GTXGaming and the like) that the
//! launcher reaches only through the host's file access, SFTP, FTPS (explicit or implicit) or plain FTP. No process
//! control: the host restarts the server from its own panel.
//!
//! How a change reaches the host, with no second copy of the server-mod logic:
//! 1. [`mirror`] pulls what the mod logic reads (`kiln/mods`, `kiln/native`, `kiln/eml/mods`, `kiln/disabled`,
//!    `kiln/kept-mod-files`, `mods`, Kiln's receipt and state files) into a local copy of the server folder.
//! 2. [`ops`] runs the Mods page's own code ([`crate::server::control`], [`crate::server::add`]) on a working copy of
//!    that mirror, exactly as for a server on this PC.
//! 3. [`plan`] compares mirror and working copy: the plan the player sees before anything is written.
//! 4. [`push`] backs up what the plan replaces or removes, then writes it through a [`transport::Transport`]: each mod
//!    folder uploaded under a temporary name, then swapped in by renames (journaled, put back on failure), deletions
//!    only of what was first renamed to a `.kiln-` name, never outside `kiln/` and `mods/` ([`transport::Scoped`]).
//!
//! Kiln itself ([`kiln`]) comes from a runtime bundle the launcher has: the server's default components without any
//! `.exe` (rented hosts refuse them; a server does not use them), checked against the server's receipt
//! (`kiln/.install.json`), the old files parked in `kiln/backups/` on the host, `dinput8.dll` second to last and the
//! receipt last.
//!
//! The connection's password (or key passphrase) is kept in the system keyring ([`secret`]); the record in
//! `<data>/servers/<id>.json` holds no secret. An SSH host key or a TLS certificate the system does not trust is shown
//! to the player and pinned once accepted ([`Pin`]); a changed one is refused until the player accepts it again.

pub mod path;
pub mod transport;
pub mod localfs;
pub mod ftp;
pub mod tls;
pub mod sftp;
mod mend;
pub mod secret;
pub mod mirror;
pub mod plan;
pub mod push;
pub mod quirks;
pub mod ops;
pub mod kiln;
#[cfg(test)]
pub(crate) mod fake;
#[cfg(test)]
mod tests;

pub use crate::server::rented::{Auth, Pin, PinKind, Protocol, RentedSpec, TrustRequest};

/// The secret a connection needs (password or key passphrase), never printed.
#[derive(Clone, Default, PartialEq, Eq)]
pub struct Secret(String);

impl Secret {
    pub fn new(s: impl Into<String>) -> Secret {
        Secret(s.into())
    }
    pub fn expose(&self) -> &str {
        &self.0
    }
    pub fn is_empty(&self) -> bool {
        self.0.is_empty()
    }
}

impl std::fmt::Debug for Secret {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(if self.0.is_empty() { "Secret(empty)" } else { "Secret(..)" })
    }
}

impl Drop for Secret {
    fn drop(&mut self) {
        // best effort: overwrite the bytes before the allocation is freed
        // SAFETY: zeroes keep the String valid UTF-8.
        unsafe { self.0.as_bytes_mut().fill(0) };
    }
}
