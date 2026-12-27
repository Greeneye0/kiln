use super::*;
use crate::library::TempDir;
use crate::net::Method;
use crate::net::fake::{FakeTransport, Reply};
use crate::task::NoProgress;

const GH: &str = "https://github.com/me/night-owl/releases/download/v1.2.0/night-owl.kiln";
const AGENT: &str = "kiln-test/0";

fn link(url: &str) -> String {
    format!("kiln://mod?url={}", encode(url))
}

fn sha(bytes: &[u8]) -> String {
    crate::hash::hex(sha2::Sha256::digest(bytes).as_slice())
}

/// A `.kiln` package in memory: `kiln.mod.json` and the entries given.
fn package(manifest: &str, entries: &[(&str, &[u8])]) -> Vec<u8> {
    let mut z = zip::ZipWriter::new(std::io::Cursor::new(Vec::new()));
    z.start_file("kiln.mod.json", zip::write::SimpleFileOptions::default()).unwrap();
    z.write_all(manifest.as_bytes()).unwrap();
    for (name, data) in entries {
        z.start_file(*name, zip::write::SimpleFileOptions::default()).unwrap();
        z.write_all(data).unwrap();
    }
    z.finish().unwrap().into_inner()
}

const NIGHT_OWL: &str = r#"{ "id": "night-owl", "name": "Night Owl", "version": "1.2.0", "apiVersion": "0.2",
    "entryAssembly": "NightOwl.dll", "side": "client", "authors": ["Moth"], "description": "Lanterns that follow you.",
    "dependencies": { "lantern-core": "^1.0.0", "glow": { "version": "*", "optional": true } } }"#;

fn night_owl() -> Vec<u8> {
    package(NIGHT_OWL, &[("NightOwl.dll", &b"MZ night owl"[..])])
}

struct Data(TempDir, DataDirs);

fn data(tag: &str) -> Data {
    let t = TempDir::new(&std::env::temp_dir(), &format!("kiln-install-link-{tag}")).unwrap();
    let dirs = DataDirs::at(t.path().join("data"));
    std::fs::create_dir_all(&dirs.root).unwrap();
    Data(t, dirs)
}

/// What is left in the staging folder.
fn staged(d: &Data) -> Vec<String> {
    let mut v: Vec<String> = std::fs::read_dir(staging_root(&d.1)).into_iter().flatten().flatten()
        .map(|e| e.file_name().to_string_lossy().into_owned()).collect();
    v.sort();
    v
}

fn listed(allow: &[&str]) -> Sites {
    Sites { hosts: SiteMode::Listed, allow: allow.iter().map(|s| s.to_string()).collect() }
}

// ------------------------------------------------------------------------------------------------- the link

#[test]
fn a_mod_link_reads_its_address_and_its_checksum() {
    let l = parse(&link(GH)).unwrap();
    assert_eq!((l.host(), l.url.wire().as_str(), l.sha256.as_deref()), ("github.com", GH, None));
    // the scheme and the word mod in any case; the address written plainly or encoded; the keys in any order
    let pin = "A".repeat(64);
    for text in [format!("KILN://MOD?url={}&sha256={pin}", encode(GH)), format!("kiln://mod?sha256={pin}&url={GH}")] {
        let l = parse(&text).unwrap();
        assert_eq!(l.url.wire(), GH);
        assert_eq!(l.sha256.as_deref(), Some("a".repeat(64).as_str()), "kept in lower case");
    }
    // the canonical form reads back the same
    let l = parse(&format!("kiln://mod?url={GH}&sha256={pin}")).unwrap();
    assert_eq!(l.to_link(), format!("kiln://mod?url={}&sha256={}", encode(GH), "a".repeat(64)));
    assert_eq!(parse(&l.to_link()).unwrap(), l);
    // a query (a signed address) goes along on the wire, never into what is shown; `+` is a plus, not a space
    let signed = "https://files.example.org/mods/m+1.kiln?token=SECRET&x=1";
    let l = parse(&link(signed)).unwrap();
    assert_eq!(l.url.wire(), signed);
    assert_eq!(l.url.redacted(), "https://files.example.org/mods/m+1.kiln");
    assert!(accepted(&link(GH)));
}

#[test]
fn every_other_form_is_refused() {
    let good = link(GH);
    let pin = "a".repeat(64);
    let long = format!("https://github.com/{}.kiln", "a".repeat(MAX_LINK_BYTES));
    let bad: Vec<String> = vec![
        // not a mod link
        "".into(), "kiln://mod".into(), "kiln://mod?".into(), "kiln://mod/?url=x".into(), "kiln://mods?url=x".into(),
        "kiln://crucible/H7QK3MZP".into(), "nxm://enshrouded/mods/1/files/2".into(), GH.into(), format!("kiln:mod?url={GH}"),
        "kiln://mod/../crucible/H7QK3MZP".into(), "kiln://datapack/v1/abc".into(),
        // other schemes, local and private places, credentials, ports
        link("http://github.com/a.kiln"), link("file:///etc/passwd"), link("ftp://example.org/a.kiln"), link("javascript:alert(1)"),
        link("https://127.0.0.1/a.kiln"), link("https://[::1]/a.kiln"), link("https://localhost/a.kiln"), link("https://nas.local/a.kiln"),
        link("https://0x7f.0.0.1/a.kiln"), link("https://intranet/a.kiln"), link("https://user:pass@github.com/a.kiln"),
        link("https://github.com@evil.example/a.kiln"), link("https://github.com:8443/a.kiln"), link("https://github.com/a.kiln#x"),
        link("https://github.com/a\\b.kiln"), link("C:\\Users\\me\\mod.kiln"), link("/home/me/mod.kiln"), link("../../mod.kiln"),
        // structure: empty, twice, unknown keys, bad checksums
        format!("{good}&url={}", encode(GH)), format!("{good}&"), format!("{good}&sha256="), format!("{good}&sha256={}", "a".repeat(63)),
        format!("{good}&sha256={}", "g".repeat(64)), format!("{good}&sha256={pin}&sha256={pin}"), format!("{good}&name=Night%20Owl"),
        format!("{good}&url"), "kiln://mod?url=".into(), "kiln://mod?sha256=".to_string() + &pin,
        // encoding: broken, twice encoded, control and non-ASCII characters after decoding
        "kiln://mod?url=https%3A%2F%2Fgithub.com%2Fa%ZZ.kiln".into(), "kiln://mod?url=https%3A%2F%2Fgithub.com%2Fa%2".into(),
        format!("kiln://mod?url={}", encode(&encode(GH))), "kiln://mod?url=https%3A%2F%2Fgithub.com%2F%00.kiln".into(),
        "kiln://mod?url=https%3A%2F%2Fgithub.com%2F%C3%A9.kiln".into(), "kiln://mod?url=https%3A%2F%2Fgithub.com%2F%20.kiln".into(),
        // appended arguments and characters that could leave a quoted command line
        format!("{good} --selftest"), format!("{good}\" --selftest \""), format!("{good}\n"), format!("{good}\t"), format!("{good}#x"),
        format!("{good}|calc"), format!("{good}^"), format!("{good}`id`"), format!("{good}<x>"), format!("kiln://mod?url={GH}\\..\\x"),
        format!("{good}%"), format!("{good}{}", '\u{e9}'),
        // over-long
        link(&long), format!("{good}&sha256={pin}{}", "&".repeat(MAX_LINK_BYTES)),
    ];
    for b in &bad {
        assert!(parse(b).is_err(), "accepted: {b}");
        assert!(!accepted(b));
    }
    // exactly at the bound is still a link; one byte more is not
    let pad = MAX_LINK_BYTES - link("https://github.com/.kiln").len();
    let at = link(&format!("https://github.com/{}.kiln", "a".repeat(pad)));
    assert_eq!(at.len(), MAX_LINK_BYTES);
    assert!(accepted(&at));
    assert!(!accepted(&link(&format!("https://github.com/{}.kiln", "a".repeat(pad + 1)))));
    // a refusal says what is wrong, never echoes the address
    let e = parse(&link("http://github.com/secret-token.kiln")).unwrap_err();
    assert!(e.message.contains("https") && !e.message.contains("secret-token"), "{}", e.message);
}

#[test]
fn the_bridge_address_carries_the_same_links() {
    let pin = "b".repeat(64);
    assert_eq!(from_bridge(&format!("https://kiln.nexus/install?mod={}", encode(GH))), Some(link(GH)));
    assert_eq!(from_bridge(&format!("https://kiln.nexus/install/?mod={GH}&sha256={pin}")), Some(format!("{}&sha256={pin}", link(GH))));
    assert_eq!(from_bridge(&format!("  HTTPS://WWW.KILN.NEXUS/install/index.html?sha256={pin}&mod={} ", encode(GH))), Some(format!("{}&sha256={pin}", link(GH))));
    assert_eq!(from_bridge("https://kiln.nexus/install?pack=H7QK-3MZP").as_deref(), Some("kiln://crucible/H7QK3MZP"));
    assert_eq!(from_bridge("https://kiln.nexus/install?pack=ashen-frontier").as_deref(), Some("kiln://crucible/pack/ashen-frontier"));
    // a code in a link is what the site writes, in capitals; anything with a small letter is a pack name, so a name of
    // 8 code symbols (ember-run, dark-mage) is never read as the code EMBE-RRUN
    for (pack, want) in [
        ("ember-run", "kiln://crucible/pack/ember-run"), ("dark-mage", "kiln://crucible/pack/dark-mage"),
        ("emberrun", "kiln://crucible/pack/emberrun"), ("h7qk3mzp", "kiln://crucible/pack/h7qk3mzp"),
        ("h7qk-3mzp", "kiln://crucible/pack/h7qk-3mzp"), ("EMBE-RRUN", "kiln://crucible/EMBERRUN"), ("EMBERRUN", "kiln://crucible/EMBERRUN"),
        ("H7QK3MZP", "kiln://crucible/H7QK3MZP"), ("2345-6789", "kiln://crucible/23456789"),
    ] {
        assert_eq!(from_bridge(&format!("{BRIDGE}?pack={pack}")).as_deref(), Some(want), "{pack}");
    }
    // mixed case, spaces and other separators: neither a code as the site writes it nor a pack name (the lenient
    // reading is the code box's, crucible::parse_code, where a person types)
    for pack in ["Ember-Run", "EMBER-RUN", "eMBERRUN", "h7qk-3MZP", "EMBE RRUN", "EMBE%20RRUN", "embe rrun", "EMBE+RRUN", "EMBE_RRUN",
        "EMBE--RRUN", "-EMBERRUN", "EMBERRUN-", "----H7QK3MZP", "H7QK-3MZ0"] {
        assert_eq!(from_bridge(&format!("{BRIDGE}?pack={pack}")), None, "{pack}");
    }
    let l = parse(&format!("{}&sha256={pin}", link(GH))).unwrap();
    assert_eq!(l.to_bridge(), format!("{BRIDGE}?mod={}&sha256={pin}", encode(GH)));
    assert!(l.to_bridge().starts_with("https://kiln.nexus/install/?mod=https%3A%2F%2Fgithub.com%2F"), "{}", l.to_bridge());
    assert_eq!(from_bridge(&l.to_bridge()), Some(l.to_link()));
    for bad in [
        format!("https://evil.example/install?mod={}", encode(GH)), format!("http://kiln.nexus/install?mod={}", encode(GH)),
        format!("https://kiln.nexus/install/x?mod={}", encode(GH)), format!("https://kiln.nexus/?mod={}", encode(GH)),
        format!("https://kiln.nexus.evil.example/install?mod={}", encode(GH)), format!("https://kiln.nexus:444/install?mod={}", encode(GH)),
        format!("https://kiln.nexus/install?mod={}&pack=H7QK3MZP", encode(GH)), "https://kiln.nexus/install?pack=H7QK3MZP&mod=x".into(),
        format!("https://kiln.nexus/install?pack=H7QK3MZP&sha256={pin}"), "https://kiln.nexus/install?pack=../../x".into(),
        "https://kiln.nexus/install?pack=Ashen%20Frontier".into(), "https://kiln.nexus/install?pack=".into(), "https://kiln.nexus/install".into(),
        format!("https://kiln.nexus/install?mod={}", encode("http://github.com/a.kiln")), format!("https://kiln.nexus/install?mod={}#x", encode(GH)),
        format!("https://kiln.nexus/install?url={}", encode(GH)), format!("https://kiln.nexus/install?mod={} --selftest", encode(GH)),
        format!("https://kiln.nexus/install?mod={}", encode(&format!("https://github.com/{}.kiln", "a".repeat(MAX_LINK_BYTES)))),
    ] {
        assert_eq!(from_bridge(&bad), None, "{bad}");
    }
}

// ------------------------------------------------------------------------------------------------- sites

#[test]
fn sites_are_any_host_or_only_the_listed_ones() {
    let any = Sites::default();
    assert!(any.allows("files.example.org", &[]) && any.allows("github.com", &[]));
    let l = listed(&["Mods.Example.org"]);
    assert!(l.allows("github.com", &[]) && l.allows("codeberg.org", &[]) && l.allows("mods.example.org", &[]));
    assert!(!l.allows("files.example.org", &[]) && !l.allows("evil-github.com", &[]) && !l.allows("github.com.evil.example", &[]));
    // GitHub's file hosts only after a hop from github.com
    assert!(!l.allows("release-assets.githubusercontent.com", &[]));
    assert!(!l.allows("release-assets.githubusercontent.com", &["codeberg.org".to_string()]));
    assert!(l.allows("release-assets.githubusercontent.com", &["github.com".to_string()]));
    assert!(site_known("objects.githubusercontent.com", &["github.com".to_string(), "github.com".to_string()]));
    assert!(!site_known("files.example.org", &[]));
}

#[test]
fn the_sites_file_is_read_and_a_broken_one_is_an_error() {
    let d = data("sites");
    assert_eq!(Sites::read(&d.1).unwrap(), Sites::default());
    std::fs::write(d.1.root.join(SITES_FILE), r#"{"hosts": "listed", "allow": ["mods.example.org"]}"#).unwrap();
    assert_eq!(Sites::read(&d.1).unwrap(), listed(&["mods.example.org"]));
    for broken in ["{", r#"{"hosts": "some"}"#, r#"{"hosts": "listed", "alow": []}"#, "[]"] {
        std::fs::write(d.1.root.join(SITES_FILE), broken).unwrap();
        assert!(Sites::read(&d.1).is_err(), "{broken}");
    }
}

#[test]
fn a_sites_file_says_its_mode_and_lists_host_names() {
    let d = data("sites-strict");
    let read = |text: &str| {
        std::fs::write(d.1.root.join(SITES_FILE), text).unwrap();
        Sites::read(&d.1)
    };
    assert_eq!(read(r#"{"hosts": "any"}"#).unwrap(), Sites::default());
    assert_eq!(read(r#"{"hosts": "listed"}"#).unwrap(), listed(&[]));
    assert_eq!(read(r#"{"hosts": "listed", "allow": ["Mods.Example.org", " cdn.example.net "]}"#).unwrap(), listed(&["Mods.Example.org", " cdn.example.net "]));
    // read as "any", each of these would let every site through where the player meant a list, or list nothing
    for broken in [
        "{}", r#"{"allow": ["mods.example.org"]}"#, r#"{"hosts": "any", "allow": ["mods.example.org"]}"#,
        r#"{"hosts": "listed", "allow": ["https://mods.example.org"]}"#, r#"{"hosts": "listed", "allow": ["*"]}"#,
        r#"{"hosts": "listed", "allow": ["*.example.org"]}"#, r#"{"hosts": "listed", "allow": ["mods.example.org/x"]}"#,
        r#"{"hosts": "listed", "allow": ["10.0.0.1"]}"#, r#"{"hosts": "listed", "allow": [""]}"#, r#"{"hosts": "listed", "allow": ["nas.local"]}"#,
        r#"{"hosts": "listed", "allow": ["mods.example.org."]}"#, r#"{"hosts": null}"#,
    ] {
        let e = read(broken).unwrap_err();
        assert!(e.message.contains(SITES_FILE), "{broken}: {}", e.message);
    }
}

// ------------------------------------------------------------------------------------------------- the download

/// The repository got another owner: GitHub sends the link to the new address first. That is all of the three redirects.
#[test]
fn a_latest_link_of_a_repository_that_moved_still_works() {
    let d = data("github-moved");
    let latest = "https://github.com/before/night-owl/releases/latest/download/night-owl.kiln";
    let asset = "https://release-assets.githubusercontent.com/github-production-release-asset/1/abc";
    let t = FakeTransport::new();
    t.reply(Method::Get, latest, Reply::redirect(301, "https://github.com/me/night-owl/releases/latest/download/night-owl.kiln"));
    t.reply(Method::Get, "https://github.com/me/night-owl/releases/latest/download/night-owl.kiln", Reply::redirect(302, GH));
    t.reply(Method::Get, GH, Reply::redirect(302, asset));
    t.reply(Method::Get, asset, Reply::bytes(200, &night_owl()));
    let f = fetch(&d.1, &parse(&link(latest)).unwrap(), &Sites::default(), &t, AGENT, &mut NoProgress).unwrap();
    assert_eq!((f.package.id.as_str(), f.hops.len()), ("night-owl", 4));
    assert!(t.unused().is_empty() && t.unexpected().is_empty());
}

#[test]
fn a_github_latest_link_follows_its_two_redirects_and_stages_the_package() {
    for sites in [Sites::default(), listed(&[])] {
        let d = data("github");
        let pkg = night_owl();
        let latest = "https://github.com/me/night-owl/releases/latest/download/night-owl.kiln";
        let asset = "https://release-assets.githubusercontent.com/github-production-release-asset/1/abc?sig=SECRET&exp=1";
        let t = FakeTransport::new();
        t.reply(Method::Get, latest, Reply::redirect(302, GH));
        t.reply(Method::Get, GH, Reply::redirect(302, asset));
        t.reply(Method::Get, asset, Reply::bytes(200, &pkg));
        let f = fetch(&d.1, &parse(&link(latest)).unwrap(), &sites, &t, AGENT, &mut NoProgress).unwrap();
        assert_eq!((f.package.id.as_str(), f.package.name.as_str(), f.package.version.as_str()), ("night-owl", "Night Owl", "1.2.0"));
        assert_eq!((f.package.authors.clone(), f.package.code, f.package.side), (vec!["Moth".to_string()], true, Side::Client));
        assert_eq!(f.package.requires, ["lantern-core"], "an optional dependency is not required");
        assert_eq!(f.hops, ["github.com", "github.com", "release-assets.githubusercontent.com"]);
        assert_eq!((f.link_host.as_str(), f.file_host.as_str()), ("github.com", "release-assets.githubusercontent.com"));
        assert!(f.link_site_known && f.file_site_known && !f.pinned);
        assert_eq!((f.size, f.sha256.clone()), (pkg.len() as u64, sha(&pkg)));
        assert_eq!(f.address, latest);
        assert_eq!(f.link, link(latest));
        // the reviewed file is what the install gets
        let path = ready(&d.1, &f.id, &f.sha256).unwrap();
        assert_eq!(path.file_name().unwrap(), "mod.kiln");
        assert_eq!(std::fs::read(&path).unwrap(), pkg);
        assert_eq!(std::fs::read_dir(path.parent().unwrap()).unwrap().count(), 1, "only the package stays");
        // every hop: no credential, no cookie, the file's own bytes, Kiln's agent and nothing about the player
        for r in t.sent() {
            assert!(r.headers.iter().all(|(k, _)| !crate::net::policy::is_credential_header(k) && !k.eq_ignore_ascii_case("referer")), "{r:?}");
            assert_eq!((r.header("user-agent"), r.header("accept-encoding")), (Some(AGENT), Some("identity")));
        }
        assert!(t.unused().is_empty() && t.unexpected().is_empty());
        discard(&d.1, &f.id).unwrap();
        assert!(staged(&d).is_empty());
        assert_eq!(ready(&d.1, &f.id, &f.sha256).unwrap_err().code, ErrorCode::NotFound);
        discard(&d.1, &f.id).unwrap();
    }
}

#[test]
fn a_redirect_is_checked_hop_by_hop() {
    let pkg = night_owl();
    let start = "https://mods.example.org/get/night-owl";
    let run = |sites: &Sites, script: &dyn Fn(&FakeTransport)| {
        let d = data("hops");
        let t = FakeTransport::new();
        script(&t);
        let r = fetch(&d.1, &parse(&link(start)).unwrap(), sites, &t, AGENT, &mut NoProgress);
        assert!(staged(&d).is_empty() || r.is_ok(), "a failed download left files");
        (r, t)
    };
    // a path on the same host, then another host: any mode follows and names the host that sent the file
    let (r, _) = run(&Sites::default(), &|t| {
        t.reply(Method::Get, start, Reply::redirect(302, "/files/night-owl.kiln"));
        t.reply(Method::Get, "https://mods.example.org/files/night-owl.kiln", Reply::redirect(307, "https://cdn.example.net/n.kiln"));
        t.reply(Method::Get, "https://cdn.example.net/n.kiln", Reply::bytes(200, &pkg));
    });
    let f = r.unwrap();
    assert_eq!(f.hops, ["mods.example.org", "mods.example.org", "cdn.example.net"]);
    assert!(!f.link_site_known && !f.file_site_known);
    // refused targets: http, protocol-relative, relative without a slash, an IP, user info, a private address after DNS
    for (to, private) in [("http://cdn.example.net/n.kiln", false), ("//cdn.example.net/n.kiln", false), ("n.kiln", false),
        ("https://10.0.0.5/n.kiln", false), ("https://me@cdn.example.net/n.kiln", false), ("", false), ("https://nas.example.net/n.kiln", true)] {
        let (r, t) = run(&Sites::default(), &|t| {
            t.reply(Method::Get, start, Reply::redirect(302, to));
            if private {
                t.resolve("nas.example.net", &["192.168.1.20"]);
                t.reply(Method::Get, to, Reply::bytes(200, &pkg));
            }
        });
        assert_eq!(r.unwrap_err().code, ErrorCode::Refused, "{to}");
        assert!(t.sent().iter().all(|x| x.host == "mods.example.org"), "{to}: another host was asked");
    }
    // more than three redirects
    let (r, _) = run(&Sites::default(), &|t| {
        for i in 0..4 {
            let from = if i == 0 { start.to_string() } else { format!("https://mods.example.org/{i}") };
            t.reply(Method::Get, &from, Reply::redirect(302, &format!("https://mods.example.org/{}", i + 1)));
        }
    });
    let e = r.unwrap_err();
    assert!(e.code == ErrorCode::Refused && e.message.contains("redirects"), "{}", e.message);
    // listed: the link's own host must be allowed before anything is asked; each hop too
    let (r, t) = run(&listed(&[]), &|_| {});
    assert_eq!(r.unwrap_err().code, ErrorCode::Refused);
    assert!(t.requests().is_empty(), "a host off the list was asked");
    let (r, t) = run(&listed(&["mods.example.org"]), &|t| {
        t.reply(Method::Get, start, Reply::redirect(302, "https://release-assets.githubusercontent.com/x"));
    });
    assert!(r.unwrap_err().message.contains("release-assets.githubusercontent.com"));
    assert_eq!(t.sent().len(), 1);
    let (r, _) = run(&listed(&["mods.example.org", "cdn.example.net"]), &|t| {
        t.reply(Method::Get, start, Reply::redirect(302, "https://cdn.example.net/n.kiln"));
        t.reply(Method::Get, "https://cdn.example.net/n.kiln", Reply::bytes(200, &pkg));
    });
    assert_eq!(r.unwrap().file_host, "cdn.example.net");
}

#[test]
fn a_file_that_is_not_the_linked_package_installs_nothing() {
    let pkg = night_owl();
    let run = |url: &str, sha256: Option<&str>, reply: Reply| {
        let d = data("bad-file");
        let t = FakeTransport::new();
        t.reply(Method::Get, url, reply);
        let l = format!("{}{}", link(url), sha256.map(|s| format!("&sha256={s}")).unwrap_or_default());
        let r = fetch(&d.1, &parse(&l).unwrap(), &Sites::default(), &t, AGENT, &mut NoProgress);
        if r.is_err() {
            assert!(staged(&d).is_empty(), "a refused download left files");
        }
        r
    };
    // the checksum the link names
    let f = run(GH, Some(sha(&pkg).to_uppercase().as_str()), Reply::bytes(200, &pkg)).unwrap();
    assert!(f.pinned);
    assert_eq!(run(GH, Some("0".repeat(64).as_str()), Reply::bytes(200, &pkg)).unwrap_err().code, ErrorCode::HashMismatch);
    // a web page, an empty answer, a missing file, a server error
    let e = run(GH, None, Reply::bytes(200, b"<!doctype html><title>night-owl</title>")).unwrap_err();
    assert!(e.message.contains("not a Kiln mod package"), "{}", e.message);
    assert!(run(GH, None, Reply::bytes(200, b"")).is_err());
    assert_eq!(run(GH, None, Reply::status(404)).unwrap_err().code, ErrorCode::NotFound);
    assert!(run(GH, None, Reply::status(500)).is_err());
    assert!(run(GH, None, Reply::Lost).is_err());
    // a zip that is no Kiln mod, or that would write outside its folder
    assert!(run(GH, None, Reply::bytes(200, &package("{}", &[]))).is_err());
    assert!(run(GH, None, Reply::bytes(200, &package(NIGHT_OWL, &[("../../evil.dll", &b"MZ"[..])]))).is_err());
    assert!(run(GH, None, Reply::bytes(200, &package(NIGHT_OWL, &[("NightOwl.dll", &b"1"[..]), ("nightowl.DLL", &b"2"[..])]))).is_err());
    // a path with dots in the address never reaches the disk: the file is always <staging>/<id>/mod.kiln
    let dotted = "https://github.com/me/x/../../../../etc/night-owl.kiln";
    let f = run(dotted, None, Reply::bytes(200, &pkg)).unwrap();
    assert!(f.id.len() == 16 && f.package.id == "night-owl");
    // a data-only package has no code
    let data_only = package(r#"{ "id": "owl-data", "name": "Owl Data", "version": "1.0.0", "apiVersion": "0.2" }"#, &[("content/changes.json", &b"{}"[..])]);
    assert!(!run(GH, None, Reply::bytes(200, &data_only)).unwrap().package.code);
}

#[test]
fn space_check_does_not_guess_the_size_of_a_link_download() {
    let d = data("unknown-size");
    let t = FakeTransport::new();
    t.reply(Method::Get, GH, Reply::bytes(200, &night_owl()));
    let f = crate::fetch::with_free_space_for_tests(Some(crate::data_folder::needed_bytes(night_owl().len() as u64, 1, 4096)), || {
        fetch(&d.1, &parse(&link(GH)).unwrap(), &Sites::default(), &t, AGENT, &mut NoProgress)
    }).unwrap();
    assert_eq!(f.package.id, "night-owl");
}

#[test]
fn a_canceled_download_stops_and_keeps_nothing() {
    struct Cancel;
    impl Progress for Cancel {
        fn report(&mut self, _: Option<f32>, _: &str) {}
        fn canceled(&self) -> bool {
            true
        }
    }
    let d = data("cancel");
    let t = FakeTransport::new();
    t.reply(Method::Get, GH, Reply::bytes(200, &night_owl()));
    let e = fetch(&d.1, &parse(&link(GH)).unwrap(), &Sites::default(), &t, AGENT, &mut Cancel).unwrap_err();
    assert_eq!(e.code, ErrorCode::Canceled);
    assert!(staged(&d).is_empty());
}

#[test]
fn the_install_takes_only_the_reviewed_bytes() {
    let d = data("ready");
    let t = FakeTransport::new();
    t.reply(Method::Get, GH, Reply::bytes(200, &night_owl()));
    let f = fetch(&d.1, &parse(&link(GH)).unwrap(), &Sites::default(), &t, AGENT, &mut NoProgress).unwrap();
    assert_eq!(ready(&d.1, &f.id, &"0".repeat(64)).unwrap_err().code, ErrorCode::HashMismatch);
    let path = ready(&d.1, &f.id, &f.sha256.to_uppercase()).unwrap();
    std::fs::write(&path, b"changed").unwrap();
    assert_eq!(ready(&d.1, &f.id, &f.sha256).unwrap_err().code, ErrorCode::HashMismatch);
    for bad in ["../../x", "", "0123456789ABCDEF", "0123456789abcdeg", "0123456789abcdef0", "..", "a/b"] {
        assert!(ready(&d.1, bad, &f.sha256).is_err(), "{bad}");
        assert!(discard(&d.1, bad).is_err(), "{bad}");
    }
    discard(&d.1, &f.id).unwrap();
    assert!(staged(&d).is_empty());
}

#[cfg(unix)]
#[test]
fn downloads_left_for_a_day_go_at_the_next_fetch() {
    let d = data("sweep");
    let old = staging_root(&d.1).join("00000000000000aa");
    std::fs::create_dir_all(&old).unwrap();
    std::fs::write(old.join(STAGED_NAME), b"x").unwrap();
    std::fs::File::open(&old).unwrap().set_modified(std::time::SystemTime::now() - std::time::Duration::from_secs(2 * 86_400)).unwrap();
    let fresh = staging_root(&d.1).join("00000000000000bb");
    std::fs::create_dir_all(&fresh).unwrap();
    let t = FakeTransport::new();
    t.reply(Method::Get, GH, Reply::bytes(200, &night_owl()));
    let f = fetch(&d.1, &parse(&link(GH)).unwrap(), &Sites::default(), &t, AGENT, &mut NoProgress).unwrap();
    let mut want = vec!["00000000000000bb".to_string(), f.id.clone()];
    want.sort();
    assert_eq!(staged(&d), want);
}

#[cfg(unix)]
#[test]
fn a_linked_staging_folder_is_refused() {
    let d = data("symlink");
    let outside = d.0.path().join("outside");
    std::fs::create_dir_all(&outside).unwrap();
    std::fs::create_dir_all(d.1.root.join("state")).unwrap();
    std::os::unix::fs::symlink(&outside, staging_root(&d.1)).unwrap();
    let t = FakeTransport::new();
    t.reply(Method::Get, GH, Reply::bytes(200, &night_owl()));
    assert!(fetch(&d.1, &parse(&link(GH)).unwrap(), &Sites::default(), &t, AGENT, &mut NoProgress).is_err());
    assert_eq!(std::fs::read_dir(&outside).unwrap().count(), 0);
    assert!(t.requests().is_empty(), "nothing is asked before the folder is checked");
}

// ------------------------------------------------------------------------------------------------- review fixes

fn fetch_one(d: &Data, url: &str, bytes: &[u8]) -> Result<Fetched> {
    let t = FakeTransport::new();
    t.reply(Method::Get, url, Reply::bytes(200, bytes));
    fetch(&d.1, &parse(&link(url)).unwrap(), &Sites::default(), &t, AGENT, &mut NoProgress)
}

#[test]
fn the_review_shows_the_manifest_without_hidden_or_reordering_characters() {
    let d = data("shown");
    let authors: Vec<String> = (0..20).map(|i| format!("\"Author {i}\"")).collect();
    let manifest = format!(r#"{{ "id": "night-owl", "name": "Night Owl\u202e lwO yreV\u200b", "version": "1.2.0", "apiVersion": "0.2",
        "entryAssembly": "NightOwl.dll", "authors": ["Mo\u2066th\u2069", {}], "description": "Line one\nline\u0007 two\u00ad" }}"#, authors.join(", "));
    let f = fetch_one(&d, GH, &package(&manifest, &[("NightOwl.dll", &b"MZ"[..])])).unwrap();
    let m = &f.package;
    assert!(m.hidden_characters);
    assert_eq!(m.name, "Night Owl lwO yreV");
    assert_eq!(m.description, "Line one line two");
    assert_eq!(m.authors.len(), 13, "12 names and a count");
    assert_eq!((m.authors[0].as_str(), m.authors[12].as_str()), ("Moth", "and 9 more"));
    // plain text says nothing; a long name is cut where it shows; a name of nothing but hidden characters shows the id
    let plain = fetch_one(&d, GH, &night_owl()).unwrap();
    assert!(!plain.package.hidden_characters);
    let long = format!(r#"{{ "id": "night-owl", "name": "{}", "version": "1.2.0", "apiVersion": "0.2" }}"#, "N".repeat(500));
    let f = fetch_one(&d, GH, &package(&long, &[])).unwrap();
    assert_eq!(f.package.name.chars().count(), 121);
    assert!(f.package.name.ends_with('…') && !f.package.hidden_characters);
    let blank = r#"{ "id": "night-owl", "name": "\u200b\u202e\u2066", "version": "1.2.0", "apiVersion": "0.2" }"#;
    let f = fetch_one(&d, GH, &package(blank, &[])).unwrap();
    assert_eq!((f.package.name.as_str(), f.package.hidden_characters), ("night-owl", true));
}

#[test]
fn the_review_names_a_library_mod_with_the_same_id() {
    let d = data("library");
    assert_eq!(fetch_one(&d, GH, &night_owl()).unwrap().library, None);
    let old = package(&NIGHT_OWL.replace("1.2.0", "1.1.0").replace("Night Owl", "Night Owl Classic"), &[("NightOwl.dll", &b"MZ old"[..])]);
    let file = d.0.path().join("old.kiln");
    std::fs::write(&file, &old).unwrap();
    crate::library::import(&d.1, &[file], &mut NoProgress).unwrap();
    // a package that calls itself something else but carries the same id takes that mod's place: the review says so
    let other = package(&NIGHT_OWL.replace("Night Owl", "Cool Lanterns").replace("1.2.0", "9.0.0"), &[("NightOwl.dll", &b"MZ new"[..])]);
    let f = fetch_one(&d, GH, &other).unwrap();
    assert_eq!(f.package.name, "Cool Lanterns");
    assert_eq!(f.library, Some(LibraryMatch { name: "Night Owl Classic".into(), versions: vec!["1.1.0".into()] }));
    let v = serde_json::to_value(&f).unwrap();
    assert_eq!(v["library"]["versions"][0], "1.1.0");
    assert_eq!(v["mod"]["hiddenCharacters"], false);
    // another id: nothing to replace
    let elsewhere = package(&NIGHT_OWL.replace("\"night-owl\"", "\"day-owl\""), &[("NightOwl.dll", &b"MZ"[..])]);
    assert_eq!(fetch_one(&d, GH, &elsewhere).unwrap().library, None);
}

#[test]
fn every_host_that_chose_the_download_is_named() {
    let pkg = night_owl();
    let d = data("unknown-hops");
    // a known site that redirects to one Kiln does not know, which hands on to GitHub's file host
    let start = "https://gitlab.com/me/night-owl/-/releases/permalink/latest/downloads/night-owl.kiln";
    let asset = "https://release-assets.githubusercontent.com/x/night-owl.kiln";
    let t = FakeTransport::new();
    t.reply(Method::Get, start, Reply::redirect(302, "https://files.evil.example/n"));
    t.reply(Method::Get, "https://files.evil.example/n", Reply::redirect(302, GH));
    t.reply(Method::Get, GH, Reply::redirect(302, asset));
    t.reply(Method::Get, asset, Reply::bytes(200, &pkg));
    let f = fetch(&d.1, &parse(&link(start)).unwrap(), &Sites::default(), &t, AGENT, &mut NoProgress).unwrap();
    assert_eq!(f.hops, ["gitlab.com", "files.evil.example", "github.com", "release-assets.githubusercontent.com"]);
    assert!(f.link_site_known && f.file_site_known, "both ends are known sites");
    assert_eq!(f.unknown_hosts, ["files.evil.example"], "the host in the middle chose the file");
    // GitHub's file host straight from an unknown site is not a known one
    let t = FakeTransport::new();
    t.reply(Method::Get, "https://files.evil.example/m", Reply::redirect(302, asset));
    t.reply(Method::Get, asset, Reply::bytes(200, &pkg));
    let f = fetch(&d.1, &parse(&link("https://files.evil.example/m")).unwrap(), &Sites::default(), &t, AGENT, &mut NoProgress).unwrap();
    assert_eq!(f.unknown_hosts, ["files.evil.example", "release-assets.githubusercontent.com"]);
    assert!(!f.file_site_known);
    // no redirect, a known site: nothing unknown
    assert!(fetch_one(&d, GH, &pkg).unwrap().unknown_hosts.is_empty());
}

#[test]
fn the_package_check_can_be_canceled_while_it_inflates() {
    // a small file that inflates to 32 MiB: the check asks between entries and every 4 MiB inside one
    let mut z = zip::ZipWriter::new(std::io::Cursor::new(Vec::new()));
    let deflated = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated);
    z.start_file("kiln.mod.json", deflated).unwrap();
    z.write_all(r#"{ "id": "bomb", "version": "1.0.0", "apiVersion": "0.2" }"#.as_bytes()).unwrap();
    z.start_file("content/zeros.bin", deflated).unwrap();
    let mb = vec![0u8; 1 << 20];
    for _ in 0..32 {
        z.write_all(&mb).unwrap();
    }
    let bytes = z.finish().unwrap().into_inner();
    assert!(bytes.len() < 1 << 20, "the file is small");
    let d = data("inflate");
    let path = d.0.path().join("bomb.kiln");
    std::fs::write(&path, &bytes).unwrap();
    let asked = std::cell::Cell::new(0);
    let stop = || { asked.set(asked.get() + 1); asked.get() >= 3 };
    let e = crate::mod_package::manifest_until(&path, &stop).unwrap_err();
    assert_eq!((e.code, asked.get()), (ErrorCode::Canceled, 3), "stopped 4 MiB into the large entry");
    assert_eq!(crate::mod_package::manifest_until(&path, &|| false).unwrap().id, "bomb");
    assert_eq!(crate::mod_package::manifest(&path).unwrap().id, "bomb");
    // through a link: Cancel during the check removes the download and says canceled, not "not a package"
    struct CancelAtCheck(bool);
    impl Progress for CancelAtCheck {
        fn report(&mut self, _: Option<f32>, message: &str) {
            self.0 |= message.starts_with("Checking");
        }
        fn canceled(&self) -> bool {
            self.0
        }
    }
    let t = FakeTransport::new();
    t.reply(Method::Get, GH, Reply::bytes(200, &bytes));
    let e = fetch(&d.1, &parse(&link(GH)).unwrap(), &Sites::default(), &t, AGENT, &mut CancelAtCheck(false)).unwrap_err();
    assert_eq!(e.code, ErrorCode::Canceled, "{}", e.message);
    assert!(staged(&d).is_empty());
}

#[test]
fn the_launcher_start_clears_every_staged_download() {
    let d = data("clear");
    clear_staging(&d.1).unwrap();
    let f = fetch_one(&d, GH, &night_owl()).unwrap();
    std::fs::create_dir_all(staging_root(&d.1).join("00000000000000aa")).unwrap();
    std::fs::write(staging_root(&d.1).join("00000000000000aa").join("download.part"), b"half").unwrap();
    assert_eq!(staged(&d).len(), 2);
    clear_staging(&d.1).unwrap();
    assert!(staged(&d).is_empty());
    assert_eq!(ready(&d.1, &f.id, &f.sha256).unwrap_err().code, ErrorCode::NotFound);
    #[cfg(unix)]
    {
        let outside = d.0.path().join("outside");
        std::fs::create_dir_all(outside.join("keep")).unwrap();
        let _ = std::fs::remove_dir_all(staging_root(&d.1));
        std::os::unix::fs::symlink(&outside, staging_root(&d.1)).unwrap();
        assert!(clear_staging(&d.1).is_err());
        assert!(outside.join("keep").is_dir(), "a linked staging folder is not followed");
    }
}

// ------------------------------------------------------------------------------------------------- the bridge, both parsers

#[test]
fn a_bridge_address_never_yields_a_link_the_launcher_refuses() {
    // written plainly, the address is re-encoded in the kiln: link (each "/" becomes %2F)
    let raw = format!("https://github.com/{}x.kiln", "a/".repeat(600));
    let bridge = format!("{BRIDGE}?mod={raw}");
    assert!(bridge.len() <= MAX_LINK_BYTES && link(&raw).len() > MAX_LINK_BYTES, "{} {}", bridge.len(), link(&raw).len());
    assert_eq!(from_bridge(&bridge), None);
    let short = format!("https://github.com/{}x.kiln", "a/".repeat(100));
    let got = from_bridge(&format!("{BRIDGE}?mod={short}")).unwrap();
    assert!(accepted(&got));
}

/// The bridge page's parser (out/install-links/bridge/bridge.js) is checked against the same table
/// (bridge-test/check.cjs): one list, two parsers.
#[test]
fn the_shared_bridge_cases_hold() {
    let table: serde_json::Value = serde_json::from_str(include_str!("bridge_cases.json")).unwrap();
    let cases = table["cases"].as_array().unwrap();
    assert!(cases.len() > 100);
    for c in cases {
        let address = c["address"].as_str().unwrap();
        let want = c["link"].as_str();
        assert_eq!(from_bridge(address).as_deref(), want, "{address}");
        if let Some(l) = want {
            assert!(accepted(l) || crate::crucible::links::accepted(l), "{l}");
        }
    }
}

struct Rng(u32);

impl Rng {
    fn next(&mut self) -> u32 {
        self.0 ^= self.0 << 13;
        self.0 ^= self.0 >> 17;
        self.0 ^= self.0 << 5;
        self.0
    }
    fn pick<'a>(&mut self, a: &'a [String]) -> &'a str {
        &a[self.next() as usize % a.len()]
    }
}

/// Holds `from_bridge` to one fuzz family of the shared table: the same addresses as check.cjs makes from its parts
/// (xorshift32 from its seed), and on each the verdict the page gave (`accepted`: one bit per address, hex) and the
/// same links (`digest`: FNV-1a 32 over them, each followed by "\n").
fn fuzz_family(f: &serde_json::Value, make: &dyn Fn(&mut Rng, &dyn Fn(&str) -> Vec<String>) -> String) {
    let list = |k: &str| -> Vec<String> { f["parts"][k].as_array().unwrap().iter().map(|v| v.as_str().unwrap().to_string()).collect() };
    let mut rng = Rng(f["seed"].as_u64().unwrap() as u32);
    let count = f["count"].as_u64().unwrap() as usize;
    let mut got = Vec::with_capacity(count);
    for _ in 0..count {
        let address = make(&mut rng, &list);
        got.push((from_bridge(&address), address));
    }
    let mut hex = String::new();
    for chunk in got.chunks(4) {
        let mut v = 0u32;
        for j in 0..4 {
            v = (v << 1) | chunk.get(j).is_some_and(|(l, _)| l.is_some()) as u32;
        }
        hex.push(char::from_digit(v, 16).unwrap());
    }
    let want = f["accepted"].as_str().unwrap();
    if hex != want {
        let bit = |h: &str, i: usize| h.as_bytes().get(i / 4).and_then(|c| (*c as char).to_digit(16)).is_some_and(|d| d & (8 >> (i % 4)) != 0);
        let differ: Vec<String> = (0..count).filter(|&i| bit(&hex, i) != bit(want, i)).take(12).map(|i| format!("{i}: {:?} -> {:?}", got[i].1, got[i].0)).collect();
        panic!("the page and the launcher differ:\n{}", differ.join("\n"));
    }
    let mut links = String::new();
    for (l, _) in &got {
        if let Some(l) = l {
            assert!(accepted(l) || crate::crucible::links::accepted(l), "{l}");
            links.push_str(l);
            links.push('\n');
        }
    }
    let mut h: u32 = 0x811c9dc5;
    for b in links.bytes() {
        h ^= b as u32;
        h = h.wrapping_mul(0x01000193);
    }
    assert_eq!(format!("{h:08x}"), f["digest"].as_str().unwrap(), "the same addresses give a link on both sides, but not the same links:\n{links}");
}

#[test]
fn the_shared_bridge_fuzz_agrees() {
    let table: serde_json::Value = serde_json::from_str(include_str!("bridge_cases.json")).unwrap();
    // the whole address: place, path, keys, separators
    fuzz_family(&table["fuzz"], &|rng, list| {
        let (prefixes, paths, qmarks) = (list("prefixes"), list("paths"), list("qmarks"));
        let (keys, eqs, values, seps, suffixes) = (list("keys"), list("eqs"), list("values"), list("seps"), list("suffixes"));
        let (a, b, c) = (rng.pick(&prefixes).to_string(), rng.pick(&paths).to_string(), rng.pick(&qmarks).to_string());
        let n = 1 + rng.next() as usize % 3;
        let mut ps = Vec::new();
        for _ in 0..n {
            ps.push(format!("{}{}{}", rng.pick(&keys), rng.pick(&eqs), rng.pick(&values)));
        }
        let (s, suffix) = (rng.pick(&seps).to_string(), rng.pick(&suffixes).to_string());
        format!("{a}{b}{c}{}{suffix}", ps.join(&s))
    });
    // the file address in a valid frame: scheme, host, port, path, query, encoded or not, a checksum
    fuzz_family(&table["fuzz2"], &|rng, list| {
        let (frames, schemes, hosts, ports) = (list("frames"), list("schemes"), list("hosts"), list("ports"));
        let (paths, queries, encodings, pins) = (list("paths"), list("queries"), list("encodings"), list("pins"));
        let frame = rng.pick(&frames).to_string();
        let url = format!("{}{}{}{}{}", rng.pick(&schemes), rng.pick(&hosts), rng.pick(&ports), rng.pick(&paths), rng.pick(&queries));
        let coded = if rng.pick(&encodings) == "enc" { encode(&url) } else { url };
        format!("{frame}{coded}{}", rng.pick(&pins))
    });
}

#[test]
fn a_lookalike_or_punycode_host_is_shown_as_it_is_and_not_known() {
    for (url, host) in [("https://xn--gthub-n4a.com/a.kiln", "xn--gthub-n4a.com"), ("https://github.com.evil.example/a.kiln", "github.com.evil.example"),
        ("https://GitHub.COM/a.kiln", "github.com")] {
        let l = parse(&link(url)).unwrap();
        assert_eq!(l.host(), host);
        assert_eq!(site_known(l.host(), &[]), host == "github.com", "{host}");
    }
    // a name a resolver turns into a local address passes the parser; the connection is refused after the DNS answer
    let d = data("rebind");
    let t = FakeTransport::new();
    t.resolve("127.0.0.1.nip.io", &["127.0.0.1"]);
    t.reply(Method::Get, "https://127.0.0.1.nip.io/a.kiln", Reply::bytes(200, &night_owl()));
    let e = fetch(&d.1, &parse(&link("https://127.0.0.1.nip.io/a.kiln")).unwrap(), &Sites::default(), &t, AGENT, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Refused, "{}", e.message);
    assert!(staged(&d).is_empty());
}
