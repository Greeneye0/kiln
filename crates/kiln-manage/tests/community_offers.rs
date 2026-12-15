// SPDX-License-Identifier: MIT
#![cfg(feature = "zip")]
use kiln_manage::{community_offers::Offer, library::TempDir};
use std::io::Write;
use std::path::{Path, PathBuf};

const SERVER: &str = include_str!("../../../schema/fixtures/libraries/peers/orchard.json");
const CLIENT: &str = include_str!("../../../schema/fixtures/libraries/peers/stall.json");
const HELPER: &str = include_str!("../../../schema/fixtures/libraries/peers/signs.json");

fn archive(dir: &Path, name: &str, manifest: &str, code: &[u8]) -> PathBuf {
    std::fs::create_dir_all(dir).unwrap();
    let path = dir.join(format!("{name}.kiln"));
    let m = kiln_manage::manifest::parse_kiln(manifest).unwrap();
    let mut zip = zip::ZipWriter::new(std::fs::File::create(&path).unwrap());
    for (key, data) in [("kiln.mod.json", manifest.as_bytes()), (m.entry_assembly.as_str(), code)] {
        zip.start_file(key, zip::write::SimpleFileOptions::default()).unwrap();
        zip.write_all(data).unwrap();
    }
    zip.finish().unwrap();
    path
}

#[test]
fn exact_remote_selection_excludes_server_code_and_pins_every_local_helper() {
    let scratch = TempDir::new(&std::env::temp_dir(), "offer").unwrap();
    let root = scratch.path();
    let server = [archive(root, "authority", SERVER, b"a")];
    let hud = archive(root, "hud", CLIENT, b"h");
    let helper = archive(root, "labels", HELPER, b"l");
    let client = [hud.clone(), helper.clone()];
    let offer = Offer::read(&server, &client).unwrap();
    assert_eq!(offer.client().keys().map(String::as_str).collect::<Vec<_>>(), ["signs", "stall"]);
    assert_eq!(offer.server().len(), 1);
    assert_eq!(offer.protocols()["orchard:stall.prices"], 1);
    offer.recheck(&server, &[helper.clone(), hud.clone()]).unwrap();
    assert!(Offer::read(&server, &client[..1]).unwrap_err().message.contains("signs"));
    assert!(Offer::read(&server, &client[1..]).unwrap_err().message.contains("stall"));
    assert!(Offer::read(&server, &[hud.clone(), helper.clone(), hud.clone()]).unwrap_err().message.contains("duplicate"));
    archive(root, "labels", HELPER, b"changes without a version bump");
    assert!(offer.recheck(&server, &client).unwrap_err().message.contains("changed"));
    archive(root, "labels", HELPER, b"l");
    offer.recheck(&server, &client).unwrap();
    for (manifest, why) in [
        (CLIENT.replace("1.1.2", "2.0.0"), "RangeMismatch"),
        (CLIENT.replace("priceLabel", "nonsense"), "different units"),
        (CLIENT.replace("prices\":1", "prices\":2"), "wire 2"),
        (CLIENT.replace("\"signs\":", "\"orchard\":\"^2\", \"signs\":"), "joined client"),
    ] {
        archive(root, "hud", &manifest, b"h");
        assert!(offer.recheck(&server, &client).unwrap_err().message.contains(why));
    }
    archive(root, "hud", CLIENT, b"h");
    archive(root, "authority", SERVER, b"authority also changed");
    assert!(offer.recheck(&server, &client).unwrap_err().message.contains("changed"));
}

#[test]
fn both_side_requirements_accumulate_even_when_the_server_also_names_a_companion() {
    let scratch = TempDir::new(&std::env::temp_dir(), "offer-both").unwrap();
    let root = scratch.path();
    let both = HELPER.replace("\"side\": \"client\"", "\"side\": \"both\"");
    let server = [archive(root, "authority", SERVER, b"a"), archive(root, "helper", &both, b"l")];
    let client = [archive(root, "hud", CLIENT, b"h"), server[1].clone()];
    Offer::read(&server, &client).unwrap();
    let other = archive(root, "updated", &both, b"l2");
    for choice in [client[..1].to_vec(), vec![client[0].clone(), other]] {
        assert!(Offer::read(&server, &choice).unwrap_err().message.contains("same client-capable package"));
    }
}

#[test]
#[ignore = "companions.sh supplies three fresh SDK archives and the managed selection transcript"]
fn cross_reader_offer() {
    let root = PathBuf::from(std::env::var_os("KILN_PEER_PACKAGES").expect("run companions.sh first"));
    let offer = Offer::read(&[root.join("orchard-2.0.0.kiln")],
        &[root.join("stall-1.1.2.kiln"), root.join("signs-1.0.0.kiln")]).unwrap();
    let expected = std::fs::read_to_string(root.join("offer.txt")).unwrap();
    assert_eq!(expected, format!("{}\n{}\n", offer.revision(), offer.client_digest()));
}
