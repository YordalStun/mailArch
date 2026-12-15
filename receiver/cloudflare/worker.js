// MailArch Forward Receiver: a Cloudflare Email Worker.
//
// Cloudflare Email Routing hands every message sent to your domain to `email()` below, which
// stores the original bytes in an R2 bucket, filed by the address it was sent to. MailArch on
// your PC pulls them over HTTPS (`fetch()` below, protected by API_TOKEN) and deletes each one
// once it is safely archived. Nothing here needs a server or an open port at home.
//
// Bindings (see wrangler.toml): MAIL = R2 bucket, API_TOKEN = secret, ALLOWED = optional list of
// accepted addresses ("me@x.com, *@x.com"); empty accepts every address routed here.

export const VERSION = "1";
const MAX_BYTES = 25 * 1024 * 1024; // Email Routing's inbound limit
const PREFIX = "mail/";

export default {
  async email(message, env) {
    const to = String(message.to || "").trim().toLowerCase();
    if (!isAllowed(to, env.ALLOWED)) {
      message.setReject("Unknown address");
      return;
    }
    if (message.rawSize > MAX_BYTES) {
      message.setReject("Message too large");
      return;
    }
    const raw = await new Response(message.raw).arrayBuffer();
    const received = new Date().toISOString();
    const key = `${PREFIX}${encodeURIComponent(to)}/${received}-${crypto.randomUUID()}.eml`;
    await env.MAIL.put(key, raw, {
      customMetadata: {
        to,
        from: clip(message.from, 300),
        received,
        // Kept raw (possibly =?utf-8?...?= encoded); the page decodes it. R2 allows 2 KB of metadata.
        subject: clip(message.headers.get("subject"), 700),
      },
    });
  },

  async fetch(request, env) {
    const url = new URL(request.url);
    if (url.pathname === "/" || url.pathname === "/index.html") return html(PAGE);
    if (!url.pathname.startsWith("/api/")) return json({ error: "Not found" }, 404);
    if (!authorized(request, env)) return json({ error: "Wrong or missing token" }, 401);

    try {
      switch (`${request.method} ${url.pathname}`) {
        case "GET /api/info":
          return json({ version: VERSION, addresses: await addresses(env) });
        case "GET /api/list":
          return json(await list(env, url.searchParams));
        case "GET /api/raw": {
          const obj = await env.MAIL.get(keyParam(url));
          if (!obj) return json({ error: "Not found" }, 404);
          return new Response(obj.body, { headers: { "content-type": "message/rfc822", "cache-control": "no-store" } });
        }
        case "POST /api/delete": {
          const body = await request.json();
          const keys = Array.isArray(body?.keys) ? body.keys.filter((k) => typeof k === "string" && k.startsWith(PREFIX)) : [];
          if (keys.length > 1000) return json({ error: "At most 1000 keys per call" }, 400);
          if (keys.length) await env.MAIL.delete(keys);
          return json({ deleted: keys.length });
        }
        default:
          return json({ error: "Not found" }, 404);
      }
    } catch (e) {
      return json({ error: String(e?.message || e) }, 400);
    }
  },
};

export function isAllowed(to, allowed) {
  const rules = String(allowed || "").split(",").map((s) => s.trim().toLowerCase()).filter(Boolean);
  if (rules.length === 0) return to.includes("@");
  return rules.some((r) => (r.startsWith("*@") ? to.endsWith(r.slice(1)) : r === to));
}

function authorized(request, env) {
  const want = String(env.API_TOKEN || "").trim();
  if (want.length < 16) return false; // never open without a real token
  const got = (request.headers.get("authorization") || "").replace(/^Bearer\s+/i, "").trim();
  if (got.length !== want.length) return false;
  let diff = 0;
  for (let i = 0; i < want.length; i++) diff |= want.charCodeAt(i) ^ got.charCodeAt(i);
  return diff === 0;
}

function keyParam(url) {
  const key = url.searchParams.get("key") || "";
  if (!key.startsWith(PREFIX)) throw new Error("Bad key");
  return key;
}

async function list(env, params) {
  const address = (params.get("address") || "").trim().toLowerCase();
  const limit = Math.min(Math.max(parseInt(params.get("limit") || "500", 10) || 500, 1), 1000);
  const res = await env.MAIL.list({
    prefix: address ? `${PREFIX}${encodeURIComponent(address)}/` : PREFIX,
    cursor: params.get("cursor") || undefined,
    limit,
    include: ["customMetadata"],
  });
  return {
    items: res.objects.map((o) => ({
      key: o.key,
      size: o.size,
      uploaded: o.uploaded instanceof Date ? o.uploaded.toISOString() : o.uploaded,
      ...(o.customMetadata || {}),
    })),
    cursor: res.truncated ? res.cursor : null,
  };
}

async function addresses(env) {
  const counts = new Map();
  let cursor;
  for (let page = 0; page < 50; page++) {
    const res = await env.MAIL.list({ prefix: PREFIX, cursor, limit: 1000 });
    for (const o of res.objects) {
      const enc = o.key.slice(PREFIX.length, o.key.indexOf("/", PREFIX.length));
      const a = counts.get(enc) || { address: decodeURIComponent(enc), count: 0, bytes: 0 };
      a.count++;
      a.bytes += o.size;
      counts.set(enc, a);
    }
    if (!res.truncated) break;
    cursor = res.cursor;
  }
  return [...counts.values()].sort((a, b) => a.address.localeCompare(b.address));
}

function clip(s, n) {
  s = String(s || "");
  return s.length > n ? s.slice(0, n) : s;
}

function json(data, status = 200) {
  return new Response(JSON.stringify(data), {
    status,
    headers: { "content-type": "application/json; charset=utf-8", "cache-control": "no-store" },
  });
}

function html(body) {
  return new Response(body, {
    headers: {
      "content-type": "text/html; charset=utf-8",
      "cache-control": "no-store",
      "content-security-policy": "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'",
      "x-frame-options": "DENY",
      "referrer-policy": "no-referrer",
    },
  });
}

// A small page to see what has arrived, mainly to read the confirmation codes Gmail and others
// send before they start forwarding. It runs in your browser and uses the same token as MailArch.
const PAGE = `<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>MailArch Forward Receiver</title>
<style>
:root{color-scheme:light dark;font:14px/1.45 "Segoe UI",system-ui,sans-serif}
body{margin:0;padding:24px;max-width:1100px;margin:auto}
h1{font-size:22px;margin:0 0 4px}p{color:#777;margin:0 0 16px}
input,button{font:inherit;padding:6px 10px;border-radius:6px;border:1px solid #8886}
button{cursor:pointer;background:#0f6cbd;color:#fff;border-color:#0f6cbd}
table{width:100%;border-collapse:collapse;margin-top:16px}td,th{padding:7px 8px;border-bottom:1px solid #8883;text-align:left;vertical-align:top}
th{font-weight:600;color:#777}tr.sel{background:#0f6cbd22}td.s{cursor:pointer}
pre{white-space:pre-wrap;word-break:break-word;background:#8881;padding:12px;border-radius:8px;max-height:60vh;overflow:auto}
.chip{display:inline-block;padding:1px 8px;border-radius:9px;background:#8882;margin:2px 4px 2px 0}
</style></head><body>
<h1>MailArch Forward Receiver</h1>
<p>Mail that has arrived and not yet been collected by MailArch. Click a row to read it (for example to find a forwarding confirmation code).</p>
<div><input id="t" type="password" placeholder="Receiver token" size="40"> <button id="go">Show mail</button></div>
<div id="addr"></div>
<table id="tbl" hidden><thead><tr><th>Received</th><th>To</th><th>From</th><th>Subject</th></tr></thead><tbody></tbody></table>
<pre id="raw" hidden></pre>
<script>
const $=s=>document.querySelector(s);
$("#t").value=localStorage.getItem("mailarch-token")||"";
function hdr(){return {authorization:"Bearer "+$("#t").value.trim()}}
function esc(s){return String(s??"").replace(/[&<>"]/g,c=>({"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;"}[c]))}
function words(s){return String(s||"").replace(/=\\?([^?]+)\\?([bqBQ])\\?([^?]*)\\?=/g,(m,cs,enc,txt)=>{try{let bytes;
 if(enc.toUpperCase()==="B"){bytes=Uint8Array.from(atob(txt),c=>c.charCodeAt(0))}else{const t=txt.replace(/_/g," ");bytes=[];for(let i=0;i<t.length;i++){if(t[i]==="="){bytes.push(parseInt(t.substr(i+1,2),16));i+=2}else bytes.push(t.charCodeAt(i))}bytes=new Uint8Array(bytes)}
 return new TextDecoder(cs).decode(bytes)}catch{return m}}).replace(/\\?=\\s+=\\?/g,"?==?")}
async function load(){
 localStorage.setItem("mailarch-token",$("#t").value.trim());
 const r=await fetch("/api/list?limit=1000",{headers:hdr()});
 if(!r.ok){alert(r.status===401?"Wrong token.":"Error "+r.status);return}
 const d=await r.json();const items=d.items.sort((a,b)=>String(b.received).localeCompare(String(a.received))).slice(0,200);
 const i=await (await fetch("/api/info",{headers:hdr()})).json();
 $("#addr").innerHTML=i.addresses.map(a=>'<span class="chip">'+esc(a.address)+" · "+a.count+"</span>").join("")||"<p>Nothing waiting.</p>";
 $("#tbl").hidden=!items.length;
 $("#tbl tbody").innerHTML=items.map(m=>'<tr data-k="'+esc(m.key)+'"><td>'+esc(new Date(m.received||m.uploaded).toLocaleString())+"</td><td>"+esc(m.to)+"</td><td>"+esc(m.from)+'</td><td class="s">'+esc(words(m.subject)||"(no subject)")+"</td></tr>").join("");
 document.querySelectorAll("#tbl tbody tr").forEach(tr=>tr.onclick=async()=>{
  document.querySelectorAll("tr.sel").forEach(x=>x.classList.remove("sel"));tr.classList.add("sel");
  const x=await fetch("/api/raw?key="+encodeURIComponent(tr.dataset.k),{headers:hdr()});
  $("#raw").hidden=false;$("#raw").textContent=new TextDecoder().decode(await x.arrayBuffer());$("#raw").scrollIntoView()});
}
$("#go").onclick=load;if($("#t").value)load();
</script></body></html>`;
