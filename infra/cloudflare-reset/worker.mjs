const SOURCE = "https://codex-resets.com/api/v1/status";
const LIMIT = 65536, TTL = 3600000, FUTURE = 300000;
const UA = "CodexQuotaTray-public-reset-mirror/1 (+https://github.com/breakingtime126/CodexQuotaTray)";
const SCHEMA = "CREATE TABLE IF NOT EXISTS snapshot (id INTEGER PRIMARY KEY CHECK(id=1), origin_ms INTEGER NOT NULL, success_ms INTEGER NOT NULL, data_hash TEXT NOT NULL, body TEXT NOT NULL) STRICT";
const UPSERT = "INSERT INTO snapshot(id,origin_ms,success_ms,data_hash,body) VALUES(1,?,?,?,?) ON CONFLICT(id) DO UPDATE SET origin_ms=excluded.origin_ms, success_ms=excluded.success_ms, data_hash=excluded.data_hash, body=excluded.body WHERE excluded.success_ms>snapshot.success_ms AND (excluded.origin_ms>snapshot.origin_ms OR (excluded.origin_ms=snapshot.origin_ms AND excluded.data_hash=snapshot.data_hash))";
function require(ok){ if (!ok) throw new Error("invalid public reset snapshot"); }
function obj(v, keys){ require(v && typeof v === "object" && !Array.isArray(v) && Object.keys(v).sort().join(" ")===keys.split(" ").sort().join(" ")); }
function str(v,max,empty=false){require(typeof v==="string" && v.length<=max && (empty || v.trim().length>0) && !/[\x00-\x08\x0b\x0c\x0e-\x1f]/.test(v));}
function time(v){str(v,64);require(/^\d{4}-\d\d-\d\dT.+(?:Z|[+-]\d\d:\d\d)$/.test(v));const t=Date.parse(v);require(Number.isFinite(t)&&new Date(t).getUTCFullYear()>=2000&&new Date(t).getUTCFullYear()<=2100);return t;}
function fresh(t,now){return Number.isFinite(t)&&now-t<TTL&&t-now<=FUTURE;}
function source(s){require(s&&typeof s==="object");if(s.type==="x_post"){obj(s,Object.hasOwn(s,"url")?"type author url":"type author");require(s.author==="thsottiaux");if(s.url!==null&&s.url!==undefined){str(s.url,512);require(/^https:\/\/(?:www\.)?(?:x|twitter)\.com\/thsottiaux\/status\/[0-9]{1,32}$/i.test(s.url));}}else if(s.type==="observed"){obj(s,Object.hasOwn(s,"url")?"type url":"type");if(Object.hasOwn(s,"url")){str(s.url,512);require(/^[A-Za-z][A-Za-z0-9+.-]*:/.test(s.url));}}else require(false);}
function validate(api,now){
  obj(api,"data meta");obj(api.meta,"api_version generated_at");require(api.meta.api_version==="v1");
  const origin=time(api.meta.generated_at);require(fresh(origin,now));
  const d=api.data;obj(d,"latest_reset scheduled_reset active_watch stats");
  for(const k of ["latest_reset","scheduled_reset"]){const r=d[k];if(r===null)continue;obj(r,"id reset_type announced_at text source"+(k==="scheduled_reset"?" status scheduled_for":""));str(r.id,64);require(["regular","banked"].includes(r.reset_type));time(r.announced_at);str(r.text,4096,true);source(r.source);if(k==="scheduled_reset"){require(r.status==="scheduled");if(r.scheduled_for!==null)time(r.scheduled_for);}}
  if(d.active_watch!==null){const w=d.active_watch;obj(w,"level reset_chance_percent forecast_window observed_at expires_at text source");require(["elevated","strong"].includes(w.level));require(w.reset_chance_percent===null||(Number.isInteger(w.reset_chance_percent)&&w.reset_chance_percent>=0&&w.reset_chance_percent<=100));str(w.forecast_window,160);require(time(w.expires_at)>time(w.observed_at));str(w.text,4096,true);source(w.source);}
  const s=d.stats;obj(s,"total last_reset_at days_since_last avg_interval_days");require(Number.isInteger(s.total)&&s.total>=0&&s.total<=2147483647);if(s.last_reset_at!==null)time(s.last_reset_at);for(const k of ["days_since_last","avg_interval_days"])require(s[k]===null||(typeof s[k]==="number"&&Number.isFinite(s[k])&&s[k]>=0));
  return origin;
}
function canonical(value){if(value===null || typeof value!=="object")return JSON.stringify(value);if(Array.isArray(value))return "["+value.map(canonical).join(",")+"]";return "{"+Object.keys(value).sort().map(k=>JSON.stringify(k)+":"+canonical(value[k])).join(",")+"}";}
async function bounded(r){require(r.ok&&/^application\/json(?:\s*;|$)/i.test(r.headers.get("content-type")||""));const advertised=r.headers.get("content-length");if(advertised!==null)require(/^\d+$/.test(advertised)&&Number(advertised)<=LIMIT);
  const reader=r.body.getReader();let size=0, chunks=[];try{while(true){const {done,value}=await reader.read();if(done)break;size+=value.byteLength;require(size<=LIMIT);chunks.push(value);}}catch(e){await reader.cancel().catch(()=>{});throw e;}finally{reader.releaseLock();}
  require(size>0);const data=new Uint8Array(size);let n=0;for(const c of chunks){data.set(c,n);n+=c.byteLength;}return JSON.parse(new TextDecoder("utf-8",{fatal:true,ignoreBOM:false}).decode(data));
}
function response(body,status=200,head=false){return new Response(head?null:body,{status,headers:{"content-type":"application/json; charset=utf-8","cache-control":status===200?"public, max-age=60, stale-if-error=0":"no-store","x-content-type-options":"nosniff","access-control-allow-origin":"*"}})}
function unavailable(head=false){return response('{"status":"unavailable","source":"https://codex-resets.com/"}',503,head);}
export async function sync(db,fetcher=fetch,clock=Date.now){
  const r=await fetcher(SOURCE,{redirect:"error",signal:AbortSignal.timeout(12000),headers:{"accept":"application/json","cache-control":"no-cache","user-agent":UA}});
  const api=await bounded(r);const now=clock(),origin=validate(api,now);
  const hashbuf=await crypto.subtle.digest("SHA-256",new TextEncoder().encode(canonical(api.data)));
  const hash=Array.from(new Uint8Array(hashbuf),x=>x.toString(16).padStart(2,"0")).join("");
  const body=canonical({mirrorSchemaVersion:1,upstreamSuccessAtUtc:new Date(now).toISOString(),source:SOURCE,data:api.data,meta:api.meta});
  require(new TextEncoder().encode(body).length<=LIMIT);
  await db.prepare(SCHEMA).run();
  const result=await db.prepare(UPSERT).bind(origin,now,hash,body).run();
  const changed=result.meta?.changes===1;
  console.log(changed?"public-reset-sync-updated":"public-reset-sync-kept-existing");
  return changed;
}
export default {
  async scheduled(_event,env){await sync(env.DB);},
  async fetch(req,env){
    const u=new URL(req.url);if(u.pathname!=="/status.json"||u.search)return new Response("CodexQuotaTray public reset mirror; Data: https://codex-resets.com/ (use /status.json)",{status:404,headers:{"content-type":"text/plain; charset=utf-8","cache-control":"no-store"}});
    if(req.method!=="GET"&&req.method!=="HEAD")return new Response(null,{status:405,headers:{"allow":"GET, HEAD","cache-control":"no-store"}});
    const head=req.method==="HEAD";
    try{const row=await env.DB.prepare("SELECT origin_ms,success_ms,body FROM snapshot WHERE id=1").first();const now=Date.now();if(!row||!fresh(row.origin_ms,now)||!fresh(row.success_ms,now))return unavailable(head);return response(row.body,200,head);}
    catch{return unavailable(head);}
  }
};
