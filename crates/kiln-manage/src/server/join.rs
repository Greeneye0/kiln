//! (1.0.0) "Join at" on a local server's page: what a player types into the game's Join > Dedicated server > Search by
//! IPv4. This PC, the home network's IPv4 of each likely adapter, and the UDP port the server listens on.
//!
//! Kiln asks nobody for the address the internet sees: the page says in words what friends from outside need (the
//! router's public address and the forwarded port). An address of the internet is listed only when an adapter of this PC
//! has it itself (a rented machine).
//!
//! Adapters of virtual machines and containers are left out (nobody else reaches them). VPN adapters are listed and
//! marked: friends in the same VPN join there.

use super::instance::ServerInstance;
use crate::Result;
use serde::Serialize;
use std::net::Ipv4Addr;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "kebab-case")]
pub enum JoinKind {
    /// 127.0.0.1: only from this PC.
    ThisPc,
    /// The home network.
    Network,
    /// A VPN: only from PCs in it.
    Vpn,
    /// An address of the internet this PC has itself.
    Public,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct JoinAddress {
    pub address: String,
    pub kind: JoinKind,
    /// The adapter's name ("Ethernet", "wlan0"); none for this PC.
    pub adapter: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ServerJoin {
    pub server_id: String,
    /// UDP, `queryPort` in enshrouded_server.json: the port the game's search wants and a router forwards.
    pub port: u16,
    /// `ip` in enshrouded_server.json when it names one address: the server answers only there.
    pub only: Option<String>,
    pub addresses: Vec<JoinAddress>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Nature {
    Lan,
    Vpn,
    /// Of a virtual machine or container.
    Virtual,
}

/// One IPv4 address of an adapter that is up.
#[derive(Debug, Clone)]
pub(crate) struct Adapter {
    pub name: String,
    pub ip: Ipv4Addr,
    pub nature: Nature,
    /// It has the way to the internet: the home network, most likely.
    pub gateway: bool,
}

/// What an adapter is by its name and description, as its system and maker call it. None: they say nothing.
fn nature_by_name(name: &str, description: &str) -> Option<Nature> {
    let (n, d) = (name.to_ascii_lowercase(), description.to_ascii_lowercase());
    let starts = |list: &[&str]| list.iter().any(|p| n.strip_prefix(p).is_some_and(|rest| rest.chars().all(|c| !c.is_ascii_alphabetic())));
    let has = |list: &[&str]| list.iter().any(|p| n.contains(p) || d.contains(p));
    // VPN programs first: some call their adapter "virtual"
    if starts(&["tun", "utun", "ppp", "wg", "zt", "ipsec"])
        || has(&["vpn", "tailscale", "zerotier", "wireguard", "wintun", "tap-windows", "hamachi", "nordlynx", "mullvad", "radmin", "netbird"])
    {
        return Some(Nature::Vpn);
    }
    if starts(&["docker", "virbr", "vmnet", "vboxnet", "vnet", "lxcbr", "lxdbr", "podman", "cni", "waydroid"])
        || n.starts_with("br-") || n.starts_with("veth") || n.starts_with("vethernet")
        || has(&["hyper-v", "virtualbox", "vmware", "(wsl", "docker", "parallels"])
    {
        return Some(Nature::Virtual);
    }
    None
}

/// The addresses to show, the likeliest first: this PC, the home network (the adapter with the way to the internet
/// first), the internet's, then VPNs. `only`: the one address the server listens on.
pub(crate) fn addresses(adapters: &[Adapter], only: Option<Ipv4Addr>) -> Vec<JoinAddress> {
    let this_pc = || JoinAddress { address: Ipv4Addr::LOCALHOST.to_string(), kind: JoinKind::ThisPc, adapter: None };
    let kind = |ip: Ipv4Addr, nature: Nature| {
        // 100.64.0.0/10: the range VPNs like Tailscale give their members
        let shared = ip.octets()[0] == 100 && ip.octets()[1] & 0xC0 == 64;
        match nature {
            Nature::Vpn => JoinKind::Vpn,
            _ if shared => JoinKind::Vpn,
            _ if ip.is_private() => JoinKind::Network,
            _ => JoinKind::Public,
        }
    };
    let useless = |ip: Ipv4Addr| ip.is_loopback() || ip.is_link_local() || ip.is_unspecified() || ip.is_multicast() || ip.is_broadcast();
    if let Some(ip) = only {
        if ip.is_loopback() {
            return vec![this_pc()];
        }
        let at = adapters.iter().find(|a| a.ip == ip);
        return vec![JoinAddress { address: ip.to_string(), kind: kind(ip, at.map_or(Nature::Lan, |a| a.nature)), adapter: at.map(|a| a.name.clone()) }];
    }
    let mut found: Vec<(u8, bool, JoinAddress)> = Vec::new();
    for a in adapters.iter().filter(|a| a.nature != Nature::Virtual && !useless(a.ip)) {
        let kind = kind(a.ip, a.nature);
        let address = a.ip.to_string();
        if found.iter().any(|(_, _, x)| x.address == address) {
            continue;
        }
        let rank = match kind { JoinKind::ThisPc => 0, JoinKind::Network => 1, JoinKind::Public => 2, JoinKind::Vpn => 3 };
        found.push((rank, !a.gateway, JoinAddress { address, kind, adapter: Some(a.name.clone()) }));
    }
    found.sort_by_key(|(rank, no_gateway, _)| (*rank, *no_gateway));
    std::iter::once(this_pc()).chain(found.into_iter().map(|(_, _, x)| x)).collect()
}

/// `ip` of enshrouded_server.json when it names one address (the default 0.0.0.0 is every address).
fn only_address(text: &str) -> Option<Ipv4Addr> {
    let root = crate::jsonc::parse_tree(text.trim_start_matches('\u{feff}')).ok()?;
    let ip: Ipv4Addr = root.get("ip")?.as_str()?.trim().parse().ok()?;
    (!ip.is_unspecified()).then_some(ip)
}

/// Where the local server `instance` is joined. A remote server: Unsupported (its host's address is the owner's to know).
pub fn read(instance: &ServerInstance) -> Result<ServerJoin> {
    let dir = instance.local_dir()?;
    let text = std::fs::read_to_string(dir.join(super::game::CONFIG)).unwrap_or_default();
    let only = only_address(&text);
    // the file's port: what the next start listens on, also when the record is older
    let port = super::game::parse_config(&text).map(|c| c.query_port).unwrap_or(instance.query_port);
    Ok(ServerJoin { server_id: instance.id.clone(), port, only: only.map(|ip| ip.to_string()), addresses: addresses(&system::adapters(), only) })
}

#[cfg(unix)]
mod system {
    use super::{Adapter, Nature, nature_by_name};
    use std::net::Ipv4Addr;

    /// The adapters that are up, with their IPv4 addresses. None readable: an empty list (this PC's own address stays).
    pub fn adapters() -> Vec<Adapter> {
        let mut out = Vec::new();
        let mut list: *mut libc::ifaddrs = std::ptr::null_mut();
        // SAFETY: getifaddrs fills `list` with a linked list that stays valid until freeifaddrs; every pointer in it is
        // checked before it is read, and nothing of it is kept.
        unsafe {
            if libc::getifaddrs(&mut list) != 0 {
                return out;
            }
            let mut at = list;
            while let Some(i) = at.as_ref() {
                at = i.ifa_next;
                let up = i.ifa_flags & libc::IFF_UP as libc::c_uint != 0;
                let Some(a) = i.ifa_addr.as_ref().filter(|a| up && i32::from(a.sa_family) == libc::AF_INET) else { continue };
                let v4 = &*std::ptr::from_ref(a).cast::<libc::sockaddr_in>();
                let ip = Ipv4Addr::from(u32::from_be(v4.sin_addr.s_addr));
                let name = std::ffi::CStr::from_ptr(i.ifa_name).to_string_lossy().into_owned();
                let point_to_point = i.ifa_flags & libc::IFF_POINTOPOINT as libc::c_uint != 0;
                let gateway = has_default_route(&name);
                let nature = nature(&name, point_to_point, gateway);
                out.push(Adapter { name, ip, nature, gateway });
            }
            libc::freeifaddrs(list);
        }
        out
    }

    fn nature(name: &str, point_to_point: bool, gateway: bool) -> Nature {
        if let Some(n) = nature_by_name(name, "") {
            return n;
        }
        if point_to_point {
            return Nature::Vpn;
        }
        if cfg!(target_os = "linux") && !gateway && !real_card(name, 0) {
            return Nature::Virtual;
        }
        Nature::Lan
    }

    /// Linux: a card, or a bridge, bond or VLAN over one (`lower_<name>`). Without /sys every adapter counts as one.
    fn real_card(name: &str, depth: u8) -> bool {
        let dir = std::path::Path::new("/sys/class/net").join(name);
        if !dir.exists() || dir.join("device").exists() {
            return true;
        }
        depth < 3 && std::fs::read_dir(&dir).into_iter().flatten().flatten()
            .filter_map(|e| e.file_name().to_str().and_then(|n| n.strip_prefix("lower_")).map(str::to_string))
            .any(|lower| real_card(&lower, depth + 1))
    }

    /// Linux's IPv4 route table; elsewhere (a Mac runs no local server) no adapter is preferred.
    fn has_default_route(name: &str) -> bool {
        std::fs::read_to_string("/proc/net/route").is_ok_and(|t| t.lines().skip(1).any(|l| {
            let mut f = l.split_whitespace();
            f.next() == Some(name) && f.next() == Some("00000000")
        }))
    }
}

#[cfg(windows)]
mod system {
    use super::{Adapter, Nature, nature_by_name};
    use std::net::Ipv4Addr;
    use windows_sys::Win32::NetworkManagement::IpHelper::{
        GAA_FLAG_INCLUDE_GATEWAYS, GAA_FLAG_SKIP_ANYCAST, GAA_FLAG_SKIP_DNS_SERVER, GAA_FLAG_SKIP_MULTICAST, GetAdaptersAddresses, IP_ADAPTER_ADDRESSES_LH,
    };
    use windows_sys::Win32::Networking::WinSock::{AF_INET, SOCKADDR_IN};

    /// IfOperStatusUp, and the interface types of a loopback, a dial-up link and a tunnel.
    const UP: i32 = 1;
    const LOOPBACK: u32 = 24;
    const PPP: u32 = 23;
    const TUNNEL: u32 = 131;

    /// SAFETY: `p` is null or a NUL-terminated UTF-16 text.
    unsafe fn text(p: *const u16) -> String {
        if p.is_null() {
            return String::new();
        }
        let mut n = 0;
        // SAFETY: the caller's word: the text ends with a NUL.
        unsafe {
            while *p.add(n) != 0 {
                n += 1;
            }
            String::from_utf16_lossy(std::slice::from_raw_parts(p, n))
        }
    }

    /// The adapters that are up, with their IPv4 addresses. None readable: an empty list (this PC's own address stays).
    pub fn adapters() -> Vec<Adapter> {
        let flags = GAA_FLAG_INCLUDE_GATEWAYS | GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST | GAA_FLAG_SKIP_DNS_SERVER;
        let mut size = 32 * 1024u32;
        for _ in 0..4 {
            // u64s: the structure's alignment
            let mut buf = vec![0u64; (size as usize).div_ceil(8)];
            let first = buf.as_mut_ptr().cast::<IP_ADAPTER_ADDRESSES_LH>();
            // SAFETY: `first` has `size` writable bytes, aligned for the structure.
            match unsafe { GetAdaptersAddresses(u32::from(AF_INET), flags, std::ptr::null(), first, &mut size) } {
                // SAFETY: the call filled `buf` with a linked list that points into it.
                0 => return unsafe { read(first) },
                // ERROR_BUFFER_OVERFLOW: `size` is what it needs now
                111 => {}
                _ => return Vec::new(),
            }
        }
        Vec::new()
    }

    /// SAFETY: `at` is null or a list GetAdaptersAddresses filled, whose buffer is alive.
    unsafe fn read(mut at: *const IP_ADAPTER_ADDRESSES_LH) -> Vec<Adapter> {
        let mut out = Vec::new();
        // SAFETY: the caller's word; every pointer of the list is checked before it is read.
        unsafe {
            while let Some(a) = at.as_ref() {
                at = a.Next;
                if a.OperStatus != UP || a.IfType == LOOPBACK {
                    continue;
                }
                let name = text(a.FriendlyName);
                let nature = nature_by_name(&name, &text(a.Description))
                    .unwrap_or(if matches!(a.IfType, PPP | TUNNEL) { Nature::Vpn } else { Nature::Lan });
                let mut unicast = a.FirstUnicastAddress;
                while let Some(u) = unicast.as_ref() {
                    unicast = u.Next;
                    let Some(s) = u.Address.lpSockaddr.as_ref().filter(|s| s.sa_family == AF_INET) else { continue };
                    let v4 = &*std::ptr::from_ref(s).cast::<SOCKADDR_IN>();
                    let ip = Ipv4Addr::from(u32::from_be(v4.sin_addr.S_un.S_addr));
                    out.push(Adapter { name: name.clone(), ip, nature, gateway: !a.FirstGatewayAddress.is_null() });
                }
            }
        }
        out
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn a(name: &str, description: &str, ip: &str, gateway: bool) -> Adapter {
        Adapter { name: name.into(), ip: ip.parse().unwrap(), nature: nature_by_name(name, description).unwrap_or(Nature::Lan), gateway }
    }

    fn shown(list: &[JoinAddress]) -> Vec<(JoinKind, &str)> {
        list.iter().map(|x| (x.kind, x.address.as_str())).collect()
    }

    #[test]
    fn several_adapters_the_home_network_first_vpns_marked_virtual_ones_left_out() {
        let windows = [
            a("vEthernet (WSL (Hyper-V firewall))", "Hyper-V Virtual Ethernet Adapter", "172.29.0.1", false),
            a("VirtualBox Host-Only Network", "VirtualBox Host-Only Ethernet Adapter", "192.168.56.1", false),
            a("VMware Network Adapter VMnet8", "VMware Virtual Ethernet Adapter for VMnet8", "192.168.142.1", false),
            a("Radmin VPN", "Famatech Radmin VPN Ethernet Adapter", "26.12.13.14", false),
            a("Ethernet 2", "Realtek USB GbE", "10.0.0.5", false),
            a("WLAN", "Intel(R) Wi-Fi 6 AX200 160MHz", "192.168.1.23", true),
            a("Local Area Connection", "TAP-Windows Adapter V9", "10.8.0.2", false),
            a("Bluetooth", "Bluetooth Device (Personal Area Network)", "169.254.10.1", false),
        ];
        assert_eq!(shown(&addresses(&windows, None)), [
            (JoinKind::ThisPc, "127.0.0.1"), (JoinKind::Network, "192.168.1.23"), (JoinKind::Network, "10.0.0.5"),
            (JoinKind::Vpn, "26.12.13.14"), (JoinKind::Vpn, "10.8.0.2"),
        ]);
        let linux = [
            a("lo", "", "127.0.0.1", false), a("docker0", "", "172.17.0.1", false), a("br-1a2b3c", "", "172.18.0.1", false),
            a("virbr0", "", "192.168.122.1", false), a("tailscale0", "", "100.101.102.103", false), a("wg0", "", "10.9.0.1", false),
            a("enp5s0", "", "192.168.178.20", true),
        ];
        assert_eq!(shown(&addresses(&linux, None)), [
            (JoinKind::ThisPc, "127.0.0.1"), (JoinKind::Network, "192.168.178.20"), (JoinKind::Vpn, "100.101.102.103"), (JoinKind::Vpn, "10.9.0.1"),
        ]);
    }

    #[test]
    fn an_internet_address_of_this_pc_is_called_that_and_no_adapter_leaves_this_pc() {
        assert_eq!(shown(&addresses(&[a("eth0", "", "203.0.113.7", true), a("eth0", "", "203.0.113.7", true)], None)),
            [(JoinKind::ThisPc, "127.0.0.1"), (JoinKind::Public, "203.0.113.7")]);
        assert_eq!(shown(&addresses(&[], None)), [(JoinKind::ThisPc, "127.0.0.1")]);
    }

    #[test]
    fn a_server_bound_to_one_address_is_joined_only_there() {
        assert_eq!(only_address(r#"{ "ip": "0.0.0.0" }"#), None);
        assert_eq!(only_address("not json"), None);
        let ip = only_address("\u{feff}{ // home\n \"ip\": \"192.168.1.23\" }");
        let list = addresses(&[a("eth0", "", "192.168.1.23", true), a("wlan0", "", "192.168.1.24", false)], ip);
        assert_eq!(shown(&list), [(JoinKind::Network, "192.168.1.23")]);
        assert_eq!(list[0].adapter.as_deref(), Some("eth0"));
        assert_eq!(shown(&addresses(&[], only_address(r#"{"ip":"127.0.0.1"}"#))), [(JoinKind::ThisPc, "127.0.0.1")]);
    }

    #[test]
    fn this_machines_own_adapters_can_be_read() {
        // whatever the machine has: no crash, no loopback twice, every address a real one
        let list = addresses(&system::adapters(), None);
        assert_eq!(list.iter().filter(|x| x.kind == JoinKind::ThisPc).count(), 1);
        assert!(list.iter().all(|x| x.address.parse::<Ipv4Addr>().is_ok_and(|ip| !ip.is_unspecified())), "{list:?}");
    }

    #[test]
    fn the_port_is_the_files_and_a_remote_server_has_no_join_addresses_here() {
        let d = std::env::temp_dir().join(format!("kiln-join-{}", crate::util::uuid_v4().unwrap()));
        std::fs::create_dir_all(&d).unwrap();
        std::fs::write(d.join(super::super::game::CONFIG), super::super::game::default_config("Lab", 26091).unwrap()).unwrap();
        let mut s = super::super::instance::windows_instance("lab", "Lab", &d);
        s.query_port = 15637;
        let j = read(&s).unwrap();
        assert_eq!((j.port, j.only, j.addresses[0].address.as_str()), (26091, None, "127.0.0.1"));
        s.dir = None;
        assert_eq!(read(&s).unwrap_err().code, crate::ErrorCode::Unsupported);
        std::fs::remove_dir_all(&d).ok();
    }
}
