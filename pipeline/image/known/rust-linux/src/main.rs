// SPDX-License-Identifier: MIT
use std::collections::BTreeMap;

fn main() {
    let mut m: BTreeMap<String, Vec<u32>> = BTreeMap::new();
    for (i, w) in "one two three two one".split(' ').enumerate() {
        m.entry(w.to_owned()).or_default().push(i as u32);
    }
    println!("{} {m:?}", file!());
}
