// SPDX-License-Identifier: MIT
// node --test tools/docs-site/test_palette_search.mjs
// Run the shipped script with just the search form, without a browser or network.
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import test from 'node:test'
import { runInNewContext } from 'node:vm'

const script = readFileSync(new URL('template/static/kiln-docs.js', import.meta.url), 'utf8')
function page(search = '', pages) {
  const location = new URL('https://frostdev.io/kiln/api/' + search)
  const calls = [], requests = [], signals = [], frames = []
  const input = Object.assign(new EventTarget(), {
    value: '', setAttribute() {}, select() {}, blur() { document.activeElement = null; this.dispatchEvent(new Event('blur')) },
    focus() { document.activeElement = this; this.dispatchEvent(new Event('focus')) },
  })
  const box = Object.assign(new EventTarget(), { hidden: true })
  const trigger = new EventTarget()
  const ids = { 'search-query': input, 'search-results': box, search: new EventTarget() }
  const document = Object.assign(new EventTarget(), {
    body: { dataset: {} }, querySelector: () => null, querySelectorAll: () => [trigger],
    getElementById: id => ids[id],
  })
  const window = {}
  runInNewContext(script, {
    window, document, location, URL, URLSearchParams, AbortController, matchMedia: () => ({}),
    fetch: (url, options) => {
      requests.push(url); signals.push(options?.signal)
      if (pages && url.endsWith('/pages.json')) return Promise.resolve({ ok: true, json: () => pages })
      return new Promise(() => {})
    },
    requestAnimationFrame: callback => frames.push(callback),
    cancelAnimationFrame: id => { frames[id - 1] = () => {} },
  })
  function ready(open = options => { calls.push(options.query); input.blur() }) {
    window.kilnPalette = { open }
    document.dispatchEvent(new Event('kiln-palette:ready'))
  }
  return { input, trigger, box, requests, signals, calls, frames, ids, ready, location, document }
}

test('the header still focuses local search without the palette', () => {
  const p = page()
  p.trigger.dispatchEvent(new Event('click'))
  assert.deepEqual(p.requests.map(u => new URL(u).pathname), ['/kiln/api/search/pages.json', '/kiln/api/search/members.json'])
})

test('the palette takes pasted text without fetching both search indexes', () => {
  const p = page()
  p.ready()
  p.input.dispatchEvent(new Event('pointerenter'))
  p.input.value = 'Build.BlockAt'
  p.input.dispatchEvent(new Event('input'))
  assert.deepEqual(p.calls, ['Build.BlockAt'])
  assert.deepEqual(p.requests, [])
})

test('edits while boot.ts imports the dialog reach a single open', () => {
  for (const click of [false, true]) {
    const p = page(), pending = []
    p.ready(options => pending.push(options))
    if (click) p.input.dispatchEvent(Object.assign(new Event('pointerdown', { cancelable: true }), { button: 0 }))
    else p.input.focus()
    for (const value of ['B', 'Build.BlockAt']) {
      assert.ok(p.document.activeElement === p.input)
      p.input.value = value
      p.input.dispatchEvent(new Event('input'))
    }
    assert.deepEqual(pending.map(o => o.query), ['Build.BlockAt'])
    p.input.blur()
    p.input.focus()
    p.input.value = 'Blocks'
    p.input.dispatchEvent(new Event('input'))
    assert.deepEqual(pending.map(o => o.query), ['Build.BlockAt', 'Blocks'])
  }
})

test('a late ready event waits for an active IME conversion', () => {
  const p = page()
  p.input.focus()
  p.input.dispatchEvent(new Event('compositionstart'))
  p.input.value = 'けん'
  p.input.dispatchEvent(Object.assign(new Event('input'), { isComposing: true }))
  p.ready()
  assert.deepEqual(p.calls, [])
  p.input.value = '建築'
  p.input.dispatchEvent(new Event('compositionend'))
  for (const draw of p.frames) draw()
  assert.deepEqual(p.calls, ['建築'])
})

test('Escape dismisses a local query through late frames and palette startup', () => {
  const p = page('?q=Build')
  p.input.focus()
  p.frames.shift()()
  p.input.dispatchEvent(new Event('input'))
  p.input.dispatchEvent(Object.assign(new Event('keydown', { cancelable: true }), { key: 'Escape' }))
  for (const draw of p.frames) draw()
  assert.ok(p.box.hidden)
  p.ready()
  assert.deepEqual(p.calls, [])
})

test('local Enter uses the current query even before the next frame', async () => {
  const t = ['Build', 'Blocks'].map(name => [name, `Kiln.${name}.html`, 'c', 0, '', 0])
  for (const replacement of ['', 'Blocks']) {
    const p = page('?q=Build', { asm: ['Kiln'], g: [], t })
    await new Promise(resolve => setImmediate(resolve))
    p.frames.shift()()
    assert.match(p.box.innerHTML, /Kiln\.Build\.html/)
    p.ids['sr-0'] = { href: new URL('api/Kiln.Build.html', p.location).href }
    p.input.value = replacement
    p.input.dispatchEvent(new Event('input'))
    p.input.dispatchEvent(Object.assign(new Event('keydown', { cancelable: true }), { key: 'Enter' }))
    assert.equal(p.location.pathname, replacement ? '/kiln/api/api/Kiln.Blocks.html' : '/kiln/api/')
  }
})

test('composition commits once with or without a trailing input event', () => {
  for (const trailing of [false, true]) {
    const p = page()
    p.ready()
    p.input.focus()
    p.input.value = '建築'
    p.input.dispatchEvent(Object.assign(new Event('input'), { isComposing: true }))
    assert.deepEqual(p.calls, [])
    p.input.dispatchEvent(new Event('compositionend'))
    if (trailing) p.input.dispatchEvent(new Event('input'))
    for (const draw of p.frames) draw()
    assert.deepEqual(p.calls, ['建築'])
  }
})

test('late palette startup retires pending local results and takes Enter only once', () => {
  const p = page('?q=Build')
  p.input.value = 'Build.BlockAt'
  p.input.dispatchEvent(new Event('input'))
  p.ready()
  assert.deepEqual(p.calls, ['Build.BlockAt'])
  assert.equal(p.signals.length, 2)
  assert.ok(p.signals.every(signal => signal?.aborted))
  for (const draw of p.frames) draw()
  assert.ok(p.box.hidden)
  p.ids['sr-0'] = { href: new URL('/stale-result', p.location).href }
  p.input.dispatchEvent(Object.assign(new Event('keydown', { cancelable: true }), { key: 'Enter' }))
  assert.deepEqual(p.calls, ['Build.BlockAt', 'Build.BlockAt'])
  assert.equal(p.location.search, '?q=Build')
})

// Optional cross-repository check. KP_API_SITE is the built sdk/api folder, KP_SITE the frostdev.io checkout.
const { KP_API_SITE, KP_SITE } = process.env
test('the wiki and chat resolve the built reference', { skip: !KP_API_SITE || !KP_SITE }, async () => {
  const { SearchIndex } = await import(resolve(KP_SITE, 'src/palette/search.ts'))
  const { buildCorpus } = await import(resolve(KP_SITE, 'server/docs-chat.mjs'))
  const read = file => readFileSync(resolve(KP_API_SITE, file), 'utf8')
  const [index, members, api] = ['index', 'members', 'corpus'].map(k => JSON.parse(read(`palette-${k}.json`)))
  const ix = new SearchIndex()
  const base = '/kiln/api/'
  ix.addApi(index, base)
  assert.ok(ix.addMembers(members))
  assert.equal(index.release, api.release)
  const chat = buildCorpus({ index, members, api })
  const pages = new Map()
  for (const { url, kind, mi, sig } of ix.items) {
    if (kind === 'member') assert.equal(chat.memberUrl(mi), url)
    if (kind === 'member' || kind === 'type') assert.ok(sig, url)
    assert.ok(url.startsWith(base), url)
    const [path, anchor] = url.slice(base.length).split('#')
    if (!pages.has(path)) pages.set(path, new Set([...read(path).matchAll(/\sid="([^"]+)"/g)].map(m => m[1])))
    if (anchor) assert.ok(pages.get(path).has(anchor), url)
  }
  assert.equal(ix.items.length, index.ns.length + index.t.length + index.m.length + index.g.length)
  // The Ecs container and its two hand-written nested structs stay at normal rank (apidoc/Kiln.Ecs.md).
  const handwritten = new Set(['Ecs', 'Ecs.GameGuid', 'Ecs.ObjectReference'])
  for (const [i, type] of chat.T.entries()) {
    assert.ok(type && chat.docOfType[i] >= 0)
    const generated = type.page.startsWith('Kiln.Ecs.') && !handwritten.has(type.name)
    assert.equal(type.gen, generated, type.name)
  }
  assert.equal(ix.search('Kiln.Sigs.Core.GetComponent', 'wiki')[0].item.title, 'GetComponent')
  console.log(`${index.release} · ${index.asm.length} assemblies, ${index.ns.length} namespaces, ${index.t.filter(t => t[7]).length} generated types, ${ix.items.length} links`)
})
