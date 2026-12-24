import { test } from 'node:test';
import assert from 'node:assert/strict';
import { setHtml } from '../web/js/steady.js';

test('the same HTML is not written twice, so what it holds is kept', () => {
  let writes = 0;
  const el = { set innerHTML(_: string) { writes++; } };
  assert.equal(setHtml(el, '<img>'), true);
  assert.equal(setHtml(el, '<img>'), false);
  assert.equal(setHtml(el, ''), true);
  assert.equal(writes, 2);
});
