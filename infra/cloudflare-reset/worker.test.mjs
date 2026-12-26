import assert from "node:assert/strict";
import {DatabaseSync} from "node:sqlite";
import {test} from "node:test";
import worker,{sync} from "./worker.mjs";
const now=Date.now();
const current={
  meta:{api_version:"v1",generated_at:new Date(now).toISOString()},
  data:{
    latest_reset:{id:"latest",reset_type:"regular",announced_at:"2026-12-25T22:49:12.000Z",text:"Example confirmed reset.",source:{type:"x_post",author:"thsottiaux",url:"https://x.com/thsottiaux/status/2136595292728484104"}},
    scheduled_reset:{id:"scheduled",reset_type:"regular",announced_at:"2026-12-25T22:49:12.000Z",text:"Example scheduled reset.",source:{type:"x_post",author:"thsottiaux",url:"https://x.com/thsottiaux/status/2136595292728484104"},status:"scheduled",scheduled_for:"2026-12-27T00:00:00.000Z"},
    active_watch:null,stats:{total:2,last_reset_at:"2026-12-25T22:49:12.000Z",days_since_last:0,avg_interval_days:null}
  }
};
const app=(generated=now-5000,id="2136595292728484104")=>{
 const v=structuredClone({data:current.data,meta:current.meta});
 v.meta.generated_at=new Date(generated).toISOString();
 v.data.scheduled_reset.id=id;
 return v;
};
const fetcher=(api, status=200)=>async (url,opts)=>{
 assert.equal(url,"https://codex-resets.com/api/v1/status");assert.equal(opts.redirect,"error");
 return new Response(JSON.stringify(api),{status,headers:{"content-type":"application/json"}});
};
class D1 {
 constructor(){this.sqlite=new DatabaseSync(":memory:");}
 prepare(sql){const s=this.sqlite.prepare(sql);let params=[];const p={bind(...xs){params=xs;return p;},async run(){let r=s.run(...params);return{meta:{changes:Number(r.changes)}}},async first(){return s.get(...params)||null}};return p;}
}
const request=(method="GET",path="/status.json")=>new Request("https://example.workers.dev"+path,{method});
test("real shape and scheduled readback",async()=>{
 const db=new D1();assert.equal(await sync(db,fetcher(app()),()=>now),true);
 const res=await worker.fetch(request(),{DB:db});assert.equal(res.status,200);
 const v=await res.json();assert.equal(v.source,"https://codex-resets.com/api/v1/status");assert.equal(v.data.scheduled_reset.scheduled_for,"2026-12-27T00:00:00.000Z");
});
test("newer B then old A never regresses, even with newer fetch time",async()=>{
 const db=new D1();await sync(db,fetcher(app(now-5000,"B")),()=>now);
 assert.equal(await sync(db,fetcher(app(now-6000,"A")),()=>now+1000),false);
 const v=await(await worker.fetch(request(),{DB:db})).json();assert.equal(v.data.scheduled_reset.id,"B");
});
test("equal generation conflict rejected and identical valid heartbeat may refresh",async()=>{
 const db=new D1();await sync(db,fetcher(app(now-5000,"B")),()=>now);
 assert.equal(await sync(db,fetcher(app(now-5000,"A")),()=>now+1000),false);
 assert.equal(await sync(db,fetcher(app(now-5000,"B")),()=>now+2000),true);
 const v=await(await worker.fetch(request(),{DB:db})).json();assert.equal(v.data.scheduled_reset.id,"B");
});
test("expired, malformed, non-200 do not update",async()=>{
 const db=new D1();await sync(db,fetcher(app()),()=>now);
 for(const f of [fetcher(app(now-3600001)),fetcher({bad:true}),fetcher(app(),429)])
   await assert.rejects(sync(db,f,()=>now));
 const v=await(await worker.fetch(request(),{DB:db})).json();assert.equal(v.upstreamSuccessAtUtc,new Date(now).toISOString());
});
test("missing/stale read returns 503; endpoint cannot be used as forward proxy",async()=>{
 const db=new D1();assert.equal((await worker.fetch(request(),{DB:db})).status,503);
 await sync(db,fetcher(app()),()=>now);
 db.sqlite.exec("UPDATE snapshot SET origin_ms=0");
 assert.equal((await worker.fetch(request(),{DB:db})).status,503);
 assert.equal((await worker.fetch(request("POST"),{DB:db})).status,405);
 assert.equal((await worker.fetch(request("GET","/status.json?url=https://example.org"),{DB:db})).status,404);
});
