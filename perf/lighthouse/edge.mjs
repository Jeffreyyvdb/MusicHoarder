// Serves a production build the way the deployed site is served, so Lighthouse numbers taken here
// carry over: HTTP/2 over TLS, brotli on the HTML, and the CDN's four-hour browser cache on files
// that set none. Also stands in for the API (version, setup status) and for the analytics host, so
// a measurement runs the real analytics scripts without adding visits to the real statistics.
//
//   node perf/lighthouse/edge.mjs <build dir> [https port] [folder with script.js and recorder.js]
import { execFileSync, spawn } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, rmSync } from 'node:fs';
import http from 'node:http';
import http2 from 'node:http2';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { brotliCompressSync, constants } from 'node:zlib';

const [build, port = '8443', analyticsDir] = process.argv.slice(2);
if (!build) throw new Error('usage: edge.mjs <build dir> [https port] [analytics scripts dir]');
const edge = Number(port);
const [analytics, app, api] = [edge + 1, edge + 2, edge + 3];
const host = '127.0.0.1';

const certDir = mkdtempSync(join(tmpdir(), 'mh-lh-'));
execFileSync(
  'openssl',
  `req -x509 -newkey rsa:2048 -nodes -days 2 -subj /CN=localhost -keyout ${certDir}/k -out ${certDir}/c`.split(
    ' '
  ),
  { stdio: 'ignore' }
);
const tls = { key: readFileSync(`${certDir}/k`), cert: readFileSync(`${certDir}/c`) };
rmSync(certDir, { recursive: true });

http
  .createServer((req, res) => {
    res.setHeader('content-type', 'application/json');
    if (req.url.includes('version')) return res.end('{"version":"2.0.0"}');
    if (req.url.includes('setup')) {
      return res.end('{"setupRequired":false,"passwordLoginEnabled":true}');
    }
    res.statusCode = 404;
    res.end('{}');
  })
  .listen(api, host);

const withAnalytics = analyticsDir && existsSync(join(analyticsDir, 'script.js'));
if (withAnalytics) {
  http2
    .createSecureServer({ ...tls, allowHTTP1: true }, (req, res) => {
      res.setHeader('access-control-allow-origin', '*');
      res.setHeader('access-control-allow-headers', '*');
      const file = /^\/(script|recorder)\.js$/.exec(req.url)?.[0];
      if (!file) return res.end('{}');
      res.setHeader('content-type', 'text/javascript');
      res.setHeader('content-encoding', 'br');
      res.setHeader('cache-control', 'public, max-age=14400');
      res.end(brotliCompressSync(readFileSync(join(analyticsDir, file))));
    })
    .listen(analytics, host);
}

const analyticsUrl = `https://localhost:${analytics}`;
const child = spawn('bun', ['index.js'], {
  cwd: resolve(build),
  stdio: 'inherit',
  env: {
    ...process.env,
    NODE_ENV: 'production',
    HOST: host,
    PORT: String(app),
    PROTOCOL_HEADER: 'x-forwarded-proto',
    HOST_HEADER: 'x-forwarded-host',
    'services__musichoarder-api__http__0': `http://${host}:${api}`,
    ...(withAnalytics && {
      PUBLIC_UMAMI_WEBSITE_ID: '00000000-0000-0000-0000-000000000000',
      PUBLIC_UMAMI_SRC: `${analyticsUrl}/script.js`,
      PUBLIC_UMAMI_RECORDER_SRC: `${analyticsUrl}/recorder.js`
    })
  }
});

const HOP = new Set(['connection', 'keep-alive', 'transfer-encoding', 'upgrade']);
http2
  .createSecureServer({ ...tls, allowHTTP1: true }, (req, res) => {
    const headers = Object.fromEntries(
      Object.entries(req.headers).filter(([k]) => !k.startsWith(':') && !HOP.has(k))
    );
    headers['x-forwarded-proto'] = 'https';
    headers['x-forwarded-host'] = `localhost:${edge}`;
    const upstream = http.request(
      // A new connection each time: Bun closes idle ones, and a request sent into one that is
      // closing would come back as a 502 for a stylesheet or a script.
      { host, port: app, path: req.url, method: req.method, headers, agent: false },
      (up) => {
        const out = Object.fromEntries(Object.entries(up.headers).filter(([k]) => !HOP.has(k)));
        const html = (out['content-type'] ?? '').includes('text/html');
        if (!html) {
          out['cache-control'] ??= 'max-age=14400';
          res.writeHead(up.statusCode, out);
          up.pipe(res);
          return;
        }
        const parts = [];
        up.on('data', (d) => parts.push(d)).on('end', () => {
          let body = Buffer.concat(parts);
          if (!out['content-encoding'] && /\bbr\b/.test(req.headers['accept-encoding'] ?? '')) {
            body = brotliCompressSync(body, { params: { [constants.BROTLI_PARAM_QUALITY]: 4 } });
            out['content-encoding'] = 'br';
          }
          out['content-length'] = body.length;
          res.writeHead(up.statusCode, out);
          res.end(body);
        });
      }
    );
    upstream.on('error', (error) => {
      console.error(`502 ${req.url}: ${error.message}`);
      res.statusCode = 502;
      res.end();
    });
    req.pipe(upstream);
  })
  .listen(edge, host, () => console.log(`https://localhost:${edge}`));

for (const signal of ['SIGINT', 'SIGTERM']) {
  process.on(signal, () => {
    child.kill();
    process.exit(0);
  });
}
child.on('exit', () => process.exit(1));
