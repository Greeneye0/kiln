// SPDX-License-Identifier: MIT
//! Text helpers for the knowledge tools: words, GitHub-style anchors, a small BM25 index, snippets.

use std::collections::HashMap;

/// The words of a text, lower case: `ActionSpeed.SetDefault` gives actionspeed, action, speed, setdefault, set,
/// default. Words of one letter are left out.
pub fn words(text: &str) -> Vec<String> {
    let mut out = vec![];
    let mut cur = String::new();
    let flush = |cur: &mut String, out: &mut Vec<String>| {
        if cur.chars().count() >= 2 {
            let parts = camel_parts(cur);
            out.push(cur.to_lowercase());
            if parts.len() > 1 {
                out.extend(parts.into_iter().filter(|p| p.chars().count() >= 2).map(|p| p.to_lowercase()));
            }
        }
        cur.clear();
    };
    for c in text.chars() {
        if c.is_alphanumeric() || c == '_' {
            cur.push(c);
        } else {
            flush(&mut cur, &mut out);
        }
    }
    flush(&mut cur, &mut out);
    out
}

fn camel_parts(w: &str) -> Vec<String> {
    let mut parts = vec![];
    let mut cur = String::new();
    let chars: Vec<char> = w.chars().collect();
    for (i, &c) in chars.iter().enumerate() {
        let boundary = i > 0 && (c == '_' || (c.is_uppercase() && (chars[i - 1].is_lowercase() || chars.get(i + 1).is_some_and(|n| n.is_lowercase()) && chars[i - 1].is_uppercase())));
        if boundary && !cur.is_empty() {
            parts.push(std::mem::take(&mut cur));
        }
        if c != '_' {
            cur.push(c);
        }
    }
    if !cur.is_empty() {
        parts.push(cur);
    }
    parts
}

/// GitHub's heading anchor: lower case, spaces to `-`, punctuation other than `-` and `_` dropped.
pub fn slug(heading: &str) -> String {
    heading
        .chars()
        .filter_map(|c| {
            if c.is_alphanumeric() || c == '-' || c == '_' {
                Some(c.to_lowercase().next().unwrap_or(c))
            } else if c == ' ' {
                Some('-')
            } else {
                None
            }
        })
        .collect()
}

const STOP: &[&str] = &["the", "a", "an", "of", "to", "in", "is", "and", "or", "for", "on", "it", "how", "do", "does", "what", "with", "by", "be", "as", "at", "can", "my", "i", "me", "from", "this", "that"];

/// The words of a query that are searched for: no [`STOP`] words, each once.
pub fn terms(q: &str) -> Vec<String> {
    let mut t: Vec<String> = words(q).into_iter().filter(|w| !STOP.contains(&w.as_str())).collect();
    t.sort();
    t.dedup();
    t
}

/// The word's other number: "buffs" also finds "buff", "entry" also "entries". Short words stay as they are.
pub fn other_forms(w: &str) -> Vec<String> {
    if w.len() <= 3 {
        return vec![];
    }
    if let Some(s) = w.strip_suffix("ies") {
        return vec![format!("{s}y")];
    }
    if w.ends_with("ss") {
        return vec![format!("{w}es")];
    }
    if let Some(s) = w.strip_suffix('s') {
        return vec![s.to_string()];
    }
    let mut v = vec![format!("{w}s")];
    if let Some(s) = w.strip_suffix('y') {
        v.push(format!("{s}ies"));
    }
    v
}

/// A BM25 index over (heading, body) items; the heading's words count double.
#[derive(Debug, Clone, Default)]
pub struct Index {
    postings: HashMap<String, Vec<(u32, u16)>>,
    lens: Vec<u32>,
    boost: Vec<f64>,
    avg: f64,
    /// A word also finds its [`other_forms`], a little weaker (for short items, where one word decides).
    pub plural: bool,
}

impl Index {
    pub fn build<'a>(items: impl Iterator<Item = (&'a str, &'a str, f64)>) -> Index {
        let mut ix = Index::default();
        for (i, (heading, body, boost)) in items.enumerate() {
            let mut tf: HashMap<String, u16> = HashMap::new();
            let mut n = 0u32;
            for w in words(heading) {
                *tf.entry(w).or_default() += 2;
                n += 2;
            }
            for w in words(body) {
                let e = tf.entry(w).or_default();
                *e = e.saturating_add(1);
                n += 1;
            }
            for (w, f) in tf {
                ix.postings.entry(w).or_default().push((i as u32, f));
            }
            ix.lens.push(n.max(1));
            ix.boost.push(boost);
        }
        ix.avg = if ix.lens.is_empty() { 1.0 } else { ix.lens.iter().map(|&l| l as f64).sum::<f64>() / ix.lens.len() as f64 };
        ix
    }

    /// The best `limit` items for a query, best first: (item, score).
    pub fn query(&self, q: &str, limit: usize, keep: &dyn Fn(usize) -> bool) -> Vec<(usize, f64)> {
        let (k1, b) = (1.2, 0.75);
        let n = self.lens.len() as f64;
        let terms = terms(q);
        let mut scores: HashMap<u32, f64> = HashMap::new();
        let mut hits: HashMap<u32, usize> = HashMap::new();
        for t in &terms {
            // the best form of the word in each item
            let mut best: HashMap<u32, f64> = HashMap::new();
            let others = if self.plural { other_forms(t) } else { vec![] };
            for (form, weight) in std::iter::once((t, 1.0)).chain(others.iter().map(|o| (o, 0.8))) {
                let Some(p) = self.postings.get(form) else { continue };
                let idf = ((n - p.len() as f64 + 0.5) / (p.len() as f64 + 0.5) + 1.0).ln();
                for &(d, f) in p {
                    let f = f as f64;
                    let len = self.lens[d as usize] as f64;
                    let s = weight * idf * f * (k1 + 1.0) / (f + k1 * (1.0 - b + b * len / self.avg));
                    let e = best.entry(d).or_default();
                    *e = e.max(s);
                }
            }
            for (d, s) in best {
                *scores.entry(d).or_default() += s;
                *hits.entry(d).or_default() += 1;
            }
        }
        let mut v: Vec<(usize, f64)> = scores
            .into_iter()
            .filter(|(d, _)| keep(*d as usize))
            .map(|(d, s)| {
                // items with more of the query's words first
                let cover = hits.get(&d).copied().unwrap_or(0) as f64 / terms.len().max(1) as f64;
                (d as usize, s * self.boost[d as usize] * (0.5 + cover))
            })
            .collect();
        v.sort_by(|a, b| b.1.partial_cmp(&a.1).unwrap_or(std::cmp::Ordering::Equal).then(a.0.cmp(&b.0)));
        v.truncate(limit);
        v
    }
}

/// About `max` characters of `text` around the first line that holds most of the query's words, on whole lines,
/// with Markdown tables and fences kept short.
pub fn snippet(text: &str, q: &str, max: usize) -> String {
    let terms = terms(q);
    let lines: Vec<&str> = text.lines().filter(|l| !l.trim().is_empty() && !l.trim_start().starts_with("```")).collect();
    if lines.is_empty() {
        return String::new();
    }
    let score = |l: &str| {
        let ws = words(l);
        terms.iter().filter(|t| ws.contains(t)).count()
    };
    let best = (0..lines.len()).max_by_key(|&i| (score(lines[i]), std::cmp::Reverse(i))).unwrap_or(0);
    let mut out = String::new();
    let start = if score(lines[best]) == 0 { 0 } else { best };
    for l in &lines[start..] {
        if out.len() + l.len() > max && !out.is_empty() {
            break;
        }
        if !out.is_empty() {
            out.push('\n');
        }
        out.push_str(&cut(l, max));
    }
    out
}

/// At most `max` characters, with `...` when cut.
pub fn cut(s: &str, max: usize) -> String {
    if s.chars().count() <= max {
        return s.to_string();
    }
    let mut t: String = s.chars().take(max.saturating_sub(3)).collect();
    t.push_str("...");
    t
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn words_split_camel_case_and_dots() {
        let w = words("ActionSpeed.SetDefault(kind)");
        for x in ["actionspeed", "action", "speed", "setdefault", "set", "default", "kind"] {
            assert!(w.contains(&x.to_string()), "{x} in {w:?}");
        }
        assert!(words("KILN120 warns").contains(&"kiln120".to_string()));
    }

    #[test]
    fn a_word_finds_its_other_number_only_where_asked() {
        let items = [("", "one buff at a time", 1.0), ("", "nothing", 1.0)];
        let mut ix = Index::build(items.iter().map(|(a, b, c)| (*a, *b, *c)));
        assert!(ix.query("buffs", 3, &|_| true).is_empty());
        ix.plural = true;
        assert_eq!(ix.query("buffs", 3, &|_| true)[0].0, 0);
        assert_eq!(other_forms("entry"), ["entrys", "entries"]);
        assert_eq!(other_forms("entries"), ["entry"]);
        assert!(other_forms("add").is_empty() && other_forms("class") == ["classes"]);
    }

    #[test]
    fn slugs_match_github() {
        assert_eq!(slug("States and reasons"), "states-and-reasons");
        assert_eq!(slug("The client gate (dev.28)"), "the-client-gate-dev28");
        assert_eq!(slug("`kiln.mod.json`: fields"), "kilnmodjson-fields");
    }

    #[test]
    fn bm25_ranks_the_matching_item_first() {
        let items = [("Hot reload", "deploy --reload copies the mod and reloads it", 1.0), ("Logs", "kiln logs shows kiln.log", 1.0), ("Other", "nothing here at all", 1.0)];
        let ix = Index::build(items.iter().map(|(a, b, c)| (*a, *b, *c)));
        let r = ix.query("how do I hot reload a mod", 3, &|_| true);
        assert_eq!(r[0].0, 0);
        assert!(ix.query("zzzz", 3, &|_| true).is_empty());
    }
}
