import { test } from 'node:test';
import assert from 'node:assert/strict';
import { toolPath } from './tool-path.mjs';

test('test runners never select a tool from the working directory or PATH', () => {
  for (const name of ['git', 'dotnet']) {
    assert.throws(() => toolPath(name, './local'), /absolute/);
    assert.throws(() => toolPath(name, name), /absolute/);
    assert.equal(toolPath(name, process.execPath), process.execPath);
  }
});
