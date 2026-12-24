import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import { chartPointAt, rankChart, type ChartPoint } from '../web/js/charts.js';
import { installMessages } from '../web/js/i18n.js';

installMessages(JSON.parse(fs.readFileSync(new URL('../web/i18n/en.json', import.meta.url), 'utf8')));

function plotted(markup: string) {
  const encoded = markup.match(/data-chart-points="([^"]+)"/)?.[1];
  assert.ok(encoded, 'chart should contain its plotted points');
  return JSON.parse(
    encoded.replaceAll('&quot;', '"').replaceAll('&lt;', '<').replaceAll('&gt;', '>').replaceAll('&amp;', '&'),
  ) as { x: number; title: string }[];
}

test('global rank chart extends the earliest rank baseline back to the Created/Joined date', () => {
  const points = plotted(rankChart([
    { at: 100, rank: 500_000 },
    { at: 200, rank: 400_000 },
  ], { startAt: 0 }));

  assert.equal(points[0]!.x, 0);
  assert.equal(points[1]!.x, 50);
  assert.equal(points.at(-1)?.x, 100);
});

test('the rank baseline tooltip is localized while keeping its strong emphasis', () => {
  const points = plotted(rankChart([
    { at: 100, rank: 500_000 },
    { at: 200, rank: 400_000 },
  ], { startAt: 0 }));

  assert.equal(points[0]!.title, '<strong>Before recorded rank history</strong>');
});

test('global rank chart never crops rank samples when the supplied start date is later', () => {
  const points = plotted(rankChart([
    { at: 100, rank: 500_000 },
    { at: 200, rank: 400_000 },
  ], { startAt: 150 }));

  assert.equal(points[0]!.x, 0);
  assert.equal(points.at(-1)?.x, 100);
});

const DAY = 86_400_000;

function path(markup: string) {
  return (markup.match(/class="chart__line" d="([^"]+)"/)?.[1] ?? '').split(/[ML]/).filter(Boolean).map((p) => p.trim().split(' ').map(Number));
}

test('the line stays level over days without plays and carries on to today', () => {
  const markup = rankChart([
    { at: 0, rank: 500_000 },
    { at: 5 * DAY, rank: 400_000 },
  ], { endAt: 10 * DAY + 1234 });

  const line = path(markup);
  assert.deepEqual(line.map(([x]) => x), [0, 40, 50, 100]);
  assert.equal(line[0]![1], line[1]![1], 'level until the day before the next point');
  assert.equal(line[2]![1], line[3]![1], 'level from the last play to today');
});

test('a day without plays reads the rank it still held', () => {
  const markup = rankChart([
    { at: 0, rank: 500_000 },
    { at: 5 * DAY, rank: 400_000 },
  ], { endAt: 10 * DAY });
  const points = plotted(markup) as unknown as ChartPoint[];

  assert.match(chartPointAt(points, [0, 10 * DAY], 31).title, /500,000/);
  assert.equal(chartPointAt(points, [0, 10 * DAY], 31).x, 30);
  assert.match(chartPointAt(points, [0, 10 * DAY], 99).title, /400,000/);
  assert.equal(chartPointAt(points, [0, 10 * DAY], 99).x, 100);
});

test('one day of plays still draws a line, today or carried on', () => {
  assert.equal(path(rankChart([{ at: 3 * DAY, rank: 9 }], { endAt: 3 * DAY })).at(-1)![0], 100);
  assert.equal(path(rankChart([{ at: 3 * DAY, rank: 9 }], { endAt: 8 * DAY })).at(-1)![0], 100);
});
