// Regenerate the Windows Service assets with Chromium/Edge. Not needed by normal builds.
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { tmpdir } from 'node:os';

const [browser, output = fileURLToPath(new URL('../apps/windows/Storage.Service/Assets/', import.meta.url))] = process.argv.slice(2);
if (!browser) throw Error('Usage: node scripts/generate-clover-windows-icons.mjs CHROMIUM_EXECUTABLE [OUTPUT_DIRECTORY]');
const source = readFileSync(new URL('../apps/windows/Storage.Service/Assets/Clover.svg', import.meta.url));
const sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];
const scratch = mkdtempSync(join(tmpdir(), 'clover-icon-'));
try {
    const page = join(scratch, 'icon.html');
    writeFileSync(page, `<!doctype html><output></output><script>
const img = new Image();
img.onload = () => {
    document.querySelector('output').textContent = JSON.stringify(${JSON.stringify(sizes)}.map(size => {
        const c = document.createElement('canvas'); c.width = c.height = size;
        c.getContext('2d').drawImage(img, 0, 0, size, size);
        return c.toDataURL('image/png').split(',')[1];
    }));
};
img.src = 'data:image/svg+xml;base64,${source.toString('base64')}';
</script>`);
    const html = execFileSync(browser, ['--headless', '--disable-gpu', '--no-first-run', `--user-data-dir=${join(scratch, 'profile')}`, '--virtual-time-budget=1500', '--dump-dom', pathToFileURL(page).href], { encoding: 'utf8', timeout: 30000 });
    const images = JSON.parse(html.match(/<output>(\[[^<]+\])<\/output>/)?.[1] ?? '[]').map(png => Buffer.from(png, 'base64'));
    if (images.length !== sizes.length) throw Error('Chromium did not render all Clover icon sizes');
    const directory = Buffer.alloc(6 + sizes.length * 16);
    directory.writeUInt16LE(1, 2);
    directory.writeUInt16LE(sizes.length, 4);
    let position = directory.length;
    for (const [index, size] of sizes.entries()) {
        const at = 6 + index * 16, png = images[index];
        if (png.readUInt32BE(16) !== size || png.readUInt32BE(20) !== size) throw Error(`Invalid ${size}px frame`);
        directory[at] = directory[at + 1] = size % 256;
        directory.writeUInt16LE(1, at + 4);
        directory.writeUInt16LE(32, at + 6);
        directory.writeUInt32LE(png.length, at + 8);
        directory.writeUInt32LE(position, at + 12);
        position += png.length;
    }
    mkdirSync(output, { recursive: true });
    writeFileSync(join(output, 'Clover.ico'), Buffer.concat([directory, ...images]));
    writeFileSync(join(output, 'Clover.png'), images.at(-1));
    console.log(`Generated Clover PNG and ICO (${sizes.join(', ')}px).`);
} finally {
    rmSync(scratch, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
}
