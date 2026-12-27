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
const groups = ['Beatmap Challenge Packs', 'Beatmap Packs', 'Beatmap Spotlights', 'Hush-Hush', 'Hush-Hush (Expert)'];
const medals = achievements.filter(a => groups.includes(a.grouping)).map(a => ({
  id: a.id, slug: a.slug, name: a.name, description: a.description, icon: a.icon_url,
  grouping: a.grouping, mode: a.mode === null ? null : ['osu', 'taiko', 'fruits', 'mania'].indexOf(a.mode),
  packs: [],
}));
// The profile payload uses ruleset names for mode-specific medals.
for (const medal of medals) {
  const original = achievements.find(a => a.slug === medal.slug);
  medal.mode = typeof original.mode === 'number' ? original.mode :
    original.mode == null ? null : ['osu', 'taiko', 'fruits', 'mania'].indexOf(original.mode);
  if (medal.mode === -1) throw new Error(`Unknown mode for ${medal.slug}`);
}
const wiki = 'https://raw.githubusercontent.com/ppy/osu-wiki/master/wiki/Medals/Unlock_requirements';
// The wiki table ends at April 2018. These later pack IDs are listed by
// https://osekai.net/medals/api/medals.php in the PackID field, in ruleset order.
const seasonalSpotlights = {
  'Summer 2018 Beatmap Spotlights': [1508, 1509, 1510, 1511],
  'Fall 2018 Beatmap Spotlights': [1548, 1549, 1550, 1551],
  'Winter 2019 Beatmap Spotlights': [1623, 1624, 1625, 1626],
  'Spring 2019 Beatmap Spotlights': [1670, 1671, 1672, 1673],
  'Summer 2019 Beatmap Spotlights': [1722, 1723, 1724, 1725],
  'Autumn 2019 Beatmap Spotlights': [1798, 1799, 1800, 1801],
  'Winter 2020 Beatmap Spotlights': [1896, 1897, 1898, 1899],
  'Autumn 2026 Beatmap Spotlights': ['R346', 'R345', 'R344', 'R343'],
};
for (const [file, group] of [['Beatmap_packs', groups[1]], ['Beatmap_spotlights', groups[2]], ['Beatmap_challenge_packs', groups[0]]]) {
  const markdown = await read(`${wiki}/${file}/en.md`, `${file}.md`);
  for (const medal of medals.filter(m => m.grouping === group)) {
    const line = markdown.split('\n').find(l => l.split('|')[1]?.trim().replaceAll('\\', '') === medal.name);
    if (!line && !seasonalSpotlights[medal.name]) throw new Error(`No wiki pack reference for ${medal.name}`);
    const links = line ? [...line.matchAll(/(?:\[([^\]]+)\]\()?https:\/\/osu\.ppy\.sh\/beatmaps\/packs\/([A-Z]*\d+)/gi)]
      : seasonalSpotlights[medal.name].map((code, mode) => [null, ['osu!', 'osu!taiko', 'osu!catch', 'osu!mania'][mode], String(code)]);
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
await fs.writeFile(out, JSON.stringify({ source: 'osu! public achievement and pack pages; ppy/osu-wiki medal requirements', medals }, null, 2) + '\n');
