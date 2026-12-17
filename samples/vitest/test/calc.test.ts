import { existsSync, writeFileSync } from 'node:fs';
import { describe, expect, it } from 'vitest';
import { add, sub } from '../src/calc';

describe('calc', () => {
  it('adds', () => expect(add(2, 2)).toBe(4));

  // SAMPLE_FAIL names a test to fail.
  it('subtracts', () => {
    if (process.env.SAMPLE_FAIL === 'subtracts') throw new Error('asked to fail');
    expect(sub(2, 2)).toBe(0);
  });

  // SAMPLE_FLAKY_FILE makes it fail the first time it runs (the file absent) and pass after.
  it('flaky', () => {
    const file = process.env.SAMPLE_FLAKY_FILE;
    if (file && !existsSync(file)) {
      writeFileSync(file, 'ran');
      throw new Error('fails the first time');
    }
  });

  it.skip('shows a skip', () => {});
});
