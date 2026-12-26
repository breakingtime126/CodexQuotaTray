using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CodexQuota.Core;

static class ResetFeedCloudflareTests
{
    private static readonly DateTimeOffset Now = new(2026,12,26,6,21,0,TimeSpan.Zero);
    private const string SourceUrl = "https://x.com/thsottiaux/status/2136595292728484104";
    private const string Api = """{"data":{"latest_reset":{"id":"earlier","reset_type":"regular","announced_at":"2026-12-25T22:49:12.000Z","text":"Public observation","source":{"type":"observed"}},"scheduled_reset":{"id":"2136595292728484104","status":"scheduled","reset_type":"regular","announced_at":"2026-12-25T22:49:48.000Z","scheduled_for":"2026-12-27T00:00:00.000Z","text":"Public advance notice","source":{"type":"x_post","author":"thsottiaux","url":"https://x.com/thsottiaux/status/2136595292728484104"}},"active_watch":null,"stats":{"total":1,"last_reset_at":"2026-12-25T22:49:12.000Z","days_since_last":0,"avg_interval_days":null}},"meta":{"api_version":"v1","generated_at":"2026-12-26T06:19:21.717Z"}}""";
    private static string Mirror => "{\"mirrorSchemaVersion\":1,\"upstreamSuccessAtUtc\":\"2026-12-26T06:20:20.759Z\",\"source\":\"https://codex-resets.com/api/v1/status\"," + Api.Substring(1);
    private static readonly ResetFeedSource[] Order={ResetFeedSource.Upstream,ResetFeedSource.Cloudflare,ResetFeedSource.Mirror};
    private static HttpResponseMessage Response(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    private static ResetFeedClient Leaf(ResetFeedSource source, Func<HttpRequestMessage,HttpResponseMessage> action, Func<DateTimeOffset>? now=null) =>
        new(new Handler(action),utcNow:now??(()=>Now),disableCache:true,source:source,endpoint:ResetFeedClient.GetEndpoint(source),
            requireMirror:ResetFeedClient.IsMirrorSource(source),requireUpstreamFreshness:source==ResetFeedSource.Upstream);
    private static byte[] Bytes(string text)=>Encoding.UTF8.GetBytes(text);
    private static byte[] Envelope(ResetFeedFileRequest request, string data, string meta, string extra="")=>Bytes(
        "{\"schemaVersion\":1,\"requestId\":"+JsonSerializer.Serialize(request.RequestId)+",\"status\":\"Success\",\"fetchedAtUtc\":"+JsonSerializer.Serialize(request.StartedAtUtc.ToString("O"))+
        ",\"httpStatus\":200,\"etag\":null,\"retryAfterSeconds\":null,\"errorCode\":null,\"data\":"+data+",\"meta\":"+meta+extra+"}");
    public static void Register(Action<string,Action> test,Action<string,Func<Task>> asyncTest)
    {
        asyncTest("reset Cloudflare: primary then Worker then GitHub mirror, never query a later successful fallback",async()=>{
            foreach(var winner in Order)
            {
                var calls=new List<ResetFeedSource>();
                using var chain=new ResetFeedClient(Order.Select(source=>Leaf(source,req=>{
                    calls.Add(source);Check.Equal(ResetFeedClient.GetEndpoint(source),req.RequestUri);
                    return source==winner?Response(source==ResetFeedSource.Upstream?Api:Mirror):new HttpResponseMessage(HttpStatusCode.Forbidden);
                })).ToArray());
                var result=await chain.FetchAsync(); Check.True(result.IsSuccess); Check.Equal(winner,result.Source!.Value);
                Check.True(calls.SequenceEqual(Order.Take(Array.IndexOf(Order,winner)+1)));
                Check.True(calls.SequenceEqual(result.AttemptedSources!));
                Check.Equal(SourceUrl,result.Snapshot!.ScheduledReset!.SourceUrl!.AbsoluteUri);
                Check.Equal(new DateTimeOffset(2026,12,27,0,0,0,TimeSpan.Zero),result.Snapshot.ScheduledReset.ScheduledFor!.Value);
            }
        });
        asyncTest("reset Cloudflare: Worker wrong or stale schema falls through to GitHub mirror",async()=>{
            foreach(var invalid in new[]{Api,"{}",Mirror.Replace("2026-12-26T06:20:20.759Z","2026-12-26T00:00:00Z"),Mirror.Replace("https://codex-resets.com/api/v1/status","https://other.invalid/status"),Mirror.Replace("\"mirrorSchemaVersion\":1","\"mirrorSchemaVersion\":2")})
            {
                using var chain=new ResetFeedClient(Leaf(ResetFeedSource.Upstream,_=>new HttpResponseMessage(HttpStatusCode.Forbidden)),
                    Leaf(ResetFeedSource.Cloudflare,_=>Response(invalid)),Leaf(ResetFeedSource.Mirror,_=>Response(Mirror)));
                var result=await chain.FetchAsync(); Check.True(result.IsSuccess); Check.Equal(ResetFeedSource.Mirror,result.Source!.Value);
            }
        });
        asyncTest("reset Cloudflare: mirror freshness remains actual upstream success and expires instead of faking fresh data",async()=>{
            using var client=Leaf(ResetFeedSource.Cloudflare,_=>Response(Mirror)); var result=await client.FetchAsync();
            Check.True(result.IsSuccess); Check.Equal(DateTimeOffset.Parse("2026-12-26T06:20:20.759Z"),result.Snapshot!.UpstreamSuccessAtUtc!.Value);
            Check.Null(result.Snapshot.DirectGeneratedAtUtc);
            var view=ResetFeedPresentation.Create(result,Now); Check.True(view.IsVisible);Check.True(view.Latest is not null);Check.True(view.Forecast is not null);
            Check.False(ResetFeedPresentation.Create(result,result.Snapshot.UpstreamSuccessAtUtc.Value.AddHours(1)).IsVisible);
            Check.True(ResetFeedParser.TryParse(Api,out var oldSnapshot));
            var old=ResetFeedPresentation.Create(new(ResetFeedReadStatus.Success,oldSnapshot),Now);
            Check.Equal(old.EventIdentity,view.EventIdentity);Check.Equal(ResetFeedPresentation.Identity("forecast",SourceUrl),view.EventIdentity);
            using var files=new TempDirectory();var path=Path.Combine(files.Path,"ack.json");new ResetNotificationState(path).Acknowledge(old.EventIdentity);
            Check.False(new ResetNotificationState(path).IsUnread(view.EventIdentity));
        });
        asyncTest("reset Cloudflare: real file handler requires fixed anonymous mirror contract",async()=>{
            using var doc=JsonDocument.Parse(Api);int calls=0;
            using var handler=new PowerShellResetFeedHandler((request,_)=>{
                calls++;Check.Equal(ResetFeedSource.Cloudflare,request.Source);Check.Null(request.ETag);
                return Task.FromResult(Envelope(request,doc.RootElement.GetProperty("data").GetRawText(),doc.RootElement.GetProperty("meta").GetRawText(),
                    ",\"mirror\":{\"mirrorSchemaVersion\":1,\"upstreamSuccessAtUtc\":\"2026-12-26T06:20:20.759Z\",\"source\":\"https://codex-resets.com/api/v1/status\"}"));
            },()=>Now,source:ResetFeedSource.Cloudflare);
            using var client=new ResetFeedClient(handler,transport:ResetFeedTransport.PowerShell7Json,utcNow:()=>Now,
                requireMirror:true,disableCache:true,endpoint:ResetFeedClient.CloudflareEndpoint,source:ResetFeedSource.Cloudflare);
            var result=await client.FetchAsync();Check.True(result.IsSuccess);Check.Equal(1,calls);
            using var wrongHandler=new PowerShellResetFeedHandler((_,_)=>throw new TestFailure("Unexpected fetch"),()=>Now,source:ResetFeedSource.Cloudflare);
            using var http=new HttpClient(wrongHandler);
            await Check.ThrowsAsync<ResetFeedFileException>(http.GetAsync(ResetFeedClient.Endpoint));
            using var authenticated=new HttpRequestMessage(HttpMethod.Get,ResetFeedClient.CloudflareEndpoint);
            authenticated.Headers.Authorization=new AuthenticationHeaderValue("Bearer","synthetic");
            await Check.ThrowsAsync<ResetFeedFileException>(http.SendAsync(authenticated));
            var invalid=new ResetFeedFileRequest("01234567-89ab-cdef-0123-456789abcdef",Now,null){Source=ResetFeedSource.Cloudflare};
            Check.Throws<ResetFeedFileException>(()=>ResetFeedFileProtocol.Parse(Envelope(invalid,"{}","{}"),invalid,Now));
        });
        asyncTest("reset Cloudflare: original 429 respected even if mirror succeeds",async()=>{
            var at=Now;int upstream=0,worker=0;
            using var chain=new ResetFeedClient(Leaf(ResetFeedSource.Upstream,_=>{upstream++;var r=new HttpResponseMessage((HttpStatusCode)429);r.Headers.RetryAfter=new RetryConditionHeaderValue(TimeSpan.FromMinutes(15));return r;},()=>at),
                Leaf(ResetFeedSource.Cloudflare,_=>{worker++;return Response(Mirror);},()=>at),Leaf(ResetFeedSource.Mirror,_=>throw new TestFailure("Unexpected GitHub"),()=>at));
            Check.True((await chain.FetchAsync()).IsSuccess);at=Now.AddMinutes(5);var second=await chain.FetchAsync();Check.True(second.IsSuccess);
            Check.True(second.AttemptedSources!.SequenceEqual(new[]{ResetFeedSource.Cloudflare}));
            Check.Equal(ResetFeedSourceDisposition.RetryAfterSkipped,second.SourceObservations![0].Disposition);
            Check.Equal(ResetFeedSourceDisposition.NotNeeded,second.SourceObservations![2].Disposition);
            Check.Equal(1,upstream);Check.Equal(2,worker);at=Now.AddMinutes(15);Check.True((await chain.FetchAsync()).IsSuccess);Check.Equal(2,upstream);
        });
        asyncTest("reset Cloudflare: missing shared PowerShell does not attempt mirror or launch another executable",async()=>{
            using var chain=new ResetFeedClient(Leaf(ResetFeedSource.Upstream,_=>throw new ResetFeedFileException(ResetFeedFileFailure.MissingPowerShell)),
                Leaf(ResetFeedSource.Cloudflare,_=>throw new TestFailure("Unexpected fallback")),Leaf(ResetFeedSource.Mirror,_=>throw new TestFailure("Unexpected fallback")));
            var result=await chain.FetchAsync(); Check.False(result.IsSuccess);Check.Equal(1,result.AttemptedSources!.Count);
        });
    }
    private sealed class Handler(Func<HttpRequestMessage,HttpResponseMessage> action):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)=>Task.FromResult(action(request));
    }
}
