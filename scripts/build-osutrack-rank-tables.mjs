#!/usr/bin/env node
/**
 * The old global rank curves the rank calculator offers, from Ameo's public osu!track update
 * export (https://i.ameo.link/osutrack_updates_full.csv.gz, linked by
 * https://cprimozic.ameo.dev/blog/osu-statistics-1/): for every month and mode, the newest pp and
 * rank of each player osu!track saw that month, thinned to a curve.
 *
 *   npm run rank:history -- <osutrack_updates_full.csv.gz>
 *
 * Writes dotnet/App/Calc/rank-history.json.br, which dotnet/App/Calc/RankHistory.cs reads:
 * `{ source, generatedAt, months: { "2014-05": { osu: [players, pp steps, rank steps] } } }`, the
 * pp in tenths, each step from the point before it, from 0 pp and from rank 0 down.
 */
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import readline from 'node:readline';
import { DatabaseSync } from 'node:sqlite';
import { fileURLToPath, pathToFileURL } from 'node:url';
import zlib from 'node:zlib';

const SOURCE = 'https://i.ameo.link/osutrack_updates_full.csv.gz';
const MODES = ['osu', 'taiko', 'catch', 'mania'];
const SAMPLES = 400;
/** Fewer players than this in a month is no curve. */
const FEWEST = 100;

/** A month's pp-to-rank points, from its players ordered by pp: one for each step of log(rank). */
export function curve(players) {
  // One rank for each pp, the best anyone had with it.
  const byPp = [];
  for (const { pp, rank } of players) {
    const last = byPp.at(-1);
    if (last?.[0] === pp) last[1] = Math.min(last[1], rank);
    else byPp.push([pp, rank]);
  }
  let worst = -Infinity;
  let best = Infinity;
  for (const { rank } of players) {
    worst = Math.max(worst, rank);
    best = Math.min(best, rank);
  }
  const low = Math.log(worst);
  const span = Math.log(best) - low || 1;
  const kept = new Map();
  let seen = Infinity;
  const points = byPp.map(([pp, rank]) => [pp, (seen = Math.min(seen, rank))]);
  for (const point of points) kept.set(Math.round(((low - Math.log(point[1])) / -span) * (SAMPLES - 1)), point);
  return [...new Set([points[0], ...kept.values(), points.at(-1)])].sort((a, b) => a[0] - b[0]);
}

/** The file the app carries: `[month, mode, players, points]` rows, stepped and compressed. */
export function pack(curves, generatedAt) {
  const months = {};
  for (const [month, mode, players, points] of curves) {
    let [pp, rank] = [0, 0];
    const steps = [[], []];
    for (const point of points) {
      const tenths = Math.round(point[0] * 10);
      steps[0].push(tenths - pp);
      steps[1].push(rank - point[1]);
      [pp, rank] = [tenths, point[1]];
    }
    (months[month] ??= {})[mode] = [players, ...steps];
  }
  return zlib.brotliCompressSync(JSON.stringify({ source: SOURCE, generatedAt, months }), {
    params: { [zlib.constants.BROTLI_PARAM_QUALITY]: 11, [zlib.constants.BROTLI_PARAM_LGWIN]: 24 },
  });
}

async function readExport(file, db) {
  const insert = db.prepare(`INSERT INTO updates (month, mode, player, at, pp, rank) VALUES (?, ?, ?, ?, ?, ?)
    ON CONFLICT (month, mode, player) DO UPDATE SET at = excluded.at, pp = excluded.pp, rank = excluded.rank
    WHERE excluded.at > updates.at`);
  let columns = null;
  let last = '';
  try {
    const input = fs.createReadStream(file).pipe(zlib.createGunzip());
    for await (const line of readline.createInterface({ input, crlfDelay: Infinity })) {
      const fields = line.split(',');
      if (columns === null) {
        columns = Object.fromEntries(fields.map((name, i) => [name, i]));
        for (const name of ['timestamp', 'mode', 'user', 'pp_raw', 'pp_rank']) {
          if (!(name in columns)) throw new Error(`the export has no ${name} column`);
        }
        continue;
      }
      const at = fields[columns.timestamp] ?? '';
      const mode = Number(fields[columns.mode]);
      const player = fields[columns.user];
      const pp = Number(fields[columns.pp_raw]);
      const rank = Number(fields[columns.pp_rank]);
      if (!/^\d{4}-\d{2}/.test(at) || !MODES[mode] || !player || !(pp > 0 && pp < Infinity) || !(rank > 0 && rank < Infinity)) continue;
      last = at.slice(0, 7);
      insert.run(last, mode, player, at, pp, rank);
    }
  } catch (e) {
    // The public export ends mid-row; everything before that is good.
    if (e.code !== 'Z_BUF_ERROR' || last === '') throw e;
    console.warn(`The export is cut off in ${last}.`);
  }
}

async function main(file) {
  if (!file) {
    console.error('Usage: npm run rank:history -- <osutrack_updates_full.csv.gz>');
    process.exit(1);
  }
  const temp = fs.mkdtempSync(path.join(os.tmpdir(), 'osu-local-profiles-ranks-'));
  const db = new DatabaseSync(path.join(temp, 'updates.sqlite'));
  try {
    db.exec(`PRAGMA journal_mode = OFF; PRAGMA synchronous = OFF;
      CREATE TABLE updates (month TEXT, mode INTEGER, player TEXT, at TEXT, pp REAL, rank REAL, PRIMARY KEY (month, mode, player)) WITHOUT ROWID;
      BEGIN`);
    await readExport(file, db);
    db.exec('COMMIT');
    const curves = [];
    const players = db.prepare('SELECT pp, rank FROM updates WHERE month = ? AND mode = ? ORDER BY pp, rank DESC');
    for (const { month, mode, n } of db.prepare('SELECT month, mode, COUNT(*) AS n FROM updates GROUP BY month, mode ORDER BY month, mode').all()) {
      if (n < FEWEST) console.log(`${month} ${MODES[mode]}: only ${n} players, left out`);
      else curves.push([month, MODES[mode], n, curve(players.all(month, mode))]);
    }
    const out = path.join(path.dirname(fileURLToPath(import.meta.url)), '..', 'dotnet', 'App', 'Calc', 'rank-history.json.br');
    const packed = pack(curves, new Date().toISOString().slice(0, 10));
    fs.writeFileSync(out, packed);
    console.log(`${curves.length} curves, ${Math.round(packed.length / 1024)} KB`);
  } finally {
    db.close();
    fs.rmSync(temp, { recursive: true, force: true });
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) await main(process.argv[2]);
