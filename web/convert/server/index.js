// Static server for the browser converter. No dependencies.
// Serves only the files listed here; every other path is a 404.
//
// Deployed layout (Bonto): this file and package.json at the top, the page in public/.
// Bonto refuses uploads of several MB, so vendor/formats.mjs is stored there in parts
// (split -b 900000 -d -a 2 formats.mjs formats.mjs.part) and joined here at startup.
const http = require('node:http');
const fs = require('node:fs');
const path = require('node:path');
const {createHash} = require('node:crypto');

const FILES = [
  'index.html', 'app.mjs', 'convert-worker.mjs', 'cell-worker.mjs', 'core.mjs',
  'pack.mjs', 'palette.mjs', 'mint.mjs', 'source.mjs', 'collider.mjs', 'preview.mjs', 'vendor/meshopt_simplifier.mjs', 'vendor/formats.mjs', 'vendor/webp.wasm',
  'vendor/LICENSES.txt', 'README.md', 'brand/VarelaRound-Regular.ttf',
  'brand/Montserrat-Bold.woff2', 'brand/OFL.txt',
];
const TYPES = {
  '.html': 'text/html; charset=utf-8',
  '.mjs': 'text/javascript; charset=utf-8',
  '.wasm': 'application/wasm',
  '.ttf': 'font/ttf',
  '.woff2': 'font/woff2',
  '.txt': 'text/plain; charset=utf-8',
  '.md': 'text/markdown; charset=utf-8',
};

// In the repository the page is one folder up.
const deployed = path.join(__dirname, 'public');
const root = fs.existsSync(deployed) ? deployed : path.join(__dirname, '..');

function load(file) {
  const full = path.join(root, file);
  if (fs.existsSync(full)) return fs.readFileSync(full);
  const dir = path.dirname(full), prefix = path.basename(full) + '.part';
  const parts = fs.existsSync(dir) ? fs.readdirSync(dir).filter((name) => name.startsWith(prefix)).sort() : [];
  if (!parts.length) return null;
  return Buffer.concat(parts.map((name) => fs.readFileSync(path.join(dir, name))));
}

const routes = new Map();
for (const file of FILES) {
  const body = load(file);
  if (!body) { console.error('Missing file: ' + file); continue; }
  const etag = '"' + createHash('sha256').update(body).digest('hex').slice(0, 32) + '"';
  routes.set('/' + file, {body, etag, type: TYPES[path.extname(file)]});
}
if (routes.has('/index.html')) routes.set('/', routes.get('/index.html'));

const server = http.createServer((req, res) => {
  const entry = routes.get(req.url.split('?')[0]);
  if (!entry) {
    res.writeHead(404, {'Content-Type': 'text/plain'});
    return res.end('Not found');
  }
  if (req.method !== 'GET' && req.method !== 'HEAD') {
    res.writeHead(405, {Allow: 'GET, HEAD'});
    return res.end();
  }
  const headers = {
    'Content-Type': entry.type,
    'Cache-Control': 'no-cache',
    'X-Content-Type-Options': 'nosniff',
    ETag: entry.etag,
  };
  if (req.headers['if-none-match'] === entry.etag) {
    res.writeHead(304, headers);
    return res.end();
  }
  res.writeHead(200, {...headers, 'Content-Length': entry.body.length});
  res.end(req.method === 'HEAD' ? undefined : entry.body);
});

server.listen(process.env.PORT || 3000, () => console.log('RIGS converter listening, ' + routes.size + ' routes'));
