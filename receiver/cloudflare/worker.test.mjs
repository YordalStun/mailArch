// Tests for worker.js with an in-memory stand-in for R2. Run: node --test receiver/cloudflare/worker.test.mjs
import test from "node:test";
import assert from "node:assert/strict";
import worker, { isAllowed } from "./worker.js";

class FakeR2 {
  constructor() { this.map = new Map(); }
  async put(key, value, opts) { this.map.set(key, { body: new Uint8Array(value), size: value.byteLength, uploaded: new Date(), customMetadata: opts?.customMetadata }); }
  async get(key) { const o = this.map.get(key); return o ? { body: o.body } : null; }
  async delete(keys) { for (const k of [].concat(keys)) this.map.delete(k); }
  async list({ prefix = "", cursor, limit = 1000 }) {
    const all = [...this.map.keys()].filter((k) => k.startsWith(prefix)).sort();
    const start = cursor ? Number(cursor) : 0;
    const page = all.slice(start, start + limit);
    const truncated = start + limit < all.length;
    return { objects: page.map((k) => ({ key: k, ...this.map.get(k) })), truncated, cursor: truncated ? String(start + limit) : undefined };
  }
}

const TOKEN = "t0ken-that-is-long-enough-1234";
const env = () => ({ MAIL: new FakeR2(), API_TOKEN: TOKEN + "\r\n", ALLOWED: "" });

function email(to, raw, from = "sender@example.net") {
  const bytes = new TextEncoder().encode(raw);
  let rejected = null;
  return {
    to, from, rawSize: bytes.length, raw: new Blob([bytes]).stream(),
    headers: new Headers({ subject: /Subject: (.*)/.exec(raw)?.[1] ?? "" }),
    setReject(r) { rejected = r; }, get rejected() { return rejected; },
  };
}
const api = (e, path, init = {}) => worker.fetch(new Request("https://r.example.workers.dev" + path,
  { ...init, headers: { authorization: "Bearer " + TOKEN, ...(init.headers || {}) } }), e);

test("stores each message byte for byte, filed by recipient", async () => {
  const e = env();
  const raw = "From: A <a@x.com>\r\nSubject: =?utf-8?B?SMOpbGxv?=\r\n\r\nBody\r\n";
  await worker.email(email("Gmail@MyDomain.com", raw), e);
  await worker.email(email("outlook@mydomain.com", "Subject: Two\r\n\r\nx"), e);

  const info = await (await api(e, "/api/info")).json();
  assert.deepEqual(info.addresses.map((a) => [a.address, a.count]), [["gmail@mydomain.com", 1], ["outlook@mydomain.com", 1]]);

  const list = await (await api(e, "/api/list?address=gmail@mydomain.com")).json();
  assert.equal(list.items.length, 1);
  assert.equal(list.items[0].to, "gmail@mydomain.com");
  assert.equal(list.items[0].from, "sender@example.net");
  assert.equal(list.items[0].subject, "=?utf-8?B?SMOpbGxv?=");
  assert.equal(list.cursor, null);

  const got = await api(e, "/api/raw?key=" + encodeURIComponent(list.items[0].key));
  assert.equal(await got.text(), raw);

  const del = await (await api(e, "/api/delete", { method: "POST", body: JSON.stringify({ keys: [list.items[0].key, "not-mail"] }) })).json();
  assert.equal(del.deleted, 1);
  assert.equal(e.MAIL.map.size, 1);
});

test("the API refuses a wrong, missing or unset token", async () => {
  const e = env();
  const bad = await worker.fetch(new Request("https://r/api/info", { headers: { authorization: "Bearer nope" } }), e);
  assert.equal(bad.status, 401);
  const none = await worker.fetch(new Request("https://r/api/info"), e);
  assert.equal(none.status, 401);
  const unset = await worker.fetch(new Request("https://r/api/info", { headers: { authorization: "Bearer " } }), { ...e, API_TOKEN: "" });
  assert.equal(unset.status, 401);
  const page = await worker.fetch(new Request("https://r/"), e);
  assert.equal(page.status, 200);
  assert.match(await page.text(), /MailArch Forward Receiver/);
});

test("lists in pages and only deletes stored mail keys", async () => {
  const e = env();
  for (let i = 0; i < 5; i++) await worker.email(email("a@d.com", `Subject: ${i}\r\n\r\n${i}`), e);
  const p1 = await (await api(e, "/api/list?address=a@d.com&limit=2")).json();
  assert.equal(p1.items.length, 2);
  const p2 = await (await api(e, "/api/list?address=a@d.com&limit=2&cursor=" + p1.cursor)).json();
  assert.equal(p2.items.length, 2);
  const bad = await api(e, "/api/raw?key=../secret");
  assert.equal(bad.status, 400);
});

test("allow list and size limit reject at the door", async () => {
  assert.ok(isAllowed("x@d.com", ""));
  assert.ok(isAllowed("me@d.com", "me@d.com, *@other.com"));
  assert.ok(isAllowed("any@other.com", "me@d.com, *@other.com"));
  assert.ok(!isAllowed("you@d.com", "me@d.com, *@other.com"));

  const e = { ...env(), ALLOWED: "me@d.com" };
  const m = email("stranger@d.com", "Subject: hi\r\n\r\n");
  await worker.email(m, e);
  assert.equal(m.rejected, "Unknown address");
  assert.equal(e.MAIL.map.size, 0);

  const big = email("me@d.com", "Subject: big\r\n\r\n");
  Object.defineProperty(big, "rawSize", { value: 26 * 1024 * 1024 });
  await worker.email(big, e);
  assert.equal(big.rejected, "Message too large");
});

test("the page script parses", async () => {
  const page = await (await worker.fetch(new Request("https://r/"), env())).text();
  const script = /<script>([\s\S]*)<\/script>/.exec(page)[1];
  assert.doesNotThrow(() => new Function(script));
});
