// The same three pages as benchmarks/web/kscript, on Node's own http module.
// Set WORKERS to run one process per core with node:cluster, and CERT and KEY (PEM files) to serve HTTPS.
const fs = require('node:fs');
const http = require('node:http');
const https = require('node:https');
const cluster = require('node:cluster');

const port = Number(process.env.PORT || 8102);
const workers = Number(process.env.WORKERS || 1);

const escape = (text) => String(text).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);

function page() {
  const items = [];
  for (let n = 1; n <= 100; n++) items.push({ id: n, name: `Item ${n}` });
  const rows = items.map((item) => `      <li>${escape(item.id)}: ${escape(item.name)}</li>`).join('\n');
  return `<!doctype html>
<html lang="en">
  <head>
    <meta charset="utf-8">
    <title>Items</title>
  </head>
  <body>
    <ul>
${rows}
    </ul>
  </body>
</html>
`;
}

function handle(req, res) {
  const url = req.url;
  if (url === '/hello') {
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
    return res.end('Hello, world!');
  }
  const user = /^\/api\/users\/(\d+)$/.exec(url);
  if (user) {
    const id = Number(user[1]);
    res.writeHead(200, { 'Content-Type': 'application/json' });
    return res.end(JSON.stringify({ id, name: `User ${id}`, email: `user${id}@example.com`, roles: ['admin', 'editor', 'viewer'], active: true }));
  }
  if (url === '/page') {
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
    return res.end(page());
  }
  res.writeHead(404);
  res.end('Not found');
}

if (workers > 1 && cluster.isPrimary) {
  for (let i = 0; i < workers; i++) cluster.fork();
} else {
  const server = process.env.CERT
    ? https.createServer({ cert: fs.readFileSync(process.env.CERT), key: fs.readFileSync(process.env.KEY), ALPNProtocols: ['http/1.1'] }, handle)
    : http.createServer(handle);
  server.listen(port);
}
