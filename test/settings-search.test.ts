import { test } from 'node:test';
import assert from 'node:assert/strict';
import { matchesAll, plain, searchWords } from '../web/js/settings-search.js';

test('every word has to be there, in any order and any case', () => {
  assert.equal(matchesAll(searchWords('rank COLOUR'), 'Colour the global rank by tier'), true);
  assert.equal(matchesAll(searchWords('rank drive'), 'Colour the global rank by tier'), false);
  assert.deepEqual(searchWords('   '), []);
});

test('color finds colour, and the other way round', () => {
  assert.equal(matchesAll(searchWords('color'), 'Profile colour'), true);
  assert.equal(matchesAll(searchWords('favourite'), 'Favorite beatmaps'), true);
});

test('accents and line breaks make no difference', () => {
  assert.equal(plain('Réglages\n   du  profil'), 'reglages du profil');
  assert.equal(matchesAll(searchWords('reglages'), 'Réglages'), true);
  assert.equal(matchesAll(searchWords('設定'), '設定を検索'), true);
});
