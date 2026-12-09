// Overgain update server (Cloudflare Worker).
//
// GET /overgain/latest.json returns the update manifest the app reads (the LATEST variable in
// wrangler.toml, refreshed for each release from dist\latest.json). Each request also writes one
// data point - the app version from the User-Agent "Overgain/x.y.z" - to Workers Analytics Engine,
// which gives "how many copies checked in per day, by version". No IP address, ID or other request
// data is stored.

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    if (request.method !== 'GET' || url.pathname !== '/overgain/latest.json') {
      return new Response('Not found', { status: 404 });
    }
    const app = /^Overgain\/([0-9A-Za-z.\-]{1,32})/.exec(request.headers.get('User-Agent') || '');
    if (app && env.CHECKS) env.CHECKS.writeDataPoint({ blobs: [app[1]], indexes: [app[1]] });
    return new Response(env.LATEST, {
      headers: { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' },
    });
  },
};
