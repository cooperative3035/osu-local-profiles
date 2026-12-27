/**
 * osu-web's default tooltip (`core-legacy/tooltip-default.coffee`, `tooltip-default.less`): a
 * small dark label above whatever the pointer is over, centred on it, with a 10x8 tip pointing
 * down at it. osu-web turns every `title` into one; here an element asks for one with
 * `data-tooltip`, which keeps the browser's own tooltip from appearing beside it.
 *
 * Shown at once on hover or keyboard focus, as osu-web's is (`show: { event, ready: true }`), and
 * gone on leaving or clicking (`hide: { event: 'click mouseleave' }`). One label for the page.
 */

const TIP = 8;
const EDGE = 8;

let label = null;
let anchor = null;
const starParts = new Map();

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
  const text = target.dataset.tooltip;
  if (!text) return;
  const el = element();
  anchor = target;
  el.textContent = text;
  el.hidden = false;
  position(target);
}

async function showStarBreakdown(target) {
  const key = target.dataset.starMap
    ? `/api/beatmaps/${target.dataset.starMap}/star-parts`
    : `/api/scores/${target.dataset.starScore}/star-parts${target.dataset.starNomod ? '?nomod=1' : ''}`;
  const el = element();
  anchor = target;
  el.textContent = 'Loading star breakdown…';
  el.hidden = false;
  position(target);
  if (!starParts.has(key)) {
    starParts.set(key, fetch(key)
      .then((r) => r.ok ? r.json() : null).catch(() => null));
  }
  const parts = await starParts.get(key);
  if (anchor !== target) return;
  if (!Number.isFinite(parts?.aim) || !Number.isFinite(parts?.speed)) {
    hideTooltip();
    return;
  }
  // The values are numbers from the difficulty calculator.
  el.innerHTML = `<div class="star-breakdown"><strong>Star rating breakdown</strong>
    <div><span>Aim SR</span><b>${parts.aim.toFixed(2)}★</b></div>
    <div><span>Speed SR</span><b>${parts.speed.toFixed(2)}★</b></div></div>`;
  position(target);
}

export function hideTooltip() {
  anchor = null;
  if (label) label.hidden = true;
}

document.addEventListener('mouseover', (e) => {
  const target = e.target.closest?.('[data-star-score], [data-star-map], [data-tooltip]');
  if (target === anchor) return;
  if (target?.dataset.starScore || target?.dataset.starMap) showStarBreakdown(target);
  else if (target) showTooltip(target);
  else if (anchor) hideTooltip();
});
document.addEventListener('focusin', (e) => {
  const target = e.target.closest?.('[data-star-score], [data-star-map], [data-tooltip]');
  if (target?.dataset.starScore || target?.dataset.starMap) showStarBreakdown(target);
  else if (target) showTooltip(target);
});
document.addEventListener('focusout', hideTooltip);
document.addEventListener('click', hideTooltip, true);
window.addEventListener('scroll', hideTooltip, { passive: true });
