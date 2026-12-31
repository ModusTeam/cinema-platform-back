import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

test('rejects output paths before connecting to the test database', () => {
  const probe = fileURLToPath(new URL('./recovery-probe.mjs', import.meta.url));
  const result = spawnSync(process.execPath, [probe, '../unexpected.json'], {
    env: { ...process.env, CINEMA_TEST_POSTGRES_CONNECTION: '' },
    encoding: 'utf8',
  });
  assert.equal(result.status, 1);
  assert.match(result.stderr, /writes JSON to stdout/);
});
