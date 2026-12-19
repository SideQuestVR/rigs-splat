// Reads a MINT clip (volumetric video) and writes it as an RGS6 movie, profile "anim-1".
// Every splat keeps its position, motion, rotation, three sizes, opacity, animated colour and degree 3 harmonics.
// Rows are in importance order, so a player can read a prefix of each segment to fit its splat budget.
// The output has the same layout as tools/convert_mint.py writes. The reader here is our own, written from the
// file layout alone.
//
// File: little-endian. Header of u64 words, then chunks, then audio or a trailer.
//   word 1 header layout (2 or 3), word 2 header size (chunks start there), word 5 offset of the segment table
//   segment table: u64 count, six f64 (a box), then per segment f64 seconds, u64 chunk count, u64 descriptor offset
//   descriptor:   u64 type (1 splats, 3 tables), u64 payload offset after the header, u64 payload size,
//                 u64 length of what follows in bytes, then that many bytes of u64 words
// A buffer is (offset, size) inside its chunk: data, zeros to 4 bytes, u32 per dimension, u32 dimension count,
// zeros to 256 bytes.
import {half} from './core.mjs';

export class MintError extends Error {}
const need = (ok, why) => { if (!ok) throw new MintError('This MINT file cannot be read: ' + why + '.'); };

// Slots of a splat chunk: words 5 + 2s (offset) and 6 + 2s (size).
const SPLAT = {scaleIdx: 1, trajPos: 6, shStatic: 10, shDynamic: 11, lifetime: 12, trajRot: 13, colorCurveIdx: 14, colorIdx: 15,
  opacityCurveIdx: 16, rotation: 17, rotCurveIdx: 18, rotGroupEnds: 19, position: 20, skin: 21, skinGroupEnds: 22};
// Tables chunk: the word that holds each offset; the size follows it.
const TABLES = {scaleLut: 1, shStatic: 14, shDynamic: 16, colorCurves: 21, colorLut: 23, opacityCurves: 26, rotBase: 29, rotLut: 31,
  rotCurves: 33, motion: 38};

const HALF = new Float32Array(65536);
for (let i = 0; i < 65536; i++) {
  const e = i >> 10 & 31, m = i & 1023, s = i & 32768 ? -1 : 1;
  HALF[i] = e === 0 ? s * m * 2 ** -24 : e === 31 ? (m ? NaN : s * Infinity) : s * (1 + m / 1024) * 2 ** (e - 15);
}

export async function openMint(size, reader) {
  need(size >= 128, 'it is too short');
  const first = await reader(0, 128), v = new DataView(first.buffer, first.byteOffset, first.byteLength);
  const word = i => { const x = v.getBigUint64(8 * i, true); need(x <= BigInt(Number.MAX_SAFE_INTEGER), 'a header value is out of range'); return Number(x); };
  const version = word(0), layout = word(1), headSize = word(2), table = word(5);
  need(version === 6 && (layout === 2 || layout === 3), 'unknown version ' + version + ', layout ' + layout);
  need(headSize >= table + 56 && headSize <= size && headSize <= 1 << 28, 'the header size is wrong');
  const head = await reader(0, headSize), h = new DataView(head.buffer, head.byteOffset, head.byteLength);
  const u = at => { need(at + 8 <= headSize, 'the header is cut short'); const x = h.getBigUint64(at, true); need(x <= BigInt(Number.MAX_SAFE_INTEGER), 'a header value is out of range'); return Number(x); };
  const count = u(table);
  need(count > 0 && count <= 100000, 'it has no segments');
  const segments = [];
  for (let i = 0; i < count; i++) {
    const at = table + 56 + 24 * i; need(at + 24 <= headSize, 'the segment table is cut short');
    const seconds = h.getFloat64(at, true), chunks = u(at + 8); let d = u(at + 16);
    need(chunks >= 2 && chunks <= 16, 'a segment has ' + chunks + ' chunks');
    const list = [];
    for (let c = 0; c < chunks; c++) {
      const type = u(d), offset = headSize + u(d + 8), length = u(d + 16), bytes = u(d + 24);
      need(bytes % 8 === 0 && d + 32 + bytes <= headSize && offset + length <= size, 'a chunk lies outside the file');
      const words = new DataView(head.buffer, head.byteOffset + d + 32, bytes);
      list.push({type, offset, length, words, count: bytes / 8});
      d += 32 + bytes;
    }
    need(list[0].type === 3 && list[0].count >= 42 && list.slice(1).every(c => c.type === 1 && c.count >= 52), 'a segment has unexpected chunks');
    segments.push({seconds, tables: list[0], splats: list.slice(1)});
  }
  return {layout, size, segments};
}

const num = (words, i) => { const x = words.getBigUint64(8 * i, true); need(x <= BigInt(Number.MAX_SAFE_INTEGER), 'a chunk value is out of range'); return Number(x); };

// One buffer of a chunk whose bytes are in "data": its values without the footer, and its dimensions.
function buffer(data, words, at, bytesPerItem, name) {
  const offset = num(words, at), size = num(words, at + 1);
  if (!size) return null;
  need(offset + size <= data.length && size % 4 === 0, name + ' lies outside its chunk');
  const v = new DataView(data.buffer, data.byteOffset + offset, size);
  // The dimension count is the last word that is not padding.
  let end = size; while (end > 0 && v.getUint32(end - 4, true) === 0) end -= 4;
  need(end >= 8, name + ' has no dimensions');
  const ndim = v.getUint32(end - 4, true); need(ndim >= 1 && ndim <= 6 && end >= 4 * (ndim + 1), name + ' has no dimensions');
  const dims = []; let items = 1;
  for (let k = 0; k < ndim; k++) { dims.push(v.getUint32(end - 4 * (ndim + 1) + 4 * k, true)); items *= dims[k]; }
  const length = items * bytesPerItem;
  need(Math.ceil(length / 4) * 4 === end - 4 * (ndim + 1), name + ' has an unexpected length');
  return {bytes: data.subarray(offset, offset + length), dims, items};
}
const aligned = (b, Type) => {
  const n = b.bytes.length / Type.BYTES_PER_ELEMENT;
  return b.bytes.byteOffset % Type.BYTES_PER_ELEMENT ? new Type(b.bytes.slice().buffer) : new Type(b.bytes.buffer, b.bytes.byteOffset, n);
};

function readTables(data, chunk) {
  const w = chunk.words, get = (name, size) => { const b = buffer(data, w, TABLES[name], size, name); need(b, name + ' is missing'); return b; };
  const t = {lo: w.getFloat64(8 * 35, true), hi: w.getFloat64(8 * 36, true)};
  t.scaleLut = aligned(get('scaleLut', 4), Float32Array); t.rotLut = aligned(get('rotLut', 4), Float32Array);
  t.colorLut = aligned(get('colorLut', 2), Uint16Array);
  const motion = get('motion', 8), color = get('colorCurves', 6), opacity = get('opacityCurves', 2);
  const fixed = get('shStatic', 2), moving = get('shDynamic', 2), base = get('rotBase', 2), turns = get('rotCurves', 4);
  need(t.scaleLut.length === 256 && t.rotLut.length === 256 && t.colorLut.length === 256, 'a lookup table has the wrong size');
  need(motion.dims.length === 2 && color.dims.length === 2 && opacity.dims.length === 2 && turns.dims.length === 2, 'a curve table has the wrong shape');
  need(fixed.dims.length === 4 && fixed.dims[0] === 1 && fixed.dims[1] === 15 && fixed.dims[3] === 3, 'the harmonics table has the wrong shape');
  need(moving.dims.length === 4 && moving.dims[1] === 15 && moving.dims[3] === 3, 'the moving harmonics table has the wrong shape');
  need(base.dims.length === 2 && base.dims[1] === 4 && turns.dims[0] === base.dims[0], 'the rotation tables have the wrong shape');
  Object.assign(t, {motion: aligned(motion, Uint32Array), motionRows: motion.dims[0], motionTimes: motion.dims[1],
    color: aligned(color, Uint16Array), colorRows: color.dims[0], colorTimes: color.dims[1],
    opacity: aligned(opacity, Uint16Array), opacityRows: opacity.dims[0], opacityTimes: opacity.dims[1],
    fixed: aligned(fixed, Uint16Array), fixedRows: fixed.dims[2], moving: aligned(moving, Uint16Array), movingRows: moving.dims[2], movingTimes: moving.dims[0],
    base: aligned(base, Uint16Array), rotRows: base.dims[0], turns: turns.bytes, turnTimes: turns.dims[1]});
  need(t.motionRows % 4 === 0 && t.colorRows % 5 === 0 && t.opacityRows % 5 === 0 && t.rotRows % 5 === 0, 'a curve table has the wrong number of rows');
  return t;
}

function readSplats(data, chunk) {
  const w = chunk.words, frames = num(w, 1), n = num(w, 2);
  const get = (name, size) => buffer(data, w, 5 + 2 * SPLAT[name], size, name);
  const must = (name, size, items) => { const b = get(name, size); need(b && b.items === items, name + ' has the wrong size'); return b; };
  const s = {frames, n, lo: w.getFloat64(24, true), hi: w.getFloat64(32, true)};
  need(frames > 0 && frames < 255 && n > 0 && Number.isFinite(s.lo) && Number.isFinite(s.hi), 'a splat chunk has an unexpected size');
  s.life = must('lifetime', 1, 2 * n).bytes; s.scaleIdx = must('scaleIdx', 1, 3 * n).bytes; s.colorIdx = must('colorIdx', 1, 3 * n).bytes;
  s.colorWords = aligned(must('colorCurveIdx', 8, n), Uint32Array); s.opacityWords = aligned(must('opacityCurveIdx', 8, n), Uint32Array);
  s.shStatic = aligned(must('shStatic', 4, 5 * n), Uint32Array); s.shDynamic = aligned(must('shDynamic', 4, 5 * n), Uint32Array);
  const path = get('trajPos', 8), turn = get('trajRot', 4);
  if (path) { need(path.dims.length === 2 && path.dims[0] === n, 'trajPos has the wrong shape'); s.path = aligned(path, Uint32Array); s.pathTimes = path.dims[1]; }
  else {
    s.position = aligned(must('position', 8, n), Uint32Array);
    const skin = get('skin', 4), ends = get('skinGroupEnds', 4); need(skin && ends && ends.items === 4, 'the motion weights are missing');
    s.skin = aligned(skin, Uint32Array); s.skinEnds = aligned(ends, Uint32Array);
  }
  if (turn) { need(turn.dims.length === 2 && turn.dims[0] === n, 'trajRot has the wrong shape'); s.turn = aligned(turn, Uint32Array); s.turnTimes = turn.dims[1]; }
  else {
    s.rotation = aligned(must('rotation', 4, n), Uint32Array);
    const ix = get('rotCurveIdx', 2), ends = get('rotGroupEnds', 4); need(ix && ends && ends.items === 5, 'the rotation curves are missing');
    s.rotIdx = aligned(ix, Uint16Array); s.rotEnds = aligned(ends, Uint32Array);
  }
  return s;
}

// Splats are stored in order of how many entries they use. ends[k] is where those with k + 1 entries stop.
// Returns the start of every splat's entries and the count.
function groups(ends, n, total, name) {
  const start = new Uint32Array(n), count = new Uint8Array(n); let at = 0, from = 0;
  for (let k = 0; k < ends.length; k++) {
    need(ends[k] >= from && ends[k] <= n, name + ' is out of order');
    for (let i = from; i < ends[k]; i++) { start[i] = at; count[i] = k + 1; at += k + 1; }
    from = ends[k];
  }
  need(from === n && at === total, name + ' does not cover every splat');
  return {start, count};
}

// Three 21-bit fields at bits 1, 22 and 43 of a 64-bit word, given as its low and high half.
const X = (lo, hi) => lo >>> 1 & 0x1fffff, Y = (lo, hi) => (lo >>> 22 | hi << 10) & 0x1fffff, Z = (lo, hi) => hi >>> 11 & 0x1fffff;
const TOP = 2097151;

export async function readSegment(clip, index, reader) {
  const seg = clip.segments[index];
  const tables = readTables(await reader(seg.tables.offset, seg.tables.length), seg.tables);
  const splats = [];
  for (const c of seg.splats) splats.push(readSplats(await reader(c.offset, c.length), c));
  const frames = splats[0].frames;
  need(splats.every(s => s.frames === frames), 'chunks of one segment differ in length');
  need(tables.motionTimes >= frames && tables.colorTimes >= frames && tables.opacityTimes >= frames && tables.movingTimes >= frames && tables.turnTimes >= frames - 1, 'a curve table is too short');
  for (const s of splats) need((!s.path || s.pathTimes >= frames) && (!s.turn || s.turnTimes >= frames), 'a trajectory is too short');
  return {tables, splats, frames, seconds: seg.seconds};
}

// Centres of all splats of a segment at one time sample, as float64 x y z.
export function centres(seg, time) {
  const t = seg.tables, total = seg.splats.reduce((a, s) => a + s.n, 0), out = new Float64Array(total * 3);
  const span = t.hi - t.lo; let o = 0;
  need(time < t.motionTimes, 'a time sample is missing');
  for (const s of seg.splats) {
    const own = s.hi - s.lo;
    if (s.path) {
      need(time < s.pathTimes, 'a time sample is missing');
      for (let i = 0; i < s.n; i++, o += 3) {
        const a = 2 * (i * s.pathTimes + time), lo = s.path[a], hi = s.path[a + 1];
        out[o] = s.lo + X(lo, hi) / TOP * own; out[o + 1] = s.lo + Y(lo, hi) / TOP * own; out[o + 2] = s.lo + Z(lo, hi) / TOP * own;
      }
      continue;
    }
    const g = groups(s.skinEnds, s.n, s.skin.length, 'the motion weights');
    for (let i = 0; i < s.n; i++, o += 3) {
      const lo = s.position[2 * i], hi = s.position[2 * i + 1];
      let x = s.lo + X(lo, hi) / TOP * own, y = s.lo + Y(lo, hi) / TOP * own, z = s.lo + Z(lo, hi) / TOP * own;
      for (let k = 0; k < g.count[i]; k++) {
        const e = s.skin[g.start[i] + k], row = e & 65535, weight = HALF[e >>> 16];
        need(row < t.motionRows, 'a motion curve is missing');
        const a = 2 * (row * t.motionTimes + time), ml = t.motion[a], mh = t.motion[a + 1];
        x += weight * (t.lo + X(ml, mh) / TOP * span); y += weight * (t.lo + Y(ml, mh) / TOP * span); z += weight * (t.lo + Z(ml, mh) / TOP * span);
      }
      out[o] = x; out[o + 1] = y; out[o + 2] = z;
    }
  }
  return out;
}

// ---- Writing the movie ---------------------------------------------------------------------------

const HEAD = 32, ROW = 26;
const f32 = new Float32Array(1), bits = new Uint32Array(f32.buffer);
const floatBits = x => { f32[0] = x; return bits[0]; };

// For every point of b, the closest point of a within tol, or -1. Points are x y z rows; "pickA" and "pickB"
// list the rows to use. A grid of tol-sized cells keeps this near linear.
function match(a, pickA, b, pickB, tol) {
  const size = 1 << Math.max(4, Math.ceil(Math.log2(pickA.length * 2 + 1))), mask = size - 1;
  const first = new Int32Array(size).fill(-1), next = new Int32Array(pickA.length), cell = new Int32Array(pickA.length * 3);
  const hash = (x, y, z) => (Math.imul(x, 73856093) ^ Math.imul(y, 19349663) ^ Math.imul(z, 83492791)) & mask;
  for (let i = 0; i < pickA.length; i++) {
    const p = pickA[i] * 3, x = Math.floor(a[p] / tol), y = Math.floor(a[p + 1] / tol), z = Math.floor(a[p + 2] / tol), h = hash(x, y, z);
    cell[3 * i] = x; cell[3 * i + 1] = y; cell[3 * i + 2] = z; next[i] = first[h]; first[h] = i;
  }
  const who = new Int32Array(pickB.length).fill(-1);
  for (let j = 0; j < pickB.length; j++) {
    const p = pickB[j] * 3, bx = b[p], by = b[p + 1], bz = b[p + 2], x = Math.floor(bx / tol), y = Math.floor(by / tol), z = Math.floor(bz / tol);
    let best = tol * tol;
    for (let dx = -1; dx <= 1; dx++) for (let dy = -1; dy <= 1; dy++) for (let dz = -1; dz <= 1; dz++) {
      for (let i = first[hash(x + dx, y + dy, z + dz)]; i >= 0; i = next[i]) {
        if (cell[3 * i] !== x + dx || cell[3 * i + 1] !== y + dy || cell[3 * i + 2] !== z + dz) continue;
        const q = pickA[i] * 3, d = (a[q] - bx) ** 2 + (a[q + 1] - by) ** 2 + (a[q + 2] - bz) ** 2;
        if (d < best) { best = d; who[j] = i; }
      }
    }
  }
  return who;
}

// One segment as the player reads it: 32 words of offsets and sizes, ten tables, then one row of 26 words per splat.
function encode(seg, u) {
  const t = seg.tables, T = seg.frames, n = seg.splats.reduce((a, s) => a + s.n, 0);
  const KM = t.motionRows, KC = t.colorRows, KO = t.opacityRows, KS = t.fixedRows, KD = t.movingRows, KR = t.rotRows;
  const parts = [], head = new Uint32Array(HEAD); let at = HEAD;
  const put = (slot, x) => { need(x.byteLength % 4 === 0, 'a table has an odd length'); head[slot] = at; parts.push(x); at += x.byteLength / 4; };

  const motion = new Uint32Array(2 * T * KM);
  for (let r = 0; r < KM; r++) for (let k = 0; k < T; k++) { const a = 2 * (r * t.motionTimes + k), o = 2 * (k * KM + r); motion[o] = t.motion[a]; motion[o + 1] = t.motion[a + 1]; }
  put(0, motion);
  const colour = new Uint16Array(4 * T * KC);
  for (let r = 0; r < KC; r++) for (let k = 0; k < T; k++) for (let c = 0; c < 3; c++) colour[4 * (k * KC + r) + c] = t.color[3 * (r * t.colorTimes + k) + c];
  put(1, colour);
  const opacity = new Uint16Array(T * KO);
  for (let r = 0; r < KO; r++) for (let k = 0; k < T; k++) opacity[k * KO + r] = t.opacity[r * t.opacityTimes + k];
  put(2, opacity);
  const fixed = new Uint16Array(4 * 15 * KS);
  for (let i = 0; i < 15 * KS; i++) for (let c = 0; c < 3; c++) fixed[4 * i + c] = t.fixed[3 * i + c];
  put(3, fixed);
  const moving = new Uint16Array(4 * T * 15 * KD);
  for (let i = 0; i < T * 15 * KD; i++) for (let c = 0; c < 3; c++) moving[4 * i + c] = t.moving[3 * i + c];
  put(4, moving);
  // Rotation curves hold increments. Sample zero is the stored quaternion.
  const turning = new Uint16Array(4 * T * KR);
  for (let r = 0; r < KR; r++) for (let c = 0; c < 4; c++) {
    const base = HALF[t.base[4 * r + c]]; let sum = 0;
    turning[4 * r + c] = half(base + 0);
    for (let k = 1; k < T; k++) { sum = Math.fround(sum + t.rotLut[t.turns[4 * (r * t.turnTimes + k - 1) + c]]); turning[4 * (k * KR + r) + c] = half(Math.fround(base + sum)); }
  }
  put(5, turning);
  put(6, t.scaleLut.slice());
  const dc = new Float32Array(256); for (let i = 0; i < 256; i++) dc[i] = HALF[t.colorLut[i]];
  put(7, dc);

  // One position range per segment, including far stray splats.
  let reach = 0; for (const s of seg.splats) reach = Math.max(reach, Math.abs(s.lo), Math.abs(s.hi));
  const LO = -reach, HI = reach;
  const rows = new Uint32Array(n * ROW), weight = new Float64Array(n), turns = [], paths = [];
  let from = 0, nr = 0, nt = 0;
  const repack = (lo, hi, s, out, o) => {
    const own = s.hi - s.lo, q = v => { const f = Math.round((s.lo + v / TOP * own - LO) / (HI - LO) * TOP); return f < 0 ? 0 : f > TOP ? TOP : f; };
    const x = q(X(lo, hi)), y = q(Y(lo, hi)), z = q(Z(lo, hi));
    out[o] = (x << 1 | y << 22) >>> 0; out[o + 1] = (y >>> 10 | z << 11) >>> 0;
  };
  const times = [0, Math.floor(T / 3), Math.floor(2 * T / 3), T - 1], block = KO / 5, rotBlock = KR / 5;
  for (const s of seg.splats) {
    const N = s.n;
    const skin = s.path ? null : groups(s.skinEnds, N, s.skin.length, 'the motion weights');
    const rot = s.turn ? null : groups(s.rotEnds, N, s.rotIdx.length, 'the rotation curves');
    if (s.path) { const p = new Uint32Array(2 * N * T); for (let i = 0; i < N; i++) for (let k = 0; k < T; k++) { const a = 2 * (i * s.pathTimes + k); repack(s.path[a], s.path[a + 1], s, p, 2 * (i * T + k)); } paths.push({p, N}); }
    if (s.turn) { const p = new Uint32Array(N * T); for (let i = 0; i < N; i++) for (let k = 0; k < T; k++) p[i * T + k] = s.turn[i * s.turnTimes + k]; turns.push({p, N}); }
    for (let i = 0; i < N; i++) {
      const r = (from + i) * ROW;
      rows[r + 3] = (s.scaleIdx[3 * i] | s.scaleIdx[3 * i + 1] << 8 | s.scaleIdx[3 * i + 2] << 16 | s.life[2 * i] << 24) >>> 0;
      rows[r + 4] = (s.colorIdx[3 * i] | s.colorIdx[3 * i + 1] << 8 | s.colorIdx[3 * i + 2] << 16 | s.life[2 * i + 1] << 24) >>> 0;
      rows[r + 5] = s.colorWords[2 * i]; rows[r + 6] = s.colorWords[2 * i + 1] & 0x0fffffff;
      rows[r + 7] = s.opacityWords[2 * i]; rows[r + 8] = s.opacityWords[2 * i + 1] & 0x0fffffff;
      for (let k = 0; k < 5; k++) { rows[r + 13 + k] = s.shStatic[k * N + i]; rows[r + 18 + k] = s.shDynamic[k * N + i]; }
      if (s.path) { rows[r + 9] = nt + i; rows[r + 24] |= 1 << 30; }
      else {
        repack(s.position[2 * i], s.position[2 * i + 1], s, rows, r);
        for (let k = 0; k < skin.count[i]; k++) rows[r + 9 + k] = s.skin[skin.start[i] + k];
      }
      if (s.turn) { rows[r + 23] = nr + i; rows[r + 24] = (rows[r + 24] | 1 << 31) >>> 0; }
      else {
        rows[r + 2] = s.rotation[i];
        let lo = 0, hi = 0;
        for (let k = 0; k < rot.count[i]; k++) {
          const v = s.rotIdx[rot.start[i] + k] - k * rotBlock; need(v >= 0 && v < rotBlock, 'a rotation curve is out of range');
          const w = v + 1;
          if (k < 2) lo |= w << 12 * k; else if (k === 2) { lo |= w << 24; hi |= w >>> 8; } else hi |= w << 12 * k - 32;
        }
        rows[r + 23] = lo >>> 0; rows[r + 24] = (rows[r + 24] | hi) >>> 0;
      }
      // How much the splat matters: its two larger sizes and its strongest opacity.
      const a = t.scaleLut[s.scaleIdx[3 * i]], b = t.scaleLut[s.scaleIdx[3 * i + 1]], c = t.scaleLut[s.scaleIdx[3 * i + 2]];
      const most = Math.max(a, b, c), mid = a + b + c - most - Math.min(a, b, c) === 0 ? 0 : (a >= b ? (b >= c ? b : a >= c ? c : a) : (a >= c ? a : b >= c ? c : b));
      const ol = s.opacityWords[2 * i], oh = s.opacityWords[2 * i + 1];
      const f = [ol & 4095, ol >>> 12 & 4095, (ol >>> 24 | oh << 8) & 4095, oh >>> 4 & 4095, oh >>> 16 & 4095];
      let peak = -Infinity;
      for (const k of times) { let sum = 0; for (let j = 0; j < 5; j++) sum = Math.fround(sum + HALF[opacity[k * KO + j * block + f[j]]]); if (sum > peak) peak = sum; }
      const area = Math.fround(Math.fround(Math.sqrt(Math.fround(most * mid))) * 700);
      weight[from + i] = Math.fround(Math.min(6, Math.max(.1, area)) * Math.min(1, Math.max(Math.fround(.01), peak)));
    }
    if (s.path) nt += N; if (s.turn) nr += N;
    from += N;
  }
  const side = (list, width, total) => {
    // Trajectories with one column per splat, so one time sample lies together.
    const out = new Uint32Array(width * T * total); let o = 0;
    for (const {p, N} of list) { for (let i = 0; i < N; i++) for (let k = 0; k < T; k++) for (let w = 0; w < width; w++) out[width * (k * total + o + i) + w] = p[width * (i * T + k) + w]; o += N; }
    return out;
  };
  put(8, nr ? side(turns, 1, nr) : new Uint32Array(1));
  put(9, nt ? side(paths, 2, nt) : new Uint32Array(2));
  const key = new Float64Array(n), order = new Uint32Array(n);
  for (let i = 0; i < n; i++) { key[i] = -Math.log(u[i]) / weight[i]; order[i] = i; rows[i * ROW + 25] = (half(weight[i]) | half(Math.min(key[i], 60000)) << 16) >>> 0; }
  order.sort((p, q) => key[p] - key[q] || p - q);
  head[10] = at; head[11] = n; head[12] = T;
  head.set([KM, KC, KO, KS, KD, KR, Math.max(nr, 1), Math.max(nt, 1)], 13);
  head[21] = floatBits(t.lo); head[22] = floatBits(t.hi); head[23] = floatBits(reach);
  const out = new Uint32Array(at + n * ROW); out.set(head); let o = HEAD;
  for (const p of parts) { new Uint8Array(out.buffer, 4 * o, p.byteLength).set(new Uint8Array(p.buffer, p.byteOffset, p.byteLength)); o += p.byteLength / 4; }
  for (let i = 0; i < n; i++) out.set(rows.subarray(order[i] * ROW, order[i] * ROW + ROW), at + i * ROW);
  return {bytes: new Uint8Array(out.buffer), frames: T, count: n, start: at};
}

// Turns source axes into the player's: a proper rotation that puts the floor normal "up" upright.
// Players flip Y and use a left-handed world, so a mirror here would show text backwards.
function axesFor(up) {
  const l = Math.hypot(...up), n = up.map(v => v / l);
  let s = [1 - n[0] * n[0], -n[1] * n[0], -n[2] * n[0]]; const sl = Math.hypot(...s); s = s.map(v => v / sl);
  const base = [[-1, 0, 0], [0, 0, -1], [0, 1, 0]], flip = [0, 1, 2].map(i => [0, 1, 2].map(j => (i === j ? 1 : 0) - 2 * s[i] * s[j]));
  return base.flatMap(row => [0, 1, 2].map(j => +(row[0] * flip[0][j] + row[1] * flip[1][j] + row[2] * flip[2][j]).toFixed(8)));
}

const CRC = new Uint32Array(256).map((_, n) => { let c = n; for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1; return c >>> 0; });
function crc32(b) { let c = 0xffffffff; for (let i = 0; i < b.length; i++) c = CRC[(c ^ b[i]) & 255] ^ (c >>> 8); return (c ^ 0xffffffff) >>> 0; }

// reader(offset, length) returns bytes of the clip. temp keeps the segments until the directory is known.
// center and up place the clip: where its middle goes, and the floor normal in source axes.
export async function convertMint({size, reader, sink, temp, report = () => {}, signal = null, center = [0, .18, -.14], up = [.0901, .5425, .8352], segments = null}) {
  const stop = () => { if (signal?.aborted) throw Object.assign(new Error('Cancelled'), {name: 'AbortError'}); };
  const clip = await openMint(size, reader);
  const [begin, end] = segments || [0, clip.segments.length];
  // Sampling keys: a splat keeps its key over a join, so it does not flicker in and out of the budget.
  let seed = 576; const random = () => { seed = seed + 0x6d2b79f5 | 0; let x = Math.imul(seed ^ seed >>> 15, 1 | seed); x = x + Math.imul(x ^ x >>> 7, 61 | x) ^ x; return ((x ^ x >>> 14) >>> 0) / 4294967296; };
  const frames = [], counts = [], starts = []; let before = null, fps = 0, followed = 0, joins = 0;
  for (let i = begin; i < end; i++) {
    stop(); report('Converting MINT clip', (i - begin) / (end - begin));
    const seg = await readSegment(clip, i, reader), F = seg.frames, n = seg.splats.reduce((a, s) => a + s.n, 0);
    if (!fps) fps = Math.round(F / seg.seconds * 1000) / 1000;
    const p0 = centres(seg, 0), p1 = centres(seg, F), u = new Float64Array(n), born = [], lasting = [];
    let o = 0; for (const s of seg.splats) for (let k = 0; k < s.n; k++, o++) { u[o] = 1e-7 + random() * (1 - 1e-7); if (s.life[2 * k] === 0) born.push(o); if (s.life[2 * k + 1] === F) lasting.push(o); }
    if (before) {
      const who = match(before.at, before.lasting, p0, born, 1e-4); let hit = 0;
      for (let j = 0; j < born.length; j++) if (who[j] >= 0) { u[born[j]] = before.u[before.lasting[who[j]]]; hit++; }
      followed += born.length ? hit / born.length : 1; joins++;
    }
    before = {at: p1, lasting, u};
    const made = encode(seg, u);
    await temp.write(made.bytes);
    frames.push(made.frames); counts.push(made.count); starts.push(made.start);
  }
  need(fps > 0 && Number.isFinite(fps), 'its frame rate is unknown');
  const total = frames.reduce((a, b) => a + b, 0), most = Math.max(...counts);
  let json = JSON.stringify({profile: 'anim-1', codec: 'curves-26w', count: most, frames: total, span: Math.max(...frames), fps, radius: 1, center, axes: axesFor(up), sizes: frames, counts, layers: starts});
  json += ' '.repeat((4 - json.length % 4) % 4);
  const meta = new TextEncoder().encode(json), head = new Uint8Array(12), v = new DataView(head.buffer);
  head.set([82, 71, 83, 54]); v.setUint32(4, meta.length, true); v.setUint32(8, crc32(meta), true);
  await sink.write(head); await sink.write(meta);
  let done = 0;
  for await (const part of temp.chunks()) { stop(); await sink.write(part); done += part.length; report('Writing file', done / temp.size); }
  await sink.close();
  return {profile: 'anim-1', splats: most, frames: total, fps, segments: frames.length, seconds: total / fps, followed: joins ? followed / joins : 1, bytes: 12 + meta.length + temp.size};
}
