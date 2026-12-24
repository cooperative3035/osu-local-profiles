/**
 * The page as a shared copy.
 *
 * A copy saved from Share (web/js/share-copy.js) is this same page, carrying a snapshot of
 * what the API answered. Here, that snapshot answers the page's requests in place of the app
 * -- `/api/state`, `/api/profile` cut to the lengths asked for, `/api/scores/<id>` -- so the
 * rest of the code runs unchanged: Show more, the mode tabs and View Details all work.
 * Anything that would change the profile is refused, and live updates are switched off,
 * because a copy never changes.
 *
 * An osu! account being watched (`?watch=<user id>` in the running app, roadmap 5.89) is read only
 * in the same way, with the app answering for that account (`/api/watch/<id>/`) instead of a
 * snapshot.
 *
 * main.js imports this first, so it is in place before any other code asks for anything. On the
 * app's own profiles neither applies, and this does nothing at all.
 */

const carried = typeof document === 'undefined' ? null : document.getElementById('snapshot');

/** What the shared copy carries, or null in the running app. */
export const snapshot = carried ? JSON.parse(carried.textContent) : null;

/** The osu! user id of the account being watched, or null. */
export const watching = snapshot || typeof location === 'undefined'
  ? null
  : (/^\d{1,15}$/.exec(new URLSearchParams(location.search).get('watch') ?? '')?.[0] ?? null);

/** Whether the page is read only: a shared copy, or an account being watched. */
export const isStatic = snapshot !== null || watching !== null;

/** An image the app serves, as the copy carries it -- or the address itself in the app. */
export const assetUrl = (url) => snapshot?.assets?.[url] ?? url;

const READ_ONLY = watching ? 'A watched profile is read only.' : 'This is a copy of the profile, so nothing in it can be changed.';
const PAGED = ['events', 'top', 'firsts', 'recent', 'mostPlayed', 'favorites'];

const reply = (body, status = 200) =>
  Promise.resolve(new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } }));

/**
 * One mode's profile, cut to the lengths asked for, as the server cuts it. Totals are left as
 * they were: "show more" stops when a page comes back short, which the cut already does.
 */
function profileFor(params) {
  return cut(snapshot.profiles[params.get('mode') ?? '0'] ?? snapshot.profiles['0'], params);
}

function cut(full, params) {
  const out = { ...full };
  for (const section of PAGED) {
    const asked = Number(params.get(section));
    if (Array.isArray(full[section]) && Number.isFinite(asked) && asked > 0) {
      out[section] = full[section].slice(0, asked);
    }
  }
  // A linked account's own beatmapsets (#64): each list cut to its own page, `mapped_<kind>`.
  if (Array.isArray(full.mapped)) {
    out.mapped = full.mapped.map((m) => {
      const asked = Number(params.get(`mapped_${m.kind}`));
      return Number.isFinite(asked) && asked > 0 && Array.isArray(m.items) ? { ...m, items: m.items.slice(0, asked) } : m;
    });
  }
  return out;
}

/** The app's answers for the account being watched, in place of its own profile's. */
async function watched(path, method, params, passThrough) {
  const read = method === 'GET' || method === 'HEAD';
  if (read && path === 'state') return passThrough(`/api/watch/${watching}/state`);
  if (read && path === 'profile') {
    const r = await passThrough(`/api/watch/${watching}/profile?mode=${params.get('mode') ?? '0'}`);
    return r.ok ? reply(cut(await r.json(), params)) : r;
  }
  if (method === 'POST' && path === 'watch/refresh') return passThrough(`/api/watch/${watching}/refresh?${params}`, { method });
  return reply({ error: READ_ONLY }, 403);
}

function answer(path, method, params) {
  if (method !== 'GET' && method !== 'HEAD') return reply({ error: READ_ONLY }, 403);
  if (path === 'state') return reply(snapshot.state);
  if (path === 'profile') return reply(profileFor(params));
  const score = /^scores\/(\d+)$/.exec(path);
  if (score) {
    const detail = snapshot.scores?.[score[1]];
    return detail
      ? reply(detail)
      : reply({ error: 'This copy of the profile does not include that score.' }, 404);
  }
  if (path === 'update') return reply({ available: false, blocked: null });
  return reply({ error: READ_ONLY }, 404);
}

if (isStatic) {
  document.documentElement.classList.add('static-copy');

  const passThrough = window.fetch.bind(window);
  window.fetch = (input, init = {}) => {
    const href = typeof input === 'string' ? input : input.url;
    // Only the app's own requests are answered here; osu!'s art and previews go out as usual.
    const api = /^https?:\/\//i.test(href) ? null : /(?:^|\/)api\/([^?#]*)(?:\?([^#]*))?/.exec(href);
    if (!api) return passThrough(input, init);
    const asked = [api[1], String(init.method ?? 'GET').toUpperCase(), new URLSearchParams(api[2] ?? '')];
    return watching ? watched(...asked, passThrough) : answer(...asked);
  };

  // Live updates come from the app, which is not there, or are about its own profiles.
  window.EventSource = class {
    addEventListener() {}
    removeEventListener() {}
    close() {}
  };
}
