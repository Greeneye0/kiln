// Hearth Dusk's play mark (0.2.0-dev.33.12 Round 4): a faceted, rounded triangle, its upper face catching the hearth's
// light and its lower face in shadow, cut like the arch's diamond. Its colour is the CSS `color` (theme/newLook.css
// .k-play-glyph: warm gold on Play's molten copper); the two faces lay a light and a shade over it. Desktop Play, the
// header's Play and the Deck's Play draw it.
export function PlayGlyph({ className }: { className?: string }) {
  return (
    <svg className={className ? `k-play-glyph ${className}` : "k-play-glyph"} width="14" height="16" viewBox="0 0 14 16" aria-hidden="true" focusable="false">
      <path fill="currentColor" d="M3.3 1.7C2.5 1.2 1.5 1.8 1.5 2.7v10.6c0 .9 1 1.5 1.8 1l9.4-5.4c.7-.4.7-1.4 0-1.8Z" />
      <path className="k-play-glyph-lit" d="M3.3 1.7C2.5 1.2 1.5 1.8 1.5 2.7V8h11.7c0-.35-.17-.7-.5-.9Z" />
      <path className="k-play-glyph-shade" d="M1.5 8v5.3c0 .9 1 1.5 1.8 1l9.4-5.4c.33-.2.5-.55.5-.9Z" />
    </svg>
  );
}
