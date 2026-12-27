/**
 * osu-web's default tooltip (`core-legacy/tooltip-default.coffee`, `tooltip-default.less`): a
 * small dark label above whatever the pointer is over, centred on it, with a 10x8 tip pointing
 * down at it. osu-web turns every `title` into one; here an element asks for one with
 * `data-tooltip`, which keeps the browser's own tooltip from appearing beside it.
 *
 * Shown at once on hover or keyboard focus, as osu-web's is (`show: { event, ready: true }`), and
 * gone on leaving or clicking (`hide: { event: 'click mouseleave' }`). One label for the page.
 *
 * `data-star-parts` names where the app works out the parts of a star rating, listed under the
 * tooltip's text once they come. With no app to ask, as in a shared copy, the text stands alone.
 */
import { t } from './i18n.js';
import { isStatic } from './static-mode.js';


const TIP = 8;
const EDGE = 8;

let label = null;
let anchor = null;

function element() {
  if (label === null) {
    label = document.createElement('div');
    label.className = 'tooltip-default';
    label.setAttribute('role', 'tooltip');
    label.hidden = true;
    document.body.append(label);
  }
  return label;
}

/** Above the anchor and centred on it, kept inside the window; below when there is no room above. */
function position(target) {
  const el = element();
  const box = target.getBoundingClientRect();
  const centre = box.left + box.width / 2;
  const left = Math.max(EDGE, Math.min(centre - el.offsetWidth / 2, window.innerWidth - el.offsetWidth - EDGE));
  const below = target.dataset.tooltipPlacement === 'bottom' || box.top - el.offsetHeight - TIP < EDGE;
  el.style.left = `${left}px`;
  el.style.top = `${below ? box.bottom + TIP : box.top - el.offsetHeight - TIP}px`;
  el.style.setProperty('--tip-x', `${centre - left}px`);
  el.classList.toggle('tooltip-default--below', below);
}

export function showTooltip(target) {
  const { tooltip, starParts } = target.dataset;
  if (!tooltip && !starParts) return;
  anchor = target;
  const el = element();
  el.hidden = !tooltip;
  if (tooltip) {
    el.textContent = tooltip;
    position(target);
  }
  if (starParts && !isStatic) void showStarParts(target);
}

const STAR_PARTS = {
  aim: () => t('starParts.aim'),
  speed: () => t('starParts.speed'),
  reading: () => t('starParts.reading'),
  flashlight: () => t('starParts.flashlight'),
};

async function showStarParts(target) {
  const { tooltip, starParts } = target.dataset;
  const parts = await fetch(starParts).then((r) => (r.ok ? r.json() : null)).catch(() => null);
  if (parts === null || anchor !== target) return;
  const el = element();
  // The values are numbers from osu!'s calculator, and the words the app's own.
  el.innerHTML = `<div class="star-parts"><strong class="star-parts__title"></strong>${Object.entries(STAR_PARTS)
    .filter(([part]) => Number.isFinite(parts[part]))
    .map(([part, name]) => `<div class="star-parts__part"><span>${name()}</span><b>${parts[part].toFixed(2)}★</b></div>`)
    .join('')}</div>`;
  el.querySelector('.star-parts__title').textContent = tooltip || t('ppCalc.statStars');
  el.hidden = false;
  position(target);
}

export function hideTooltip() {
  anchor = null;
  if (label) label.hidden = true;
}

const TARGET = '[data-tooltip], [data-star-parts]';

document.addEventListener('mouseover', (e) => {
  const target = e.target.closest?.(TARGET) ?? null;
  if (target === anchor) return;
  if (anchor) hideTooltip();
  if (target) showTooltip(target);
});
document.addEventListener('focusin', (e) => {
  // A difficulty's link is the tab stop for the star rating inside it.
  const target = e.target.closest?.(TARGET) ?? e.target.querySelector?.(':scope > [data-star-parts]');
  if (target) showTooltip(target);
});
document.addEventListener('focusout', hideTooltip);
document.addEventListener('click', hideTooltip, true);
window.addEventListener('scroll', hideTooltip, { passive: true });
