// Runs one conversion off the page. Messages in: {type:'start', file, handle, scale, collider, compact, mint} or {type:'cancel'}.
// Messages out: progress, done (with a Blob when no save handle was given) and error.
import {openSource, InputError} from './source.mjs';
import {convert} from './pack.mjs';

let abort = null;
const SILENCE = 45000;

// A worker that cannot start, or stops with an error, ends the conversion with a message. Without this a worker
// whose script failed to load before its first task would never answer, and the page would wait for ever.
function workerPool(size) {
  const idle = [], queue = [], all = [], busy = new Map();
  let broken = null;
  const fail = e => {
    broken ??= new Error(e.message || 'A conversion worker could not start. Reload the page and try again.');
    for (const reject of busy.values()) reject(broken);
    busy.clear();
    while (queue.length) queue.shift().reject(broken);
  };
  for (let i = 0; i < size; i++) {
    const w = new Worker(new URL('./cell-worker.mjs', import.meta.url), {type: 'module'});
    w.onerror = fail; w.onmessageerror = fail;
    all.push(w); idle.push(w);
  }
  // A worker whose script never finishes loading reports no error. Tasks take a second at most, so a long
  // silence ends the conversion too. A late tick means this thread was busy itself, which does not count.
  let heard = performance.now(), ticked = heard;
  const watch = setInterval(() => {
    const now = performance.now();
    if (now - ticked > 5000 || !busy.size) heard = now;
    ticked = now;
    if (now - heard > SILENCE) fail({message: 'The conversion workers did not answer. Reload the page and try again.'});
  }, 2000);
  const pump = () => {
    while (idle.length && queue.length) {
      const w = idle.pop(), {task, transfer, resolve, reject} = queue.shift();
      if (!busy.size) heard = performance.now();
      busy.set(w, reject);
      w.onmessage = ({data}) => { heard = performance.now(); busy.delete(w); idle.push(w); pump(); data.error ? reject(new Error(data.error)) : resolve(data.ok); };
      w.postMessage(task, transfer);
    }
  };
  return {size, run: (task, transfer = []) => new Promise((resolve, reject) => { if (broken) return reject(broken); queue.push({task, transfer, resolve, reject}); pump(); }),
    // Messages reach a worker in order, so a task that follows sees what was told.
    tell: async task => { if (broken) throw broken; all.forEach(w => w.postMessage(task)); },
    close() { clearInterval(watch); all.forEach(w => w.terminate()); }};
}

// Finest pages wait here until the page directory is known. The browser's private disk keeps them out of memory.
async function tempStore() {
  try {
    const root = await navigator.storage.getDirectory(), name = 'rigs-' + crypto.randomUUID() + '.pages';
    const fh = await root.getFileHandle(name, {create: true}), h = await fh.createSyncAccessHandle();
    let size = 0;
    return {get size() { return size; },
      async write(b) { const n = h.write(b, {at: size}); if (n !== b.length) throw new Error('The browser ran out of space for temporary files.'); size += n; },
      async *chunks() { for (let at = 0; at < size;) { const b = new Uint8Array(Math.min(1 << 22, size - at)); const n = h.read(b, {at}); if (!n) throw new Error('Temporary file is short.'); at += n; yield b.subarray(0, n); } },
      async dispose() { try { h.close(); await root.removeEntry(name); } catch {} }};
  } catch {
    const parts = []; let size = 0;
    return {get size() { return size; }, async write(b) { parts.push(new Blob([b])); size += b.length; },
      async *chunks() { for (const p of parts) yield new Uint8Array(await p.arrayBuffer()); }, async dispose() { parts.length = 0; }};
  }
}

async function sinkFor(handle) {
  if (handle) {
    const w = await handle.createWritable();
    return {write: b => w.write(b), close: () => w.close(), abort: () => w.abort().catch(() => {}), blob: null};
  }
  const parts = [];
  const sink = {write: async b => { parts.push(new Blob([b])); }, close: async () => { sink.blob = new Blob(parts, {type: 'application/octet-stream'}); }, abort: async () => {}, blob: null};
  return sink;
}

onmessage = async ({data}) => {
  if (data.type === 'cancel') { abort?.abort(); return; }
  if (data.type !== 'start') return;
  abort = new AbortController();
  const {file, handle, scale, collider, compact = true, mint = null} = data;
  let last = 0, sink = null, temp = null, pool = null;
  const report = (stage, fraction) => {
    const now = performance.now();
    if (now - last > 100 || fraction >= 1) { last = now; postMessage({type: 'progress', stage, fraction}); }
  };
  const t0 = performance.now();
  try {
    const reader = async (offset, length) => new Uint8Array(await file.slice(offset, offset + length).arrayBuffer());
    if (/\.mint$/i.test(file.name)) {
      // A volumetric video. It becomes a movie, with none of the options for still scans.
      const {convertMint} = await import('./mint.mjs');
      sink = await sinkFor(handle); temp = await tempStore();
      const made = await convertMint({size: file.size, reader, sink, temp, report, signal: abort.signal, ...(mint || {})});
      postMessage({type: 'done', result: {...made, length: made.seconds, seconds: (performance.now() - t0) / 1000}, blob: sink.blob});
      return;
    }
    let src = await openSource(file.name, file.size, reader);
    if (!src) {
      // SPZ, SOG, KSPLAT, compressed PLY and similar formats go through SplatTransform first.
      report('Decoding ' + file.name.split('.').pop().toUpperCase(), 0);
      const {toPly} = await import('./vendor/formats.mjs');
      const ply = await toPly(file.name, new Uint8Array(await file.arrayBuffer()));
      src = await openSource('source.ply', ply.length, async (o, l) => ply.subarray(o, o + l));
      if (!src) throw new InputError('This file could not be turned into Gaussian splats.');
    }
    sink = await sinkFor(handle); temp = await tempStore();
    pool = workerPool(Math.max(1, Math.min(8, (navigator.hardwareConcurrency || 4) - 1)));
    const result = await convert({source: src, scale, sink, temp, pool, report, collider, compact, preview: true, signal: abort.signal});
    result.seconds = (performance.now() - t0) / 1000;
    postMessage({type: 'done', result, blob: sink.blob}, result.preview ? [result.preview.rec.buffer] : []);
  } catch (e) {
    await sink?.abort();
    postMessage({type: 'error', message: e.message || String(e), cancelled: e.name === 'AbortError', input: e instanceof InputError});
  } finally {
    pool?.close(); await temp?.dispose(); abort = null;
  }
};
