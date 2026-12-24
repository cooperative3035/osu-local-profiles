/**
 * Redrawing the page without moving what is being looked at.
 *
 * Every new score, favourite or return to the tab redraws the whole profile. An image in a redrawn
 * me! is no height at all until it loads again, and one far off screen waits to be scrolled to
 * (`loading="lazy"`), so the page got shorter above the reader and they landed somewhere else.
 */

const drawn = new WeakMap();

/** Set an element's HTML, unless that is what was last set: its images, focus and players are kept. */
export function setHtml(el, html) {
  if (drawn.get(el) === html) return false;
  el.innerHTML = html;
  drawn.set(el, html);
  return true;
}

/** The first of these still on screen, top down: a beatmap card, or failing one, its section. */
const KEYS = ['data-set-id', 'data-score-id'];

function anchor(root) {
  const section = [...root.querySelectorAll('.page-extra')].find((s) => {
    const r = s.getBoundingClientRect();
    return r.height > 0 && r.bottom > 0;
  });
  // Above the first section there is nothing to hold: the header stays where it is.
  if (!section?.id || section.getBoundingClientRect().top > 0) return null;
  for (const el of section.querySelectorAll(KEYS.map((k) => `[${k}]`).join())) {
    const r = el.getBoundingClientRect();
    if (r.height === 0 || r.bottom <= 0) continue;
    if (r.top > innerHeight) break;
    const key = KEYS.find((k) => el.hasAttribute(k));
    return { selector: `#${section.id} [${key}="${el.getAttribute(key)}"]`, section: section.id, top: r.top };
  }
  return { selector: `#${section.id}`, section: section.id, top: section.getBoundingClientRect().top };
}

/** Note what is at the top of the window; call the answer after a redraw to put it back there. */
export function holdScroll(root = document) {
  const held = scrollY > 0 ? anchor(root) : null;
  return () => {
    const el = held && root.querySelector(held.selector);
    if (!el) return;
    const moved = el.getBoundingClientRect().top - held.top;
    if (Math.abs(moved) > 1) scrollBy({ top: moved, behavior: 'instant' });
  };
}
