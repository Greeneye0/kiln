// SPDX-License-Identifier: MIT
//! Test entry point for the launcher, inside gate-self-update's networkless container. A fresh data folder,
//! the same pair::ready_with as the shipping program, and a transport that can only ask the local stand-in.
use kiln_manage::net::{network_error, Response, Transport, WireRequest};
use kiln_manage::paths::DataDirs;
use kiln_manage::runtime_pack::RuntimePin;
use std::io::{Read, Write};
use std::process::{Command, Stdio};

struct Local;

impl Transport for Local {
    fn exchange(&self, req: WireRequest) -> kiln_manage::Result<Response> {
        Err(network_error(&req.url))
    }

    fn download(&self, req: WireRequest, sink: &mut dyn Write) -> kiln_manage::Result<Response> {
        let mut child = Command::new("python3").args(["-I", "/inside.py", "download", &req.url.wire()])
            .stdout(Stdio::piped()).spawn().expect("the lab's transport");
        let mut data = child.stdout.take().unwrap().take(req.max_response.saturating_add(1));
        let n = std::io::copy(&mut data, sink);
        drop(data);
        let ok = child.wait().expect("the stand-in").success();
        let len = n.map_err(|_| network_error(&req.url))?;
        if !ok || len > req.max_response {
            return Err(network_error(&req.url));
        }
        Ok(Response { status: 200, headers: vec![("Content-Length".into(), len.to_string())], body: vec![] })
    }
}

fn main() {
    let pin = RuntimePin::parse(&std::fs::read_to_string("/last/pin.json").unwrap()).unwrap();
    let dirs = DataDirs::at("/player/download-test");
    std::fs::create_dir_all(dirs.runtime()).unwrap();
    let got = kiln_launcher_lib::pair::ready_with(&dirs, &pin, &Local, &mut kiln_manage::task::NoProgress).unwrap();
    assert!(got.fetched);
    let (sha, size) = kiln_manage::hash::sha256_file(&got.bundle.file).unwrap();
    assert_eq!((sha, size), (pin.zip.sha256, pin.zip.size));
}
