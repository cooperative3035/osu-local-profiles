#!/usr/bin/env node
/** Build annual rank curves from Ameo's public osu!track update export. */
import { spawnSync } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const input = process.argv[2];
if (!input) {
  console.error('Usage: npm run rank:history -- <osutrack_updates_full.csv.gz>');
  process.exit(1);
}

const result = spawnSync('dotnet', [
  'run', '--project', path.join(root, 'dotnet', 'App', 'App.csproj'), '--no-launch-profile', '--',
  '--dev', 'rank-history', path.resolve(input), path.join(root, 'dotnet', 'App', 'Calc', 'rank-tables'),
], { cwd: root, stdio: 'inherit', windowsHide: true });
if (result.error) {
  console.error(result.error.message);
  process.exit(1);
}
process.exit(result.status ?? 1);
