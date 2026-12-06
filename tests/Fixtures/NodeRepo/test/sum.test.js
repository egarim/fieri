'use strict';
// T-FIE-33 fixture: run by `npm test` and `node --test test/sum.test.js` from tests/Fixtures/NodeRepo.
const test = require('node:test');
const assert = require('node:assert');
const { sum } = require('../sum.js');

test('sum adds two numbers', () => {
  assert.strictEqual(sum(2, 3), 5);
});

test('sum of negatives', () => {
  assert.strictEqual(sum(-2, -3), -5);
});
