import { existsSync } from 'node:fs';
import { isAbsolute, join } from 'node:path';

// A custom SDK or Git installation must be selected explicitly, never via PATH.
export function toolPath(name, override) {
  const windows = process.platform === 'win32';
  const exe = windows ? name + '.exe' : name;
  const folders = windows
    ? ['C:/Program Files/Git/cmd', 'C:/Program Files/dotnet']
    : ['/usr/bin', '/usr/local/bin', '/usr/share/dotnet', '/usr/local/share/dotnet', '/opt/homebrew/bin'];
  const sdk = name === 'dotnet' && process.env.DOTNET_ROOT
    ? join(process.env.DOTNET_ROOT, exe)
    : undefined;
  const path = override ?? sdk ?? folders.map(dir => join(dir, exe)).find(existsSync);
  if (!path || !isAbsolute(path) || !existsSync(path))
    throw new Error('Expected an absolute path to an installed ' + name + ' executable');
  return path;
}
