// SPDX-License-Identifier: MIT
// Appearance: a character's look with the game creator's own choices as visual pickers (owner rule: pickers, not text
// inputs): body type, preset tiles, colour swatches, hairstyle and beard tiles, voice. `LookPickers` is shared by the
// save editor's Appearance tab (default export, below) and the server character profile editor
// (pages/servers/characters/ProfileEditor.tsx). The lists are the game's (looks.js, data/character-looks.json); a pick
// only ever writes an id the game's own lists have (owner pick D1: a game without a mod must still draw the body).
// In the save editor the game's bytes are edited; Kiln's look layer (a mod's hairstyle, colour or body that the game's
// bytes cannot hold; carried with the character, kiln/data/characters/<id>.json) is shown over them and is only ever
// cleared here: picking a game look for a field the layer sets takes that field out of the layer, as Kiln's
// Appearance.Set does. On the Deck every tile is a focus stop (data-deck-id); on the desktop arrows move in a grid.
import React from 'react';
import { Banner, Button } from '../../ui';
import { currentLocale, t, useLanguage } from '../../i18n';
import { tex } from '../src/ui.js';
import { gridKey, useEditorEnv } from './env.jsx';
import { readOnly, useSession } from './session.js';
import { COLOR_FIELDS, PROFILE_FIELDS, hexId, layerLabel, lookCatalog, lookLabel, profileName, resolveProfileName, setLookBuild, swatch, withPreset } from './looks.js';
import { clearLayer, decodeLook, layerFields, layerParts, overLook } from '../shared/character-look.mjs';
import { gameName } from './game-names.js';
import { useGame, useGameStatus } from '../../api/hooks';
import { currentBuild } from '../../shell/gameBuild';

/** The sections in the creator's order: field, title, the game's own icon for it (ui/<name>.webp, when the art is there). */
export const SECTIONS = [
  ['body', 'editor.look.body', 'bodytype'],
  ['preset', 'editor.look.preset', null],
  ['skin', 'editor.look.skin', 'SkinColor'],
  ['hair', 'editor.look.hair', 'hair'],
  ['hairColor', 'editor.look.hairColor', 'haircolor'],
  ['beard', 'editor.look.beard', 'beard'],
  ['beardColor', 'editor.look.beardColor', 'beardcolor'],
  ['eyeBrows', 'editor.look.eyeBrows', 'eyeBrowColor'],
  ['eyes', 'editor.look.eyes', 'eyeColor'],
  ['voice', 'editor.look.voice', 'voice'],
];

function GameIcon({ name }) {
  if (!name) return null;
  return <img className="ke-look-icon" src={tex(name)} alt="" aria-hidden="true" onError={(e) => { e.currentTarget.style.display = 'none'; }} />;
}

/** The choices of one field, in the creator's order (only the creator's presets; the current value first when no list
 *  has it, so it shows). */
function choicesOf(catalog, field, value, filter) {
  let list;
  if (field === 'body') list = [{ id: 0 }, { id: 1 }];
  else if (field === 'preset') list = catalog.creatorPresets;
  else list = catalog.listOf(field);
  if (filter) list = list.filter((e) => filter(field, e));
  if (value != null && !list.some((e) => e.id === value)) list = [{ id: value, foreign: true }, ...list];
  return list;
}

function Chip({ color }) {
  return <span className="ke-look-chip" style={{ background: color ?? 'transparent' }} aria-hidden="true" />;
}

/** One tile. `on`: the value the look has; `ghost`: the value a profile leaves as it is (base) shows dimly selected. */
function Tile({ catalog, field, entry, on, ghost, disabled, onPick, deckId, label, gameItem }) {
  const name = label ?? lookLabel(t, catalog, field, entry.id, gameItem);
  const colour = COLOR_FIELDS.includes(field);
  const lock = entry.locked ? ` · ${t('editor.look.locked')}` : '';
  const title = `${name}${lock}${entry.foreign ? ` · ${t('editor.look.foreign')}` : ''}`;
  const cls = ['ke-look-tile', colour ? 'swatch' : field === 'preset' ? 'preset' : 'word', on ? 'on' : '', ghost ? 'ghost' : '', entry.foreign ? 'foreign' : ''].filter(Boolean).join(' ');
  const p = field === 'preset' ? catalog.entry('preset', entry.id) : null;
  return (
    <button type="button" className={cls} aria-pressed={!!on} aria-label={title} title={title} data-editor-cell={entry.foreign ? undefined : ''}
      data-deck-id={deckId} disabled={disabled || entry.foreign} onKeyDown={gridKey} onClick={() => onPick(entry.id)}
      style={colour ? { '--sw': swatch(catalog, field, entry.id) ?? 'transparent' } : undefined}>
      {colour && <span className="ke-look-sw" aria-hidden="true" />}
      {field === 'preset' && p && <>
        <span className="ke-look-pn">{String(p.n).padStart(2, '0')}</span>
        <span className="ke-look-chips" aria-hidden="true">
          <Chip color={swatch(catalog, 'skin', p.skin)} /><Chip color={swatch(catalog, 'hairColor', p.hairColor)} /><Chip color={swatch(catalog, 'eyes', p.eyes)} />
        </span>
        <span className="ke-look-pb">{t(p.body === 1 ? 'editor.look.male' : 'editor.look.female')}</span>
      </>}
      {field === 'preset' && !p && <span className="ke-look-word">{name}</span>}
      {!colour && field !== 'preset' && <span className="ke-look-word">{name}</span>}
      {entry.locked && <svg className="ke-look-lock" viewBox="0 0 16 16" aria-hidden="true"><rect x="3" y="7" width="10" height="7" rx="1.5" /><path d="M5.5 7V5a2.5 2.5 0 0 1 5 0v2" /></svg>}
    </button>
  );
}

/**
 * The pickers. `look`: the values shown as chosen ({field: id}; a field may be missing in a profile). `onPick(field,
 * value)`; a profile's "as it is" tile picks null. `keep`: profile mode, {field: true} where the profile names nothing
 * (the "as it is" tile is chosen and `base[field]`, when known, shows dimly). `inGame`: {field: label} of Kiln's look
 * layer, shown beside the section's title. `id`: a prefix for the Deck's focus ids. `filter(field, entry)`: the choices
 * offered (a profile offers only what a server can name). `keepWord`: the "as it is" tile's word, or a function of the field.
 */
export function LookPickers({ catalog, look, onPick, disabled = false, keep = null, keepWord = '', base = null, inGame = {}, id = 'look', filter = null }) {
  useLanguage();
  const uid = React.useId();
  // the game's own text for a style item, when the extracted names have one (they have none for VC_ items today)
  const gameItem = (itemId) => gameName('items', String(itemId), currentLocale());
  return (
    <div className="ke-look-sections">
      {SECTIONS.map(([field, title, icon]) => {
        const value = look?.[field];
        const shown = keep?.[field] ? base?.[field] : value;
        const choices = choicesOf(catalog, field, shown ?? null, filter);
        const word = typeof keepWord === 'function' ? keepWord(field) : keepWord;
        return (
          // a plain section (ten named regions would crowd a screen reader's landmarks); its tiles are a group named by
          // the heading, and a tile shown only because the save holds it (disabled) is no arrow-key stop
          <section key={field} className="ke-look-section" data-look-field={field}>
            <header className="ke-look-head">
              <GameIcon name={icon} />
              <h3 className="k-sub" id={`${uid}-${field}`}>{t(title)}</h3>
              {shown != null && <span className="ke-look-now">{lookLabel(t, catalog, field, shown, gameItem)}</span>}
              {inGame[field] && <span className="ke-look-mod" title={t('editor.look.layerFieldHint')}>{t('editor.look.inGame', { value: inGame[field] })}</span>}
            </header>
            <div className={'ke-look-grid ' + (COLOR_FIELDS.includes(field) ? 'swatches' : field === 'preset' ? 'presets' : 'words')} data-editor-grid="" role="group" aria-labelledby={`${uid}-${field}`}>
              {keep && (
                <button type="button" className={'ke-look-tile word keep' + (keep[field] ? ' on' : '')} aria-pressed={!!keep[field]}
                  data-editor-cell="" data-deck-id={`${id}-${field}-keep`} disabled={disabled} onKeyDown={gridKey} onClick={() => onPick(field, null)}
                  title={word}>
                  <span className="ke-look-word">{word}</span>
                </button>
              )}
              {choices.map((e) => (
                <Tile key={`${e.foreign ? 'x' : ''}${e.id}`} catalog={catalog} field={field} entry={e} gameItem={gameItem}
                  on={!keep?.[field] && value === e.id} ghost={!!keep?.[field] && base?.[field] === e.id}
                  disabled={disabled} deckId={`${id}-${field}-${hexId(e.id)}`} onPick={(v) => onPick(field, v)} />
              ))}
            </div>
          </section>
        );
      })}
    </div>
  );
}

/** The labels of the look layer's fields, as Kiln clients draw them: {field: label}. */
export function layerLabels(catalog, layer) {
  const out = {};
  for (const f of layerFields(layer)) out[f] = layerLabel(t, catalog, f, layer[f]);
  return out;
}

/** The save editor's Appearance tab. */
export default function Appearance({ model, setModel }) {
  useLanguage();
  // the lists of the selected install's game build as Steam says it now (data/character-looks.json has one table per
  // build; the install record's buildId is the one from when the folder was added)
  const { game } = useGame();
  const status = useGameStatus(game?.id ?? null);
  const build = game ? currentBuild(game, status.data).build : null;
  const env = useEditorEnv();
  const running = useSession((s) => s.running);
  const disabled = readOnly(model);
  const catalog = lookCatalog(build);
  // the save checks a new look against the table these pickers show (tauri-api.js writeSave)
  React.useEffect(() => { setLookBuild(build); }, [build]);
  const look = model.look;
  if (!look) {
    return <div className="ke-main"><Banner tone="warn" title={t('editor.look.unreadable')} /></div>;
  }
  const layer = model.lookLayer;
  const inGame = layerLabels(catalog, layer);
  const pick = (field, value) => {
    if (disabled || value == null) return;
    // a preset sets every field, as the creator's preset tile does; the layer goes with it, its custom body parts too (a
    // mod's hair would hide the preset's, a new preset replaces the body): Kiln's Appearance.Set writes a look of game ids
    // with an empty layer
    const next = field === 'preset' ? withPreset(look, value, catalog) : { ...look, [field]: value };
    const lookLayer = field === 'preset' ? null : clearLayer(layer, [field]);
    setModel({ ...model, look: next, lookLayer });
  };
  const shown = overLook(look, layer);
  return (
    <div className="ke-split ke-look">
      <div className="ke-main">
        <p className="ke-note" role="note">{t('editor.look.hint')}</p>
        <LookPickers catalog={catalog} look={look} onPick={pick} disabled={disabled} inGame={inGame} id="look" />
      </div>
      <aside className="ke-insp ke-look-side" aria-label={t('editor.look.summary')}>
        <h2 className="ke-insp-name">{t('editor.tabs.appearance')}</h2>
        {running
          ? <Banner tone="warn" title={t('editor.look.closeGame')}>{t('editor.look.closeGameBody')}</Banner>
          : <p className="k-hint" role="note">{t('editor.look.closeGameBody')}</p>}
        <dl className="ke-look-sum">
          {SECTIONS.map(([field, title]) => (
            <div key={field}>
              <dt className="k-label">{t(title)}</dt>
              <dd>
                {COLOR_FIELDS.includes(field) && <Chip color={swatch(catalog, field, shown[field])} />}
                <span>{inGame[field] ?? lookLabel(t, catalog, field, shown[field])}</span>
                {inGame[field] && <span className="ke-look-mod">{t('editor.look.fromMod')}</span>}
              </dd>
            </div>
          ))}
        </dl>
        {model.lookLayerError && <p className="ke-note warn" role="note">{t('editor.look.layerUnreadable', { reason: model.lookLayerError })}</p>}
        {layer && (
          <section className="ke-look-layer" aria-label={t('editor.look.layerTitle')}>
            <h3 className="k-sub">{t('editor.look.layerTitle')}</h3>
            <p className="ke-note">{t('editor.look.layerBody')}</p>
            {layerParts(layer).length > 0 && (
              <p className="ke-note" data-testid="look-layer-parts">
                {t('editor.look.layerParts', { parts: layerParts(layer).map(([slot]) => slot).join(', ') })}
              </p>
            )}
            <Button size="s" disabled={disabled} data-deck-id="look-layer-clear" onClick={() => setModel({ ...model, lookLayer: null })}>
              {t('editor.look.layerClear')}
            </Button>
          </section>
        )}
        {!env.deck && <p className="ke-note">{t('editor.look.backupNote')}</p>}
      </aside>
    </div>
  );
}

/** The look a server character profile sets (pages/servers/characters/ProfileEditor.tsx): `value` is the profile's
 *  `appearance.set` ({data?: base64 of the captured 38 bytes, body?, preset?, ... : CharacterCatalog names; parts?,
 *  shape?: kept as they are, no tiles here}). A picked tile names that field; the "as it is" tile takes the name out, so
 *  the field stays as the capture has it (or as the joining player has it, without a capture), or as the named preset
 *  sets it. A preset tile takes the other names out, the body parts too, as the creator's preset tile resets the rest;
 *  the body shape stays. */
export function ProfileLook({ value, onChange, disabled = false }) {
  useLanguage();
  // the newest table: a profile names the creator's choices by number, and the launcher can't tell which build a server
  // (a rented or remote one too) runs; the server reads the names against its own lists
  const catalog = lookCatalog(null);
  const v = value ?? {};
  let captured = null;
  try {
    if (typeof v.data === 'string') captured = decodeLook(Uint8Array.from(atob(v.data), (c) => c.charCodeAt(0)));
  } catch { captured = null; }
  const look = {}, keep = {}, unknown = [];
  for (const f of PROFILE_FIELDS) {
    if (v[f] == null) { keep[f] = true; continue; }
    look[f] = resolveProfileName(catalog, f, v[f]);
    if (look[f] == null) unknown.push(v[f]);
  }
  const preset = look.preset ?? null;
  // what a field the profile does not name becomes: the named preset's, else the capture's (else the player's own)
  const base = preset != null ? withPreset(captured ?? {}, preset, catalog) : captured;
  const keepWord = (f) => (f !== 'preset' && preset != null ? t('servers.characters.lookFromPreset')
    : captured ? t('servers.characters.lookCaptured') : t('servers.characters.lookOwn'));
  const pick = (field, id) => {
    let next = { ...v };
    if (field === 'preset' && id != null) {
      next = typeof v.data === 'string' ? { data: v.data } : {};
      if (v.shape != null) next.shape = v.shape;
    }
    const name = id == null ? null : profileName(catalog, field, id);
    if (name == null) delete next[field]; else next[field] = name;
    onChange(next);
  };
  const named = PROFILE_FIELDS.some((f) => v[f] != null) || v.parts != null || v.shape != null;
  return (
    <div className="ke-look ke-look-profile">
      <p className="k-hint" role="note">{t(captured ? 'servers.characters.lookHintCaptured' : 'servers.characters.lookHintOwn')}</p>
      {unknown.length > 0 && <Banner tone="warn" title={t('servers.characters.lookUnknown', { names: unknown.join(', ') })} />}
      {!captured && !named && <p className="k-error-text" role="alert">{t('servers.characters.lookEmpty')}</p>}
      <LookPickers catalog={catalog} look={look} onPick={pick} disabled={disabled} keep={keep} keepWord={keepWord} base={base}
        id="profile-look" filter={(field, e) => profileName(catalog, field, e.id) != null} />
    </div>
  );
}
