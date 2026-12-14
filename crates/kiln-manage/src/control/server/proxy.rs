//! The PROXY protocol (HAProxy's, v1 text and v2 binary) from the proxies a host names (control-port.md section 7):
//! a TCP proxy in front of the port (Traefik's `tls.passthrough`, HAProxy's `mode tcp`, nginx's `stream`) makes every
//! client look like the proxy, so the per-address limits would be one limit for everybody, and one stranger's failed
//! logins would make everyone wait. With [`super::Config::proxy_from`] (`KILN_CONTROL_PROXY_FROM`), a connection from
//! one of those addresses must start with a PROXY header, and the client's address in it is the one the limits and
//! the audit log use. Nobody else may send one: from any other address the header is not read (TLS then fails).

use std::net::{IpAddr, Ipv4Addr, Ipv6Addr, SocketAddr};
use tokio::io::{AsyncRead, AsyncReadExt};

/// An address or a range: `203.0.113.7`, `10.0.0.0/8`, `2001:db8::/32`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Cidr {
    net: IpAddr,
    bits: u8,
}

/// An IPv4-mapped IPv6 address as IPv4 (as the limits count it).
fn canonical(ip: IpAddr) -> IpAddr {
    match ip {
        IpAddr::V6(v6) => v6.to_ipv4_mapped().map(IpAddr::V4).unwrap_or(ip),
        v4 => v4,
    }
}

fn prefix_eq(a: &[u8], b: &[u8], bits: u8) -> bool {
    let full = usize::from(bits / 8);
    if a[..full] != b[..full] {
        return false;
    }
    let rest = bits % 8;
    rest == 0 || (a[full] ^ b[full]) & (0xffu8 << (8 - rest)) == 0
}

impl Cidr {
    pub fn parse(s: &str) -> Option<Cidr> {
        let s = s.trim();
        let (a, b) = match s.split_once('/') {
            Some((a, b)) => (a, Some(b)),
            None => (s, None),
        };
        let net: IpAddr = a.parse().ok()?;
        let max = if net.is_ipv4() { 32 } else { 128 };
        let bits = match b {
            Some(b) => b.parse::<u8>().ok().filter(|b| *b <= max)?,
            None => max,
        };
        // `::ffff:10.0.0.0/104` is `10.0.0.0/8`
        match (net, canonical(net)) {
            (IpAddr::V6(_), IpAddr::V4(v4)) if bits >= 96 => Some(Cidr { net: IpAddr::V4(v4), bits: bits - 96 }),
            _ => Some(Cidr { net, bits }),
        }
    }

    /// One address (`/32`, `/128`), not a range.
    pub fn is_single(&self) -> bool {
        self.bits == if self.net.is_ipv4() { 32 } else { 128 }
    }

    pub fn contains(&self, ip: IpAddr) -> bool {
        match (self.net, canonical(ip)) {
            (IpAddr::V4(n), IpAddr::V4(i)) => prefix_eq(&n.octets(), &i.octets(), self.bits),
            (IpAddr::V6(n), IpAddr::V6(i)) => prefix_eq(&n.octets(), &i.octets(), self.bits),
            _ => false,
        }
    }
}

impl std::fmt::Display for Cidr {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{}/{}", self.net, self.bits)
    }
}

/// `KILN_CONTROL_PROXY_FROM`: addresses and ranges, split by commas or spaces (empty: no proxy).
pub fn parse_list(s: &str) -> std::result::Result<Vec<Cidr>, String> {
    s.split(|c: char| c == ',' || c.is_whitespace())
        .filter(|p| !p.is_empty())
        .map(|p| Cidr::parse(p).ok_or_else(|| format!("{p:?} is not an address or a range such as 10.0.0.0/8")))
        .collect()
}

/// v2's first 12 bytes.
pub const V2_SIGNATURE: [u8; 12] = *b"\r\n\r\n\0\r\nQUIT\n";
/// The longest v1 line (the protocol's own limit, `\r\n` included).
pub const V1_MAX: usize = 107;
/// The most v2 address and TLV bytes read (the addresses take 36 at most; the rest is TLVs).
pub const V2_MAX: usize = 4096;

fn bad(why: &str) -> std::io::Error {
    std::io::Error::new(std::io::ErrorKind::InvalidData, why.to_string())
}

/// Reads the header a named proxy sends before the TLS bytes, and nothing after it. Answers the client's address;
/// `None` for the proxy's own checks (v2 `LOCAL`, v1 `UNKNOWN`, not TCP), where the proxy's address stands. `Err`:
/// no header or a bad one (the connection is dropped).
pub async fn read_header<R: AsyncRead + Unpin>(r: &mut R) -> std::io::Result<Option<SocketAddr>> {
    let mut head = [0u8; 5];
    r.read_exact(&mut head).await?;
    if &head == b"PROXY" {
        // a byte at a time: the TLS ClientHello follows the line at once
        let mut line = head.to_vec();
        while line.last() != Some(&b'\n') {
            if line.len() >= V1_MAX {
                return Err(bad("a PROXY v1 line over 107 bytes"));
            }
            line.push(r.read_u8().await?);
        }
        return parse_v1(&line).ok_or_else(|| bad("a bad PROXY v1 line"));
    }
    if head[..] == V2_SIGNATURE[..5] {
        let mut hdr = [0u8; 16];
        hdr[..5].copy_from_slice(&head);
        r.read_exact(&mut hdr[5..]).await?;
        let len = usize::from(u16::from_be_bytes([hdr[14], hdr[15]]));
        if hdr[..12] != V2_SIGNATURE || len > V2_MAX {
            return Err(bad("a bad PROXY v2 header"));
        }
        let mut body = vec![0u8; len];
        r.read_exact(&mut body).await?;
        return parse_v2(&hdr, &body).ok_or_else(|| bad("a bad PROXY v2 header"));
    }
    Err(bad("no PROXY header from a proxy named in KILN_CONTROL_PROXY_FROM"))
}

/// `PROXY TCP4 <src> <dst> <sport> <dport>\r\n` (or `TCP6`, or `UNKNOWN ...`).
pub fn parse_v1(line: &[u8]) -> Option<Option<SocketAddr>> {
    let s = std::str::from_utf8(line).ok()?.strip_suffix("\r\n")?;
    let mut parts = s.split(' ');
    if parts.next()? != "PROXY" {
        return None;
    }
    let fam = parts.next()?;
    if fam == "UNKNOWN" {
        return Some(None);
    }
    let src: IpAddr = parts.next()?.parse().ok()?;
    let dst: IpAddr = parts.next()?.parse().ok()?;
    let sport: u16 = parts.next()?.parse().ok()?;
    let _dport: u16 = parts.next()?.parse().ok()?;
    let v4 = match fam {
        "TCP4" => true,
        "TCP6" => false,
        _ => return None,
    };
    if parts.next().is_some() || src.is_ipv4() != v4 || dst.is_ipv4() != v4 {
        return None;
    }
    Some(Some(SocketAddr::new(src, sport)))
}

/// The 16-byte v2 header and what follows it (`len` bytes).
pub fn parse_v2(hdr: &[u8; 16], body: &[u8]) -> Option<Option<SocketAddr>> {
    if hdr[..12] != V2_SIGNATURE || hdr[12] >> 4 != 2 {
        return None;
    }
    match hdr[12] & 0x0f {
        0 => return Some(None),
        1 => {}
        _ => return None,
    }
    match hdr[13] {
        // TCP over IPv4: src, dst, sport, dport
        0x11 => {
            let b = body.get(..12)?;
            let src = Ipv4Addr::new(b[0], b[1], b[2], b[3]);
            Some(Some(SocketAddr::new(IpAddr::V4(src), u16::from_be_bytes([b[8], b[9]]))))
        }
        // TCP over IPv6
        0x21 => {
            let b = body.get(..36)?;
            let mut o = [0u8; 16];
            o.copy_from_slice(&b[..16]);
            Some(Some(SocketAddr::new(IpAddr::V6(Ipv6Addr::from(o)), u16::from_be_bytes([b[32], b[33]]))))
        }
        // unspecified, UDP, UNIX: not a TCP client's address
        _ => Some(None),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn v2(cmd: u8, fam: u8, body: &[u8]) -> Vec<u8> {
        let mut v = V2_SIGNATURE.to_vec();
        v.push(0x20 | cmd);
        v.push(fam);
        v.extend_from_slice(&(body.len() as u16).to_be_bytes());
        v.extend_from_slice(body);
        v
    }

    async fn read(bytes: &[u8]) -> (std::io::Result<Option<SocketAddr>>, Vec<u8>) {
        let mut r = bytes;
        let got = read_header(&mut r).await;
        (got, r.to_vec())
    }

    #[test]
    fn ranges() {
        let l = parse_list("10.0.0.0/8, 192.0.2.7 2001:db8::/32,::ffff:172.16.0.0/108").unwrap();
        assert!(l[0].contains("10.200.1.1".parse().unwrap()));
        assert!(l[0].contains("::ffff:10.1.2.3".parse().unwrap()), "IPv4-mapped counts as IPv4");
        assert!(!l[0].contains("11.0.0.1".parse().unwrap()));
        assert!(l[1].contains("192.0.2.7".parse().unwrap()) && !l[1].contains("192.0.2.8".parse().unwrap()));
        assert!(l[2].contains("2001:db8:ffff::1".parse().unwrap()) && !l[2].contains("2001:db9::1".parse().unwrap()));
        assert!(l[3].contains("172.16.5.5".parse().unwrap()) && !l[3].contains("172.32.0.1".parse().unwrap()));
        assert_eq!(l[3].to_string(), "172.16.0.0/12");
        assert!(Cidr::parse("10.0.0.0/33").is_none() && Cidr::parse("nope").is_none());
        assert!(parse_list("10.0.0.0/8,bad").is_err());
        assert_eq!(parse_list(" ").unwrap(), vec![]);
        assert!(Cidr::parse("0.0.0.0/0").unwrap().contains("203.0.113.1".parse().unwrap()));
    }

    #[tokio::test]
    async fn headers_and_nothing_after_them() {
        let tls = b"\x16\x03\x01rest";
        let mut a = b"PROXY TCP4 203.0.113.5 192.0.2.1 40000 15637\r\n".to_vec();
        a.extend_from_slice(tls);
        let (got, rest) = read(&a).await;
        assert_eq!(got.unwrap(), Some("203.0.113.5:40000".parse().unwrap()));
        assert_eq!(rest, tls, "the ClientHello is left for TLS");

        let mut b = b"PROXY TCP6 2001:db8::5 2001:db8::1 40000 15637\r\n".to_vec();
        b.extend_from_slice(tls);
        assert_eq!(read(&b).await.0.unwrap(), Some("[2001:db8::5]:40000".parse().unwrap()));
        assert_eq!(read(b"PROXY UNKNOWN\r\n").await.0.unwrap(), None);

        let mut body4 = vec![203, 0, 113, 6, 192, 0, 2, 1];
        body4.extend_from_slice(&41000u16.to_be_bytes());
        body4.extend_from_slice(&15637u16.to_be_bytes());
        body4.extend_from_slice(&[0x04, 0x00, 0x01, 0xaa]); // a TLV, skipped
        let mut c = v2(1, 0x11, &body4);
        c.extend_from_slice(tls);
        let (got, rest) = read(&c).await;
        assert_eq!(got.unwrap(), Some("203.0.113.6:41000".parse().unwrap()));
        assert_eq!(rest, tls);

        let mut body6 = "2001:db8::6".parse::<Ipv6Addr>().unwrap().octets().to_vec();
        body6.extend_from_slice(&"2001:db8::1".parse::<Ipv6Addr>().unwrap().octets());
        body6.extend_from_slice(&42000u16.to_be_bytes());
        body6.extend_from_slice(&15637u16.to_be_bytes());
        assert_eq!(read(&v2(1, 0x21, &body6)).await.0.unwrap(), Some("[2001:db8::6]:42000".parse().unwrap()));
        assert_eq!(read(&v2(0, 0x00, &[])).await.0.unwrap(), None, "LOCAL: the proxy's own check");
    }

    #[tokio::test]
    async fn bad_headers_are_refused() {
        for bad in [
            &b"\x16\x03\x01\x02\x00 a ClientHello, no header"[..],
            b"PROXY TCP4 203.0.113.5 192.0.2.1 40000\r\n",
            b"PROXY TCP4 2001:db8::5 192.0.2.1 40000 15637\r\n",
            b"PROXY TCP5 203.0.113.5 192.0.2.1 40000 15637\r\n",
            b"PROXY TCP4 203.0.113.5 192.0.2.1 40000 15637 extra\r\n",
            b"PROXY TCP4 203.0.113.5 192.0.2.1 40000 15637\n",
            b"PROXY TCP4 203.0.113.5 192.0.2.1 70000 15637\r\n",
            b"PROXY",
        ] {
            assert!(read(bad).await.0.is_err(), "{:?}", String::from_utf8_lossy(bad));
        }
        let long = format!("PROXY TCP4 {}\r\n", "1".repeat(200));
        assert!(read(long.as_bytes()).await.0.is_err(), "v1 stops at 107 bytes");
        let mut too_long = V2_SIGNATURE.to_vec();
        too_long.extend_from_slice(&[0x21, 0x11]);
        too_long.extend_from_slice(&(V2_MAX as u16 + 1).to_be_bytes());
        assert!(read(&too_long).await.0.is_err());
        assert!(read(&v2(1, 0x11, &[1, 2, 3])).await.0.is_err(), "addresses cut short");
        let mut v3 = v2(1, 0x11, &[0; 12]);
        v3[12] = 0x31;
        assert!(read(&v3).await.0.is_err(), "version 3");
    }
}
