// SPDX-License-Identifier: MIT
//! The program `kiln`: its version, then the command line (lib.rs). Only this file is compiled for a new version
//! number, so nothing else belongs here.
fn main() {
    // the MDK packages a release's kiln came with (tools/release/release.sh); none in a local build
    kiln_cli::main(kiln_stamp::version!(), option_env!("KILN_SDK_VERSION"))
}
