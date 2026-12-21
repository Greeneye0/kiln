//! A stop holds one process, not a bare pid through a save, wait or Ctrl-C helper. Linux signals use its pidfd;
//! Windows keeps a query handle open (the pid cannot be reused until it closes), including through the helper.
use super::super::adopt::{self, Facts, Found, RunRecord, System};
use super::super::instance::ServerInstance;
use crate::{Error, ErrorCode, Result};

pub(super) struct Process {
    record: RunRecord,
    #[cfg(target_os = "linux")]
    pin: std::os::fd::OwnedFd,
    #[cfg(windows)]
    _pin: std::os::windows::io::OwnedHandle,
}

fn changed(pid: u32) -> Error {
    Error::new(ErrorCode::Conflict, format!(
        "The server process (pid {pid}) ended, changed, or cannot be verified. Nothing was stopped; look again."
    ))
}

fn act_with<T>(record: &RunRecord, facts: &dyn Facts, act: impl FnOnce() -> Result<T>) -> Result<T> {
    if !adopt::matches_process(record.pid, &record.dir, &record.start, facts) {
        return Err(changed(record.pid));
    }
    act()
}

impl Process {
    pub(super) fn capture(instance: &ServerInstance, found: Found) -> Result<Self> {
        let record = match found {
            Found::Ours { record, .. } => record,
            Found::Other { pid, .. } => adopt::record_of(instance, pid, None, "stop", &System).ok_or_else(|| changed(pid))?,
            Found::Hidden { pid, .. } => return Err(Error::new(ErrorCode::Permission, format!(
                "The server process (pid {pid}) cannot be verified with this launcher's rights, so it was not stopped. \
                 Start the launcher as administrator once to stop it, or stop it from its own console."
            ))),
            Found::Stopped => return Err(Error::new(ErrorCode::NotFound, "the server is not running any more")),
        };
        let pid = record.pid;
        #[cfg(target_os = "linux")]
        let pin = {
            use std::os::fd::FromRawFd;
            // SAFETY: pidfd_open only opens a reference; OwnedFd closes it. Never fall back to signalling a bare pid.
            let fd = unsafe { libc::syscall(libc::SYS_pidfd_open, pid, 0) };
            if fd < 0 { return Err(Error::new(ErrorCode::Permission, format!("cannot hold server pid {pid} for a safe stop: {}", std::io::Error::last_os_error()))); }
            unsafe { std::os::fd::OwnedFd::from_raw_fd(fd as i32) }
        };
        #[cfg(windows)]
        let pin = {
            use std::os::windows::io::FromRawHandle;
            use windows_sys::Win32::System::Threading::{OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION};
            // SAFETY: query only; OwnedHandle closes it. Keeping it open prevents pid reuse during the stop.
            let handle = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
            if handle.is_null() { return Err(changed(pid)); }
            unsafe { std::os::windows::io::OwnedHandle::from_raw_handle(handle) }
        };
        #[cfg(not(any(target_os = "linux", windows)))]
        return Err(Error::new(ErrorCode::Unsupported, "a safe local server stop requires Linux or Windows"));
        #[cfg(any(target_os = "linux", windows))]
        {
            let process = Self {
                record,
                #[cfg(target_os = "linux")]
                pin,
                #[cfg(windows)]
                _pin: pin,
            };
            process.act(|| Ok(()))?;
            Ok(process)
        }
    }

    pub(super) fn pid(&self) -> u32 { self.record.pid }
    pub(super) fn started(&self) -> Option<i64> {
        self.record.started.as_deref().and_then(crate::util::parse_rfc3339)
    }
    pub(super) fn alive(&self) -> bool {
        #[cfg(target_os = "linux")]
        {
            use std::os::fd::AsRawFd;
            let mut fd = libc::pollfd { fd: self.pin.as_raw_fd(), events: libc::POLLIN, revents: 0 };
            // SAFETY: one valid pollfd; a pidfd becomes readable when its process exits, never for a replacement.
            let ready = unsafe { libc::poll(&mut fd, 1, 0) };
            ready <= 0 || fd.revents & libc::POLLIN == 0
        }
        #[cfg(not(target_os = "linux"))]
        { crate::proc::alive(self.pid()) }
    }
    pub(super) fn act<T>(&self, act: impl FnOnce() -> Result<T>) -> Result<T> {
        act_with(&self.record, &System, act)
    }
    #[cfg(unix)]
    pub(super) fn signal(&self, signal: i32) -> Result<()> {
        self.act(|| {
            #[cfg(target_os = "linux")]
            {
                use std::os::fd::AsRawFd;
                // SAFETY: sends only to the process held by this pidfd, even if its numeric pid was reused.
                let rc = unsafe { libc::syscall(libc::SYS_pidfd_send_signal, self.pin.as_raw_fd(), signal, std::ptr::null::<libc::siginfo_t>(), 0) };
                if rc == 0 { return Ok(()); }
                Err(Error::new(ErrorCode::Permission, format!("signal {signal} to pid {}: {}", self.pid(), std::io::Error::last_os_error())))
            }
            #[cfg(not(target_os = "linux"))]
            { let _ = signal; Err(Error::new(ErrorCode::Unsupported, "pidfd signals require Linux")) }
        })
    }
    pub(super) fn terminate(&self) -> Result<()> {
        self.act(|| {
            #[cfg(windows)]
            {
                use windows_sys::Win32::Foundation::CloseHandle;
                use windows_sys::Win32::System::Threading::{OpenProcess, TerminateProcess, PROCESS_TERMINATE};
                // SAFETY: the query handle still holds this process's pid; this additional handle cannot name a
                // replacement. Identity was checked immediately above, before obtaining termination rights.
                unsafe {
                    let h = OpenProcess(PROCESS_TERMINATE, 0, self.pid());
                    if h.is_null() { return Err(Error::new(ErrorCode::Permission, format!("cannot open pid {}", self.pid()))); }
                    let ok = TerminateProcess(h, 0);
                    CloseHandle(h);
                    if ok == 0 { return Err(Error::new(ErrorCode::Permission, format!("cannot terminate pid {}", self.pid()))); }
                }
                Ok(())
            }
            #[cfg(not(windows))]
            { Err(Error::new(ErrorCode::Unsupported, "terminate is for Windows servers")) }
        })
    }
}

/// Positive listener ownership, not just endpoint.json's claim. Only native Windows admin stops use this.
pub(super) fn owns_endpoint(ep: &crate::admin::protocol::Endpoint, pid: u32) -> bool {
    #[cfg(windows)]
    {
        use windows_sys::Win32::NetworkManagement::IpHelper::{GetExtendedTcpTable, MIB_TCPROW_OWNER_PID, MIB_TCP6ROW_OWNER_PID, TCP_TABLE_OWNER_PID_LISTENER};
        use windows_sys::Win32::Networking::WinSock::{AF_INET, AF_INET6};
        let ipv6 = match ep.host.as_str() { "127.0.0.1" => false, "::1" => true, _ => return false };
        let af = if ipv6 { AF_INET6 } else { AF_INET } as u32;
        let mut size = 0;
        // SAFETY: the first call asks for the size, the second fills an owned buffer. Table rows are read unaligned
        // only after checking the returned byte length; the DWORD count is not trusted to fit the buffer.
        unsafe {
            GetExtendedTcpTable(std::ptr::null_mut(), &mut size, 0, af, TCP_TABLE_OWNER_PID_LISTENER, 0);
            if size < 4 { return false; }
            let mut bytes = vec![0u8; size as usize];
            if GetExtendedTcpTable(bytes.as_mut_ptr().cast(), &mut size, 0, af, TCP_TABLE_OWNER_PID_LISTENER, 0) != 0 { return false; }
            let count = u32::from_ne_bytes(bytes[..4].try_into().unwrap()) as usize;
            let row_size = if ipv6 { std::mem::size_of::<MIB_TCP6ROW_OWNER_PID>() } else { std::mem::size_of::<MIB_TCPROW_OWNER_PID>() };
            if count > (bytes.len() - 4) / row_size { return false; }
            (0..count).any(|i| {
                let p = bytes.as_ptr().add(4 + i * row_size);
                let (owner, port, local) = if ipv6 {
                    let row = p.cast::<MIB_TCP6ROW_OWNER_PID>().read_unaligned();
                    (row.dwOwningPid, row.dwLocalPort, row.ucLocalAddr == std::net::Ipv6Addr::LOCALHOST.octets() || row.ucLocalAddr == [0; 16])
                } else {
                    let row = p.cast::<MIB_TCPROW_OWNER_PID>().read_unaligned();
                    (row.dwOwningPid, row.dwLocalPort, row.dwLocalAddr == u32::from_ne_bytes([127, 0, 0, 1]) || row.dwLocalAddr == 0)
                };
                owner == pid && u16::from_be(port as u16) == ep.port && local
            })
        }
    }
    #[cfg(not(windows))]
    { let _ = (ep, pid); false }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::Cell;
    use std::path::Path;
    use std::time::SystemTime;

    struct Fake { stamp: Cell<&'static str>, program: Cell<Option<bool>> }
    impl Facts for Fake {
        fn start_stamp(&self, _: u32) -> Option<String> { Some(self.stamp.get().into()) }
        fn started(&self, _: u32) -> Option<SystemTime> { None }
        fn runs_server(&self, _: u32, _: &Path) -> Option<bool> { self.program.get() }
        fn can_end(&self, _: u32) -> Option<bool> { Some(true) }
        fn scan(&self, _: &ServerInstance) -> Option<u32> { Some(77) }
    }
    #[cfg(windows)]
    #[test]
    fn a_held_windows_fake_can_be_ended_but_its_stale_identity_cannot() {
        use std::process::{Child, Command, Stdio};
        if std::env::var_os("KILN_STOP_PROCESS_HELPER").is_some() {
            std::io::copy(&mut std::io::stdin().lock(), &mut std::io::sink()).unwrap();
            return;
        }
        struct Fixture { dir: std::path::PathBuf, child: Option<Child> }
        impl Drop for Fixture {
            fn drop(&mut self) {
                if let Some(c) = &mut self.child { let _ = c.kill(); let _ = c.wait(); }
                let _ = std::fs::remove_dir_all(&self.dir);
            }
        }
        let dir = std::env::temp_dir().join(format!("kiln-stop-{}", crate::util::uuid_v4().unwrap()));
        std::fs::create_dir(&dir).unwrap();
        let mut fixture = Fixture { dir, child: None };
        let image = fixture.dir.join(crate::server::game::EXE);
        std::fs::copy(std::env::current_exe().unwrap(), &image).unwrap();
        fixture.child = Some(Command::new(&image).args(["--exact", "server::run::stop_process::tests::a_held_windows_fake_can_be_ended_but_its_stale_identity_cannot"])
            .env("KILN_STOP_PROCESS_HELPER", "1").stdin(Stdio::piped()).stdout(Stdio::null()).spawn().unwrap());
        let pid = fixture.child.as_ref().unwrap().id();
        let inst = crate::server::supervise::folder_instance(&fixture.dir).unwrap();
        let process = Process::capture(&inst, Found::Other { pid, ended: false }).unwrap();
        assert!(process.alive());
        process.terminate().unwrap();
        fixture.child.as_mut().unwrap().wait().unwrap();
        assert!(!process.alive());
        assert!(process.act::<()>(|| panic!("never act on a stale identity")).is_err());
    }

    #[cfg(windows)]
    #[test]
    fn the_stop_endpoint_must_be_owned_by_the_held_process() {
        for address in ["127.0.0.1:0", "[::1]:0"] {
            let listener = std::net::TcpListener::bind(address).unwrap();
            let addr = listener.local_addr().unwrap();
            let ep = serde_json::from_value(serde_json::json!({
                "format": 1, "protocol": "KAP/1", "host": addr.ip().to_string(), "port": addr.port(),
                "pid": std::process::id(), "started": crate::util::now_rfc3339()
            })).unwrap();
            assert!(owns_endpoint(&ep, std::process::id()), "{address}");
            assert!(!owns_endpoint(&ep, u32::MAX - 3), "a matching endpoint file never proves socket ownership");
            drop(listener);
            assert!(!owns_endpoint(&ep, std::process::id()), "closed listener");
        }
    }

    #[test]
    fn an_admin_stop_requires_the_native_pid_start_and_local_endpoint() {
        let mut ep: crate::admin::protocol::Endpoint = serde_json::from_value(serde_json::json!({
            "format": 1, "protocol": "KAP/1", "host": "127.0.0.1", "port": 1,
            "pid": 77, "started": crate::util::rfc3339(1_800_000_001)
        })).unwrap();
        let matches = |ep: &crate::admin::protocol::Endpoint, native| super::super::stop_endpoint_matches(ep, 77, Some(1_800_000_000), native);
        assert!(matches(&ep, true));
        assert!(!matches(&ep, false), "Wine's Windows pid is not a host pid");
        ep.pid = 78;
        assert!(!matches(&ep, true), "an endpoint from another server");
        ep.pid = 77;
        ep.started = crate::util::rfc3339(1_799_999_999);
        assert!(!matches(&ep, true), "a stale endpoint from before a reused pid");
        ep.started = crate::util::rfc3339(1_800_000_001);
        ep.host = "192.0.2.1".into();
        assert!(!matches(&ep, true), "never stop an external endpoint");
    }

    #[test]
    fn every_stop_action_rechecks_the_original_identity() {
        let f = Fake { stamp: Cell::new("linux:boot:100"), program: Cell::new(Some(true)) };
        let record = RunRecord { format: 1, server: "fake".into(), dir: "/fake".into(), exe: "/fake/enshrouded_server.exe".into(),
            pid: 77, start: f.stamp.get().into(), started: None, run_id: None, via: None, kept: false, kiln_expected: None, by: "test".into(), at: "".into() };
        let calls = Cell::new(0);
        act_with(&record, &f, || { calls.set(calls.get() + 1); Ok(()) }).unwrap();
        // The graceful stop / save / wait ended; the pid is now a different run of the same program.
        f.stamp.set("linux:boot:101");
        let e = act_with(&record, &f, || { calls.set(calls.get() + 1); Ok(()) }).unwrap_err();
        assert_eq!(e.code, ErrorCode::Conflict);
        assert!(e.message.contains("Nothing was stopped"));
        assert_eq!(calls.get(), 1, "no force kill or admin stop of the replacement");
        f.stamp.set("linux:boot:100");
        for program in [Some(false), None] {
            f.program.set(program);
            assert!(act_with::<()>(&record, &f, || panic!("unverified process must not receive an action")).is_err());
        }
    }
}
