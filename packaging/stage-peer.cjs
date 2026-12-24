'use strict';

const { chmodSync, copyFileSync, cpSync, existsSync, mkdirSync, readdirSync, statSync } = require('node:fs');
const path = require('node:path');

const [publishDirectory] = process.argv.slice(2);
if (!publishDirectory || process.argv.length !== 3) {
  throw new Error('Usage: node packaging/stage-peer.cjs <publish-directory>');
}

const platform = `${process.platform}-${process.arch}`;
const targets = {
  'win32-x64': { executable: 'node.exe', binding: 'win32-x64-msvc' },
  'darwin-arm64': { executable: 'node', binding: 'darwin-arm64' },
  'linux-x64': { executable: 'node', binding: 'linux-x64-gnu' },
};
const target = targets[platform];
if (!target) {
  throw new Error(`Unsupported peer runtime platform: ${platform}`);
}

const source = path.join(__dirname, '..', 'native', 'peer');
const destination = path.resolve(publishDirectory, 'peer');
const executable = path.join(destination, target.executable);
mkdirSync(destination, { recursive: true });
copyFileSync(process.execPath, executable);
if (process.platform !== 'win32') {
  chmodSync(executable, 0o755);
}
for (const file of ['peer.cjs', 'bulk.cjs', 'scheduler.cjs', 'storage.cjs', 'preview.cjs', 'season.cjs', 'portmap.cjs', 'short-code.cjs']) {
  copyFileSync(path.join(source, file), path.join(destination, file));
}

for (const [name, files] of [
  ['iroh', ['index.js', 'package.json']],
  [`iroh-${target.binding}`, [`iroh.${target.binding}.node`, 'package.json']],
]) {
  const packagePath = path.join('node_modules', '@number0', name);
  const packageDestination = path.join(destination, packagePath);
  mkdirSync(packageDestination, { recursive: true });
  for (const file of files) {
    copyFileSync(path.join(source, packagePath, file), path.join(packageDestination, file));
  }
}

const sourceNodeModules = path.join(source, 'node_modules');
const destNodeModules = path.join(destination, 'node_modules');
mkdirSync(destNodeModules, { recursive: true });

if (existsSync(sourceNodeModules)) {
  for (const entry of readdirSync(sourceNodeModules)) {
    if (entry === '@number0' || entry === '.bin' || entry === '.package-lock.json') continue;
    const from = path.join(sourceNodeModules, entry);
    const to = path.join(destNodeModules, entry);
    cpSync(from, to, { recursive: true, dereference: true });
  }
}

const allowedNodeAddon = path.resolve(destNodeModules, '@number0', `iroh-${target.binding}`, `iroh.${target.binding}.node`);
function assertNoUnexpectedNativeAddons(dir) {
  for (const entry of readdirSync(dir)) {
    const full = path.join(dir, entry);
    const st = statSync(full);
    if (st.isDirectory()) {
      assertNoUnexpectedNativeAddons(full);
    } else if (entry.toLowerCase().endsWith('.node')) {
      if (path.resolve(full) !== allowedNodeAddon) {
        throw new Error(`Unexpected native addon found in staged peer dependencies: ${full}`);
      }
    }
  }
}
assertNoUnexpectedNativeAddons(destNodeModules);
