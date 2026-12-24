//! Kiln 1.0 compatibility in the launcher (semver.rs ApiRequirement, the port of managed/Kiln.Host/ApiRequirement.cs): the
//! cutoff's rule against this build's API stamp, and a 0.x mod on a simulated API 1.0.0 launcher. The case table is
//! schema/fixtures/semver/api-requirement.json (parity.rs); whole profiles are schema/fixtures/resolver/api-zero-floor-*.json.

use kiln_manage::manifest::{RunSide, parse_kiln};
use kiln_manage::profile::KILN_API;
use kiln_manage::resolver::{Candidate, Environment, Resolution, resolve};
use kiln_manage::semver::{self, ApiRequirement, SemVersion};

fn v(s: &str) -> SemVersion {
    SemVersion::parse(s).unwrap()
}

fn candidate(text: &str) -> Candidate {
    let m = parse_kiln(text).unwrap();
    Candidate { dir: format!("/mods/{}", m.id), manifest: Some(m), error: None }
}

fn module(id: &str, api: &str, extra: &str) -> Candidate {
    candidate(&format!(r#"{{"id":"{id}","version":"1.0.0","apiVersion":"{api}","entryAssembly":"M.dll"{extra}}}"#))
}

fn on(api: &str, mods: &[Candidate]) -> Resolution {
    let env = Environment { kiln: api.into(), api: api.into(), side: RunSide::Server, unavailable_features: vec![], loaded: vec![], hosting: false };
    resolve(mods, &env).unwrap()
}

fn why<'a>(r: &'a Resolution, id: &str) -> &'a str {
    &r.rejected.iter().find(|x| x.id == id).unwrap_or_else(|| panic!("{id} not rejected: {r:?}")).reason
}

/// The cutover check: while the API stamp is 0.x nothing is recorded (or the stamp itself, in its last 0.x release) and the
/// cutoff is the stamp; once the stamp is 1.x, FINAL_ZERO_API must name the final 0.x API (with the C# constant and
/// api-requirement.json, which parity.rs keeps equal).
#[test]
fn the_cutoff_follows_the_api_stamp_until_the_final_zero_api_is_recorded() {
    let stamp = v(KILN_API);
    if stamp.major == 0 {
        assert!(semver::FINAL_ZERO_API.is_none_or(|f| f == KILN_API), "FINAL_ZERO_API is recorded early: leave it None until the API {stamp} train ends");
        assert_eq!(semver::last_zero_api(), Some(stamp));
    } else {
        let recorded = semver::FINAL_ZERO_API.unwrap_or_else(|| panic!("the mod API is {stamp}: record the final 0.x mod API in FINAL_ZERO_API, ApiRequirement.FinalZeroApi and api-requirement.json"));
        assert_eq!(semver::last_zero_api(), Some(v(recorded)));
        assert_eq!(v(recorded).major, 0);
    }
}

#[test]
fn a_mod_built_for_the_last_zero_api_resolves_on_a_simulated_api_1_0_launcher() {
    let z = semver::last_zero_api().unwrap();
    let next = SemVersion::new(z.major, z.minor, z.patch + 1);
    let mods = [
        module("built-last", &z.to_string(), ""),
        module("built-early", "0.1", ""),
        module("future-floor", &next.to_string(), ""),
        module("future-range", &format!(">={next}"), ""),
        module("caret", &format!("^{z}"), ""),
        module("pinned", &format!("={z}"), ""),
        module("before-one", &format!(">={z} <1"), ""),
        module("core-old", &z.to_string(), r#","dependencies":{"kiln":"^0.2"}"#),
        module("core-any", &z.to_string(), r#","dependencies":{"kiln":">=0.2"}"#),
    ];
    let r = on("1.0.0", &mods);
    assert_eq!(r.order, ["built-early", "built-last", "core-any", "future-range"]);
    assert_eq!(why(&r, "future-floor"), format!("needs Kiln API {next}; this Kiln provides API 1.0.0{NEWER}"));
    assert_eq!(why(&r, "caret"), format!("needs Kiln API ^{z}; this Kiln provides API 1.0.0{NEWER}"));
    assert_eq!(why(&r, "pinned"), format!("needs Kiln API ={z}; this Kiln provides API 1.0.0{NEWER}"));
    assert_eq!(why(&r, "before-one"), format!("needs Kiln API >={z} <1; this Kiln provides API 1.0.0{NEWER}"));
    assert_eq!(why(&r, "core-old"), "needs Kiln ^0.2; this is Kiln 1.0.0");

    // on the last 0.x API: the same-major reading, and no "Update Kiln" for a 0.x floor past last_zero once 1.x ships
    let here = on(&z.to_string(), &mods[..5]);
    assert_eq!(here.order, ["built-early", "built-last", "caret"]);
    let future_floor_advice = if v(KILN_API).compare(&z).is_gt() { "" } else { UPDATE };
    assert_eq!(why(&here, "future-floor"), format!("needs Kiln API {next}; this Kiln provides API {z}{future_floor_advice}"));
    assert_eq!(why(&here, "future-range"), format!("needs Kiln API >={next}; this Kiln provides API {z}{UPDATE}"));

    // never on 2.x, and not on a 1.x pre-release; build metadata does not count
    assert!(on("2.0.0", &mods[..1]).order.is_empty());
    assert!(on("1.1.0-beta.1", &mods[..1]).order.is_empty());
    assert_eq!(on("1.4.2+ci.7", &mods[..1]).order, ["built-last"]);
}

const NEWER: &str = ". Look for a newer version of this mod; its author fixes this with \"apiVersion\": \"0.2\" in kiln.mod.json";
const UPDATE: &str = ". Update Kiln";

fn says_what_to_do(runtime: &str, cases: &[(&str, &str)]) {
    let mods: Vec<Candidate> = cases.iter().enumerate().map(|(i, (api, _))| module(&format!("m{i}"), api, "")).collect();
    let r = on(runtime, &mods);
    let got: Vec<String> = (0..cases.len()).map(|i| why(&r, &format!("m{i}")).to_string()).collect();
    let want: Vec<String> = cases.iter().map(|(api, advice)| format!("needs Kiln API {api}; this Kiln provides API {runtime}{advice}")).collect();
    assert_eq!(got, want);
}

#[test]
fn a_refusal_on_a_simulated_api_1_x_launcher_says_what_to_do() {
    says_what_to_do("1.0.0", &[
        // the range ends before this Kiln
        ("^0.2", NEWER), ("~0.2", NEWER), (">=0.2 <1", NEWER), ("=0.2.69", NEWER), ("0.x", NEWER), ("0.99", NEWER),
        // a later API than this Kiln has
        ("^1.1", UPDATE), (">=1.1", UPDATE), ("2.0", UPDATE),
        // neither: a gap in the range, or a 1.x range this Kiln is past
        ("~0.2 || ^2", ""),
    ]);
    says_what_to_do("1.2.0", &[("~1.0", ""), ("=1.1.0", ""), ("^0.2 || ~1.0", "")]);
    // "apiVersion": "0.2" would not load on these, so nobody is told to write it
    says_what_to_do("1.1.0-beta.1", &[("0.2", ""), ("^0.2", "")]);
    says_what_to_do("2.0.0", &[("0.2", ""), ("^0.2", "")]);
}

#[test]
fn a_refusal_on_a_0_x_launcher_says_what_to_do() {
    let z = semver::last_zero_api().unwrap();
    let next = SemVersion::new(z.major, z.minor, z.patch + 1);
    let next_text = next.to_string();
    says_what_to_do("0.2.72", &[
        ("~0.1", NEWER), ("=0.2.69", NEWER), (">=0.1 <0.2", NEWER),
        ("0.2.73", UPDATE), (">=0.2.73", UPDATE), ("^1.0", UPDATE),
        // bounded 0.2.x ranges and a 0.x floor past last_zero: updating to 1.0 won't load them
        ("~0.2.73", ""), ("^0.2.73", ""), ("=0.2.73", ""), (">=0.2.73 <1", ""), (next_text.as_str(), ""),
        ("~0.1 || ^1", ""),
    ]);

    // When updating Kiln brings a newer 0.2 (0.2.75), ranges 0.2.75 loads get "Update Kiln"; a pin it jumps past does not.
    let on_zero_own = |api: &str| ApiRequirement::parse(api).unwrap().advice_with_own(&v("0.2.60"), Some(&z), Some(&z));
    assert_eq!(on_zero_own("~0.2.70"), UPDATE);
    assert_eq!(on_zero_own("^0.2.70"), UPDATE);
    assert_eq!(on_zero_own(">=0.2.70 <1"), UPDATE);
    assert_eq!(on_zero_own("0.2.70"), UPDATE);
    assert_eq!(on_zero_own("=0.2.70"), "");
    assert_eq!(on_zero_own("~0.1"), NEWER);
    assert_eq!(on_zero_own("=0.2.50"), NEWER);
}

/// "Update Kiln" is said only where the Kiln an update brings, this launcher's or a later one, would load the mod.
#[test]
fn only_what_a_newer_kiln_loads_asks_for_one() {
    let asks = |api: &str, on: &str| ApiRequirement::parse(api).unwrap().asks_newer_here(&v(on));
    for api in ["1.0.1", "1.1", "2.0", ">=1.2", "^2", "0.2.x || >=2"] {
        assert!(asks(api, "1.0.0"), "{api}");
    }
    // made for 0.x alone, or loaded here
    for api in ["0.2.x", "=0.2.60", ">=0.2 <1", "^0.2", "0.2", "0.2.74", "1.0", "*"] {
        assert!(!asks(api, "1.0.0"), "{api}");
    }
    assert!(asks("0.2.50", "0.2.20") && !asks("0.1.x", "0.2.20") && !asks("~0.2.50", "0.2.20"));
}

#[test]
fn a_library_binding_stays_the_bindings_decision_on_a_simulated_api_1_0_launcher() {
    use kiln_manage::community_libraries::Target;
    use kiln_manage::resolver::resolve_with_target;
    // the carry admits the bare 0.x floor; the binding (community_libraries::Target::refusal) still needs verified evidence
    let local = include_str!("../../../mods/samples/Community/Local/Market/kiln.mod.json");
    let market = candidate(local);
    let m = market.manifest.as_ref().unwrap();
    let requirement = semver::ApiRequirement::parse(&m.api_version).unwrap();
    assert!(requirement.admits_here(&v("1.0.0")) && !requirement.range.satisfies(&v("1.0.0")), "{}", m.api_version);
    let r = on("1.0.0", std::slice::from_ref(&market));
    assert!(r.order.is_empty());
    assert!(r.rejected[0].reason.starts_with("Unavailable: "), "{:?}", r.rejected);

    // With a matching target both must resolve. An exact fixture pin and a bounded
    // API declaration still cannot turn into a qualified local binding.
    let target = Target { api: "1.0.0".into(), format: 1, binding: 1 };
    let env = Environment { kiln: "1.0.0".into(), api: target.api.clone(), side: RunSide::Server, unavailable_features: vec![], loaded: vec![], hosting: false };
    let shop = candidate(include_str!("../../../mods/samples/Community/Local/Shop/kiln.mod.json"));
    let r = resolve_with_target(&[shop, market], &env, Some(&target)).unwrap();
    assert_eq!(r.order, ["market", "shop"], "{:?}", r.rejected);
    assert!(parse_kiln(&local.replace("0.2.63", ">=0.2.63 <1")).is_err());
    let fixture = candidate(include_str!("../../../schema/fixtures/libraries/market.json"));
    let r = resolve_with_target(&[fixture], &env, Some(&target)).unwrap();
    assert!(why(&r, "market").starts_with("needs Kiln API =0.2.63-libraries.1"));
}
