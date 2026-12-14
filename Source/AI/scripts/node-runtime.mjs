import fs from 'node:fs/promises';
import path from 'node:path';
import { createHash } from 'node:crypto';

const layouts = {
  'win-x64': { executable: 'node.exe', license: 'LICENSE', download: true },
  'linux-x64': { executable: 'node', license: '../LICENSE', mode: 0o755 },
};
const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');

// Assemble the pinned runtime for local products too, not only release archives.
export async function bundleNode(root, output, platform = process.platform === 'win32' ? 'win-x64' : undefined) {
  if (!platform) return;
  const pin = JSON.parse(await fs.readFile(path.join(root, 'node-runtime.json'), 'utf8'));
  const layout = layouts[platform];
  const expected = pin.platforms?.[platform]?.sha256;
  if (!layout || !/^[a-f0-9]{64}$/.test(expected ?? '')) throw Error('Missing or invalid Node pin for ' + platform);
  const currentPlatform = process.platform === 'win32' ? `win-${process.arch}` : `${process.platform}-${process.arch}`;
  const incompatible = () => Error(`Use the pinned official Node ${pin.version} installation for ${platform}.`);
  if (!layout.download && (currentPlatform !== platform || process.version !== pin.version)) throw incompatible();

  const target = path.join(output, 'node');
  const executable = path.join(target, layout.executable);
  if (layout.download) {
    const installed = await fs.readFile(executable).catch(error => {
      if (error.code !== 'ENOENT') throw error; return null;
    });
    if (installed && sha256(installed) === expected && await fs.stat(path.join(target, 'LICENSE')).catch(() => null)) return;
  }
  const source = await fs.realpath(process.execPath);
  let bytes = await fs.readFile(source);
  let license;
  if (sha256(bytes) === expected) {
    license = await fs.readFile(path.resolve(path.dirname(source), layout.license));
  } else {
    if (!layout.download) throw incompatible();
    const download = async suffix => {
      const response = await fetch(`https://nodejs.org/dist/${pin.version}/${suffix}`, { signal: AbortSignal.timeout(120000) });
      if (!response.ok) throw Error('Pinned Node download failed: ' + response.status);
      return Buffer.from(await response.arrayBuffer());
    };
    bytes = await download(`${platform}/${layout.executable}`);
    if (sha256(bytes) !== expected) throw Error('Pinned Node hash mismatch');
    license = await download('LICENSE');
  }
  await fs.mkdir(target, { recursive: true });
  await fs.writeFile(executable, bytes);
  if (layout.mode) await fs.chmod(executable, layout.mode);
  await fs.writeFile(path.join(target, 'LICENSE'), license);
}
