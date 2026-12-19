// Command line front end for tests: node web/convert/node.mjs input.ply output.rigs [scale] [--workers N] [--collider TRIANGLES] [--area SIZE] [--legacy] [--full-harmonics]
import {open, rm} from 'node:fs/promises';
import {Worker} from 'node:worker_threads';
import {basename} from 'node:path';
import {openSource} from './source.mjs';
import {convert} from './pack.mjs';
import {runTask} from './core.mjs';

export function nodePool(size) {
  if (!size) return {size: 1, run: task => runTask(task), tell: task => runTask(task), close() {}};
  const code = `import {parentPort} from 'node:worker_threads';import {runTask} from ${JSON.stringify(new URL('./core.mjs', import.meta.url).href)};
parentPort.on('message',async m=>{try{const r=await runTask(m);if(!r)return;const t=[];if(r.rows)t.push(r.rows.buffer);if(r.solid)t.push(r.solid.buffer);parentPort.postMessage({ok:r},t)}catch(e){parentPort.postMessage({error:String(e.stack||e)})}});`;
  const idle = [], queue = [], all = [];
  for (let i = 0; i < size; i++) { const w = new Worker(code, {eval: true, type: 'module'}); all.push(w); idle.push(w); }
  const pump = () => {
    while (idle.length && queue.length) {
      const w = idle.pop(), {task, transfer, resolve, reject} = queue.shift();
      w.once('message', m => { idle.push(w); pump(); m.error ? reject(new Error(m.error)) : resolve(m.ok); });
      w.postMessage(task, transfer);
    }
  };
  return {size, run: (task, transfer = []) => new Promise((resolve, reject) => { queue.push({task, transfer, resolve, reject}); pump(); }),
    tell: async task => { all.forEach(w => w.postMessage(task)); },
    close() { all.forEach(w => w.terminate()); }};
}

async function main() {
  const args = process.argv.slice(2), take = (name, or) => { const i = args.indexOf(name); return i >= 0 ? Number(args.splice(i, 2)[1]) : or; };
  const workers = take('--workers', 4), triangles = take('--collider', 0), area = take('--area', 0);
  const flag = name => { const i = args.indexOf(name); if (i >= 0) args.splice(i, 1); return i >= 0; };
  const legacy = flag('--legacy'), whole = flag('--full-harmonics');
  const [input, output, scale = '1'] = args;
  const fh = await open(input, 'r'), size = (await fh.stat()).size;
  const reader = async (offset, length) => { const b = Buffer.allocUnsafe(length); await fh.read(b, 0, length, offset); return new Uint8Array(b.buffer, b.byteOffset, length); };
  const mint = /\.mint$/i.test(input);
  const src = mint ? null : await openSource(basename(input), size, reader);
  if (!src && !mint) throw new Error('This file needs SplatTransform first.');
  const out = await open(output, 'w'), tempPath = output + '.pages', tmp = await open(tempPath, 'w+');
  let tempSize = 0;
  const temp = {get size() { return tempSize; }, async write(b) { await tmp.write(b); tempSize += b.length; },
    async *chunks() { const b = Buffer.allocUnsafe(1 << 22); for (let at = 0; at < tempSize;) { const {bytesRead} = await tmp.read(b, 0, b.length, at); at += bytesRead; yield new Uint8Array(b.buffer, b.byteOffset, bytesRead); } }};
  const sink = {write: b => out.write(b), close: () => out.close()};
  if (mint) {
    // node web/convert/node.mjs clip.mint out.rigs [--segments FIRST END]
    const i = args.indexOf('--segments'), part = i >= 0 ? [Number(args[i + 1]), Number(args[i + 2])] : null;
    const {convertMint} = await import('./mint.mjs'), began = performance.now();
    try { console.log(JSON.stringify({...await convertMint({size, reader, sink, temp, segments: part, report: (s, f) => process.stderr.write(`\r${s} ${Math.round(f * 100)}%   `)}), took: +((performance.now() - began) / 1000).toFixed(1)})); }
    finally { await fh.close(); await tmp.close(); await rm(tempPath, {force: true}); }
    return;
  }
  const pool = nodePool(workers);
  const t0 = performance.now(); let last = '';
  try {
    const r = await convert({source: src, scale: Number(scale), sink, temp, pool, collider: triangles > 0 ? {triangles, area} : null, compact: !legacy, palette: !whole, report: (s, f) => { const l = `${s} ${Math.round(f * 100)}%`; if (s !== last.split(' ')[0] + '' || f === 1) { if (l.split(' ')[0] !== last.split(' ')[0]) console.error(l); last = l; } }});
    console.log(JSON.stringify({...r, seconds: +((performance.now() - t0) / 1000).toFixed(1)}));
  } finally { pool.close(); await fh.close(); await tmp.close(); await rm(tempPath, {force: true}); }
}
if (process.argv[1] && import.meta.url.endsWith(basename(process.argv[1]))) main().catch(e => { console.error(e); process.exit(1); });
