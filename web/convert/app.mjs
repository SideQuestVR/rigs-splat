// Page logic for the RIGS converter. The work happens in convert-worker.mjs.
const $ = id => document.getElementById(id);
const fileInput = $('file'), drop = $('drop'), go = $('go'), stop = $('stop'), bar = $('bar'), stage = $('stage'), result = $('result');
let file = null, worker = null, view = null;

const mb = n => n >= 1e9 ? (n / 1e9).toFixed(2) + ' GB' : (n / 1e6).toFixed(1) + ' MB';
const count = n => n.toLocaleString('en-US');

function choose(f) {
  if (!f) return;
  file = f; $('pick').textContent = `${f.name} · ${mb(f.size)}`;
  go.disabled = !!worker; result.style.display = 'none';
  $('mintRow').hidden = !/\.mint$/i.test(f.name);
}
fileInput.addEventListener('change', () => choose(fileInput.files[0]));
drop.addEventListener('dragover', e => { e.preventDefault(); drop.classList.add('over'); });
drop.addEventListener('dragleave', () => drop.classList.remove('over'));
drop.addEventListener('drop', e => { e.preventDefault(); drop.classList.remove('over'); choose(e.dataTransfer.files[0]); });

function show(html, bad) { view?.dispose(); view = null; $('view')?.remove(); result.innerHTML = html; result.className = bad ? 'bad' : ''; result.style.display = 'block'; }
function text(s) { const d = document.createElement('div'); d.textContent = s; return d.innerHTML; }

// A view of the result to fly through, drawn from the 200,000 splat level. It gets a panel of its own
// under the converter, as large as the window allows.
async function look(r) {
  const p = r.preview, box = document.createElement('section');
  box.id = 'view';
  box.innerHTML = `<canvas aria-label="3D preview of the converted scan"></canvas>
    <p><span>Preview with ${count(p.count)} of ${count(r.splats)} splats, base colours only. <b>W A S D</b> move, <b>Q E</b> down and up,
    <b>Shift</b> faster, drag to look around, scroll to move forwards, right-drag to slide. Touch: one finger looks around, two fingers move.</span>
    <span class="tools"><button type="button" class="secondary small" data-do="flip">Flip</button><button type="button" class="secondary small" data-do="reset">Reset</button><button type="button" class="secondary small" data-do="full">Full screen</button></span></p>`;
  document.body.append(box);
  try {
    const {preview} = await import('./preview.mjs');
    if (!box.isConnected) return;
    const canvas = box.querySelector('canvas'), mine = view = preview(canvas, p);
    box.addEventListener('click', e => {
      const act = e.target.dataset?.do; if (!act) return;
      if (act === 'full') document.fullscreenElement ? document.exitFullscreen() : box.requestFullscreen?.();
      else mine[act]();
      canvas.focus({preventScroll: true});
    });
    box.scrollIntoView({behavior: 'smooth', block: 'start'});
    canvas.focus({preventScroll: true});
  } catch (e) { box.textContent = 'No preview: ' + (e.message || e); }
}

$('collider').addEventListener('change', e => { $('colliderRow').hidden = !e.target.checked; });

go.addEventListener('click', async () => {
  const scale = Number($('scale').value);
  if (!file) return;
  if (!(scale > 0)) { show('Scale must be above zero.', true); return; }
  const collider = $('collider').checked ? {triangles: Number($('triangles').value), area: Number($('area').value) || 0} : null;
  if (collider && !(collider.triangles >= 100 && collider.triangles <= 50000)) { show('Use 100 to 50,000 triangles for the collider.', true); return; }
  if (collider && collider.area < 0) { show('The collider area cannot be negative.', true); return; }
  const three = id => { const v = $(id).value.trim().split(/[\s,;]+/).map(Number); return v.length === 3 && v.every(Number.isFinite) ? v : null; };
  const movie = /\.mint$/i.test(file.name), mint = movie ? {up: three('mintUp'), center: three('mintCentre')} : null;
  if (movie && (!mint.up || !mint.center || !mint.up.some(v => v))) { show('Floor normal and Centre need three numbers each.', true); return; }
  const outName = file.name.replace(/\.[^.]+$/, '') + '.rigs';
  let handle = null;
  // Chrome and Edge write straight to disk, so large spatial archives never sit in memory.
  if (window.showSaveFilePicker) {
    try { handle = await showSaveFilePicker({suggestedName: outName, types: [{description: 'RIGS archive', accept: {'application/octet-stream': ['.rigs']}}]}); }
    catch (e) { if (e.name === 'AbortError') return; }
  }
  worker = new Worker(new URL('./convert-worker.mjs', import.meta.url), {type: 'module'});
  go.disabled = true; stop.disabled = false; result.style.display = 'none'; bar.value = 0; stage.textContent = 'Starting';
  worker.onmessage = ({data}) => {
    if (data.type === 'progress') { bar.value = data.fraction; stage.textContent = `${data.stage} · ${Math.round(data.fraction * 100)}%`; return; }
    worker.terminate(); worker = null; go.disabled = !file; stop.disabled = true;
    if (data.type === 'error') {
      bar.value = 0; stage.textContent = '';
      show(data.cancelled ? 'Cancelled. No file was written.' : 'Conversion failed: ' + text(data.message), !data.cancelled);
      return;
    }
    const r = data.result; bar.value = 1; stage.textContent = 'Done';
    let link = '';
    if (data.blob) {
      const url = URL.createObjectURL(data.blob);
      link = `<p><a href="${url}" download="${text(outName)}">Download ${text(outName)}</a> · ${mb(data.blob.size)}</p>`;
      const a = document.createElement('a'); a.href = url; a.download = outName; a.click();
    }
    if (r.profile === 'anim-1') {
      show(`<strong>${text(handle ? handle.name : outName)} is ready.</strong>${link}
        <dl><dt>Type</dt><dd>Movie, ${count(r.segments)} segments</dd>
        <dt>Splats</dt><dd>up to ${count(r.splats)} at a time</dd>
        <dt>Length</dt><dd>${count(r.frames)} frames at ${r.fps} per second, ${r.length.toFixed(1)} s</dd>
        <dt>Size</dt><dd>${mb(r.bytes)}</dd>
        <dt>Time</dt><dd>${r.seconds.toFixed(1)} s</dd></dl>`);
      return;
    }
    show(`<strong>${text(handle ? handle.name : outName)} is ready.</strong>${link}
      <dl><dt>Type</dt><dd>${r.profile === 'spatial-gs-1' ? `Spatial, ${count(r.cells)} cells` : 'Static, two tiers'}</dd>
      <dt>Splats</dt><dd>${count(r.splats)}${r.skipped ? ` (${count(r.skipped)} unusable left out)` : ''}</dd>
      <dt>Levels</dt><dd>${r.levels.map(count).join(' · ')}</dd>
      <dt>Harmonics</dt><dd>${r.harmonics} coefficients</dd>
      <dt>Pages</dt><dd>${r.palette ? `Smaller, harmonics in a palette of ${r.palette.toLocaleString('en')}, for RIGS Player 0.1.16 or later` : r.compact ? 'Smaller, for RIGS Player 0.1.15 or later' : 'For every RIGS Player'}</dd>
      ${r.collider ? `<dt>Collider</dt><dd>${r.collider.triangles ? `${count(r.collider.triangles)} triangles, ${r.collider.size.map(v => +v.toPrecision(3)).join(' × ')} units` : 'No surface found, left out'}</dd>` : ''}
      <dt>Time</dt><dd>${r.seconds.toFixed(1)} s</dd></dl>`);
    if (r.preview) look(r);
  };
  worker.onerror = e => { show('The converter stopped: ' + text(e.message || 'unknown error'), true); worker?.terminate(); worker = null; go.disabled = !file; stop.disabled = true; };
  worker.postMessage({type: 'start', file, handle, scale, collider, compact: $('compact').checked, mint});
});
stop.addEventListener('click', () => { worker?.postMessage({type: 'cancel'}); stop.disabled = true; stage.textContent = 'Cancelling'; });
