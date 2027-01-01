import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import zlib from 'node:zlib';
import { fileURLToPath, pathToFileURL } from 'node:url';

/*
 * scripts/build-osutrack-rank-tables.mjs, which makes the past months' curves the rank calculator
 * reads (dotnet/App/Calc/RankHistory.cs).
 */

const root = path.join(path.dirname(fileURLToPath(import.meta.url)), '..');
type Point = [number, number];
const { curve, pack } = (await import(pathToFileURL(path.join(root, 'scripts', 'build-osutrack-rank-tables.mjs')).href)) as {
  curve(players: { pp: number; rank: number }[]): Point[];
  pack(curves: [string, string, number, Point[]][], generatedAt: string): Buffer;
};

test('a curve climbs from the last player to the first, and one stale rank does not dent it', () => {
  const players = Array.from({ length: 5000 }, (_, i) => ({ pp: i + 1, rank: 5000 - i }));
  // Recorded before the others moved: a far worse rank than the players around it.
  players[2500]!.rank = 4900;
  const points = curve(players);
  assert.deepEqual(points[0], [1, 5000]);
  assert.deepEqual(points.at(-1), [5000, 1]);
  assert.ok(points.length > 100 && points.length <= 402, `${points.length} points`);
  for (const [i, point] of points.slice(1).entries()) {
    assert.ok(point[0] > points[i]![0] && point[1] <= points[i]![1], `${points[i]} then ${point}`);
  }
});

test('packed steps add back up to the points they came from', () => {
  const points: Point[] = [[1.26, 9000], [250.04, 700], [12000, 1]];
  const { months } = JSON.parse(zlib.brotliDecompressSync(pack([['2014-05', 'osu', 3, points]], '2026-12-27')).toString());
  const [players, pp, rank] = months['2014-05'].osu as [number, number[], number[]];
  assert.equal(players, 3);
  const total = (steps: number[]) => steps.reduce((a, b) => a + b, 0);
  assert.equal(total(pp), 120000);
  assert.equal(-total(rank), 1);
  assert.deepEqual(pp, [13, 2487, 117500]);
});

test('the app carries every month in one small file', () => {
  const file = path.join(root, 'dotnet', 'App', 'Calc', 'rank-history.json.br');
  assert.ok(fs.statSync(file).size < 600_000);
  const { months } = JSON.parse(zlib.brotliDecompressSync(fs.readFileSync(file)).toString());
  assert.equal(Object.values(months).flatMap((m) => Object.keys(m as object)).length, 555);
});
