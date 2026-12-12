/**
 * LanChat file store: a small Cloudflare Worker in front of one R2 bucket.
 *
 * Files arrive already end-to-end encrypted by LanChat (AES-GCM per chunk with a per-file key that only the chat
 * members have), so this Worker and R2 only ever see ciphertext. Its jobs are access control and keeping the bill
 * at zero:
 *
 *   - Access: every request names a workspace id and carries that workspace's bearer token (derived from the
 *     workspace secret on the PCs). The Worker only stores SHA-256 hashes of the tokens (secret WORKSPACES).
 *   - Storage cap: a D1 ledger reserves space atomically before every upload, so the total can never exceed
 *     QUOTA_BYTES (5 GB, half of R2's free 10 GB) however many PCs upload at once. When full it answers 507 and
 *     the PCs fall back to Firebase.
 *   - Operation caps: at most DAILY_PUTS uploads (R2 class A) and DAILY_GETS reads (class B) per day, well under the
 *     free monthly allowances.
 *   - Expiry: every object expires after at most MAX_TTL_DAYS; an hourly cron deletes expired objects (the bucket
 *     also has a lifecycle rule as a second safety net). PCs delete files as soon as everyone has them.
 *
 * API (all under /v1/{ws}/…, ws = 32 hex chars, Authorization: Bearer <token>):
 *   PUT    /v1/{ws}/{id}     body = file bytes (Content-Length required), optional X-Ttl-Days
 *   GET    /v1/{ws}/{id}     optional Range: bytes=a-b   → 200/206
 *   HEAD   /v1/{ws}/{id}
 *   DELETE /v1/{ws}/{id}
 *   GET    /v1/{ws}/usage    → { used, quota, count }
 */

export interface Env {
  FILES: R2Bucket;
  DB: D1Database;
  /** JSON object { "<ws>": "<sha-256 hex of that workspace's token>" } (Worker secret). */
  WORKSPACES: string;
  QUOTA_BYTES: string;
  MAX_OBJECT_BYTES: string;
  MAX_TTL_DAYS: string;
  DAILY_PUTS: string;
  DAILY_GETS: string;
}

const PATH = /^\/v1\/([0-9a-f]{32})\/(usage|[0-9a-f]{32})$/;
const DAY_MS = 86_400_000;

const json = (status: number, body: unknown): Response =>
  new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json", "cache-control": "no-store" } });

const num = (v: string | undefined, fallback: number): number => {
  const n = Number(v);
  return Number.isFinite(n) && n > 0 ? n : fallback;
};

async function sha256Hex(text: string): Promise<string> {
  const digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(text));
  return [...new Uint8Array(digest)].map((b) => b.toString(16).padStart(2, "0")).join("");
}

function sameText(a: string, b: string): boolean {
  if (a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
  return diff === 0;
}

async function authorized(req: Request, env: Env, ws: string): Promise<boolean> {
  let map: Record<string, string>;
  try {
    map = JSON.parse(env.WORKSPACES || "{}");
  } catch {
    return false;
  }
  const want = map[ws];
  const auth = req.headers.get("authorization") ?? "";
  if (!want || !auth.startsWith("Bearer ")) return false;
  return sameText(await sha256Hex(auth.slice(7).trim()), want.toLowerCase());
}

/** Counts one operation of today; false once the daily cap is passed. */
async function allowOp(env: Env, kind: "put" | "get", cap: number): Promise<boolean> {
  const day = new Date().toISOString().slice(0, 10);
  const row = await env.DB.prepare(
    `INSERT INTO ops (day, kind, n) VALUES (?1, ?2, 1)
     ON CONFLICT(day, kind) DO UPDATE SET n = n + 1
     RETURNING n`,
  ).bind(day, kind).first<{ n: number }>();
  return (row?.n ?? 0) <= cap;
}

function parseRange(header: string | null): { offset: number; length?: number } | null | "bad" {
  if (!header) return null;
  const m = /^bytes=(\d+)-(\d*)$/.exec(header.trim());
  if (!m) return "bad";
  const start = Number(m[1]);
  if (m[2] === "") return { offset: start };
  const end = Number(m[2]);
  return end < start ? "bad" : { offset: start, length: end - start + 1 };
}

async function put(req: Request, env: Env, ws: string, key: string): Promise<Response> {
  const len = Number(req.headers.get("content-length") ?? "NaN");
  if (!Number.isSafeInteger(len) || len <= 0) return json(411, { error: "Content-Length required" });
  if (len > num(env.MAX_OBJECT_BYTES, 30_000_000)) return json(413, { error: "file too large" });
  if (!(await allowOp(env, "put", num(env.DAILY_PUTS, 20_000)))) return json(429, { error: "daily upload limit reached" });

  const now = Date.now();
  const maxTtl = num(env.MAX_TTL_DAYS, 15);
  const ttl = Math.min(num(req.headers.get("x-ttl-days") ?? undefined, maxTtl), maxTtl);
  const quota = num(env.QUOTA_BYTES, 5_000_000_000);

  // Atomic reservation: only inserted when everything stored (and reserved) plus this file fits the quota.
  const res = await env.DB.prepare(
    `INSERT INTO objects (key, ws, size, created, expires, done)
     SELECT ?1, ?2, ?3, ?4, ?5, 0
     WHERE (SELECT COALESCE(SUM(size), 0) FROM objects WHERE key <> ?1) + ?3 <= ?6
     ON CONFLICT(key) DO UPDATE SET size = excluded.size, expires = excluded.expires, done = 0`,
  ).bind(key, ws, len, now, now + ttl * DAY_MS, quota).run();
  if (!res.meta.changes) return json(507, { error: "storage full", quota });

  try {
    await env.FILES.put(key, req.body, { httpMetadata: { contentType: "application/octet-stream" } });
  } catch (e) {
    await env.DB.prepare("DELETE FROM objects WHERE key = ?1").bind(key).run();
    return json(502, { error: "upload failed", detail: String(e) });
  }
  await env.DB.prepare("UPDATE objects SET done = 1 WHERE key = ?1").bind(key).run();
  return json(200, { size: len, expires: now + ttl * DAY_MS });
}

async function get(req: Request, env: Env, key: string): Promise<Response> {
  if (!(await allowOp(env, "get", num(env.DAILY_GETS, 150_000)))) return json(429, { error: "daily download limit reached" });
  const headers = new Headers({ "content-type": "application/octet-stream", "accept-ranges": "bytes", "cache-control": "no-store" });
  if (req.method === "HEAD") {
    const head = await env.FILES.head(key);
    if (!head) return json(404, { error: "not found" });
    headers.set("content-length", String(head.size));
    return new Response(null, { headers });
  }
  const range = parseRange(req.headers.get("range"));
  if (range === "bad") return json(416, { error: "bad range" });
  let obj: R2ObjectBody | null;
  try {
    obj = await env.FILES.get(key, range ? { range } : undefined);
  } catch {
    return json(416, { error: "range not satisfiable" });
  }
  if (!obj) return json(404, { error: "not found" });
  if (!range) return new Response(obj.body, { headers });
  const start = range.offset;
  const end = range.length === undefined ? obj.size - 1 : Math.min(start + range.length, obj.size) - 1;
  if (start >= obj.size) return json(416, { error: "range not satisfiable" });
  headers.set("content-range", `bytes ${start}-${end}/${obj.size}`);
  return new Response(obj.body, { status: 206, headers });
}

async function remove(env: Env, key: string): Promise<Response> {
  await env.FILES.delete(key);
  await env.DB.prepare("DELETE FROM objects WHERE key = ?1").bind(key).run();
  return json(200, { deleted: true });
}

async function usage(env: Env): Promise<Response> {
  const row = await env.DB.prepare("SELECT COALESCE(SUM(size), 0) AS used, COUNT(*) AS count FROM objects")
    .first<{ used: number; count: number }>();
  return json(200, { used: row?.used ?? 0, count: row?.count ?? 0, quota: num(env.QUOTA_BYTES, 5_000_000_000) });
}

/** Deletes expired objects and reservations whose upload never finished. */
async function sweep(env: Env): Promise<void> {
  const now = Date.now();
  for (let round = 0; round < 10; round++) {
    const { results } = await env.DB.prepare(
      "SELECT key FROM objects WHERE expires < ?1 OR (done = 0 AND created < ?2) LIMIT 500",
    ).bind(now, now - 3_600_000).all<{ key: string }>();
    if (!results.length) break;
    const keys = results.map((r) => r.key);
    await env.FILES.delete(keys);
    await env.DB.batch(keys.map((k) => env.DB.prepare("DELETE FROM objects WHERE key = ?1").bind(k)));
  }
  const old = new Date(now - 40 * DAY_MS).toISOString().slice(0, 10);
  await env.DB.prepare("DELETE FROM ops WHERE day < ?1").bind(old).run();
}

export default {
  async fetch(req: Request, env: Env): Promise<Response> {
    const url = new URL(req.url);
    if (url.pathname === "/") return new Response("LanChat file store", { headers: { "content-type": "text/plain" } });
    const m = PATH.exec(url.pathname);
    if (!m) return json(404, { error: "not found" });
    const [, ws, rest] = m;
    if (!(await authorized(req, env, ws))) return json(401, { error: "unauthorized" });
    if (rest === "usage") return req.method === "GET" ? usage(env) : json(405, { error: "method not allowed" });
    const key = `${ws}/${rest}`;
    switch (req.method) {
      case "PUT":
        return put(req, env, ws, key);
      case "GET":
      case "HEAD":
        return get(req, env, key);
      case "DELETE":
        return remove(env, key);
      default:
        return json(405, { error: "method not allowed" });
    }
  },

  async scheduled(_event: ScheduledController, env: Env): Promise<void> {
    await sweep(env);
  },
} satisfies ExportedHandler<Env>;
