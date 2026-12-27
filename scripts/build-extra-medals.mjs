/**
 * Refresh the offline medal catalogue from osu!'s public metadata and the wiki's
 * pack links. Run manually with `node scripts/build-extra-medals.mjs`.
 * The cache makes interrupted downloads resumable. Pass --refresh to replace cached
 * metadata. No beatmap files are fetched.
 */
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const cache = path.join(os.tmpdir(), 'osu-local-profiles-medal-metadata');
await fs.mkdir(cache, { recursive: true });
const refresh = process.argv.includes('--refresh');
const fresh = new Set();
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
let lastOsu = 0;
async function read(url, key) {
  const file = path.join(cache, key);
  if (!refresh || fresh.has(file)) {
    try { return await fs.readFile(file, 'utf8'); } catch (e) { if (e.code !== 'ENOENT') throw e; }
  }
  if (url.startsWith('https://osu.ppy.sh/')) {
    await delay(Math.max(0, 2500 - (Date.now() - lastOsu)));
    lastOsu = Date.now();
  }
  let response = await fetch(url);
  for (let attempt = 0; response.status === 429 && attempt < 6; attempt++) {
    const seconds = Number(response.headers.get('retry-after')) || 60 * (attempt + 1);
    console.log(`Rate limited, waiting ${seconds}s`);
    await delay(seconds * 1000);
    response = await fetch(url);
  }
  if (!response.ok) throw new Error(`${url}: ${response.status}`);
  const body = await response.text();
  await fs.writeFile(file, body);
  fresh.add(file);
  return body;
}
const decode = s => s.replaceAll('&quot;', '"').replaceAll('&#039;', "'")
  .replaceAll('&lt;', '<').replaceAll('&gt;', '>').replaceAll('&amp;', '&');
const html = await read('https://osu.ppy.sh/users/peppy', 'profile.html');
const achievements = JSON.parse(decode(/data-initial-data="([^"]*)"/.exec(html)[1])).achievements;
const MODES = ['osu', 'taiko', 'fruits', 'mania'];
/** A medal's mode as the profile page gives it, by number or by name; null for one every mode has. */
function modeOf({ slug, mode }) {
  if (mode == null || typeof mode === 'number') return mode ?? null;
  if (!MODES.includes(mode)) throw new Error(`Unknown mode for ${slug}`);
  return MODES.indexOf(mode);
}
const groups = ['Beatmap Challenge Packs', 'Beatmap Packs', 'Beatmap Spotlights', 'Hush-Hush', 'Hush-Hush (Expert)'];
const medals = achievements.filter(a => groups.includes(a.grouping)).map(a => ({
  id: a.id, slug: a.slug, name: a.name, description: a.description, icon: a.icon_url,
  // Within a group, every `ordering` is a row of its own on osu!'s page.
  grouping: a.grouping, ordering: a.ordering, mode: modeOf(a),
  packs: [],
}));
const wiki = 'https://raw.githubusercontent.com/ppy/osu-wiki/master/wiki/Medals/Unlock_requirements';
/** The seasonal ones have a page of their own on the wiki. */
const PAGES = [
  ['Beatmap_packs', groups[1]],
  ['Beatmap_spotlights', groups[2]],
  ['Seasonal_spotlights', groups[2]],
  ['Beatmap_challenge_packs', groups[0]],
];
for (const [file, group] of PAGES) {
  const markdown = await read(`${wiki}/${file}/en.md`, `${file}.md`);
  for (const medal of medals.filter(m => m.grouping === group)) {
    const line = markdown.split('\n').find(l => l.split('|')[1]?.trim().replaceAll('\\', '') === medal.name);
    if (!line) continue;
    const links = [...line.matchAll(/(?:\[([^\]]+)\]\()?https:\/\/osu\.ppy\.sh\/beatmaps\/packs\/([A-Z]*\d+)/gi)];
    if (!links.length) throw new Error(`No pack links for ${medal.name}`);
    for (const [, label, code] of links) {
      const packHtml = await read(`https://osu.ppy.sh/beatmaps/packs/${code}`, `pack-${code}.html`);
      const ids = [...new Set([...packHtml.matchAll(/class="beatmap-pack-items__link"|https:\/\/osu\.ppy\.sh\/beatmapsets\/(\d+)" class="beatmap-pack-items__link"/g)]
        .map(m => Number(m[1])).filter(Boolean))];
      if (!ids.length) throw new Error(`Empty pack ${code}`);
      const modes = [...(label ?? '').matchAll(/osu!(taiko|catch|mania)?/g)]
        .map(m => ({ taiko: 1, catch: 2, mania: 3 })[m[1]] ?? 0);
      if (!modes.length) {
        const native = [...new Set([...packHtml.matchAll(/fa-extra-mode-([\w-]+) beatmap-pack-items__icon/g)]
          .map(m => ({ osu: 0, taiko: 1, fruits: 2, mania: 3 })[m[1]]))];
        if (native.length !== 1 || native[0] === undefined)
          throw new Error(`Pack ${code} needs explicit ruleset handling: ${native}`);
        modes.push(native[0]);
      }
      const mode = modes[0];
      const pack = { code, mode, sets: ids };
      if (group === groups[0]) {
        // Challenge packs require the hardest osu! difficulty of each set.
        pack.difficulties = {};
        for (const id of ids) {
          const page = await read(`https://osu.ppy.sh/beatmapsets/${id}`, `set-${id}.html`);
          const match = /<script id="json-beatmapset"[^>]*>\s*([\s\S]*?)\s*<\/script>/.exec(page);
          if (!match) throw new Error(`No beatmapset data for ${id}`);
          const maps = JSON.parse(match[1]).beatmaps.filter(b => b.mode === 'osu');
          if (!maps.length) throw new Error(`No osu! difficulty for ${id}`);
          pack.difficulties[id] = maps.sort((a, b) => b.difficulty_rating - a.difficulty_rating || b.id - a.id)[0].id;
        }
      }
      for (const ruleset of modes) medal.packs.push({ ...pack, mode: ruleset });
      console.log(`${medal.name}: ${code} (${ids.length})`);
    }
  }
}
const out = path.join(root, 'dotnet/App/Calc/extra-medals.json');
const missing = medals.filter(m => !m.grouping.startsWith('Hush-Hush') && m.packs.length === 0);
if (missing.length) throw new Error(`No wiki pack reference for ${missing.map(m => m.name).join(', ')}`);
const source = 'osu! public achievement and pack pages; ppy/osu-wiki medal requirements';
// One medal to a line: small, and a refresh still shows which medals it changed.
await fs.writeFile(out, `{"source":${JSON.stringify(source)},"medals":[\n${medals.map(m => JSON.stringify(m)).join(',\n')}\n]}\n`);
