using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using CodexQuota.Core;

static class ResetFeedCurlTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 7, 0, 0, TimeSpan.Zero);
    private const string Api = """{"data":{"latest_reset":null,"scheduled_reset":{"id":"2136595292728484104","status":"scheduled","reset_type":"regular","announced_at":"2026-12-25T22:49:48.000Z","scheduled_for":"2026-12-27T00:00:00.000Z","text":"Public notice","source":{"type":"x_post","author":"thsottiaux","url":"https://x.com/thsottiaux/status/2136595292728484104"}},"active_watch":null,"stats":{"total":1,"last_reset_at":null,"days_since_last":null,"avg_interval_days":null}},"meta":{"api_version":"v1","generated_at":"2026-12-26T07:00:00Z"}}""";
    private static string Mirror(DateTimeOffset observed) => "{\"mirrorSchemaVersion\":1,\"upstreamSuccessAtUtc\":\"" + observed.ToString("O") + "\",\"source\":\"https://codex-resets.com/api/v1/status\"," + Api.Substring(1);
    private static readonly ResetFeedSource[] Order={ResetFeedSource.Upstream,ResetFeedSource.Cloudflare,ResetFeedSource.Mirror};
    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
    private static byte[] Http(string body, string type="application/json", int status=200, string extra="", string version="HTTP/1.1") =>
        Bytes($"{version} {status} response\r\nContent-Type: {type}\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n{extra}\r\n{body}");
    private static Lazy<ResetFeedTransportDecision> MissingDecision() => new(()=>ResetFeedTransportSelection.Detect(true,()=>Path.Combine(Path.GetTempPath(),"pwsh.exe"),_=>throw new FileNotFoundException()));
    private static Func<string,string?> Env(params (string Name,string Value)[] pairs) => name=>pairs.FirstOrDefault(p=>p.Name.Equals(name,StringComparison.OrdinalIgnoreCase)).Value;
    public static void Register(Action<string,Action> test, Action<string,Func<Task>> asyncTest)
    {
        test("reset curl: selection only missing or verified old PS7 switches before I/O",()=>{
            string PathProvider()=>Path.Combine(Path.GetTempPath(),"pwsh.exe");
            var missing=ResetFeedTransportSelection.Detect(true,PathProvider,_=>throw new FileNotFoundException());
            Check.Equal(ResetFeedTransport.WindowsCurl,missing.Transport);Check.Equal(ResetFeedTransportReason.MissingPowerShell,missing.Reason);
            var old=ResetFeedTransportSelection.Detect(true,PathProvider,_=>new Version(7,4));
            Check.Equal(ResetFeedTransport.WindowsCurl,old.Transport);Check.Equal(ResetFeedTransportReason.PowerShellTooOld,old.Reason);
            foreach(var candidate in new[]{ResetFeedTransportSelection.Detect(true,PathProvider,_=>new(7,5)),ResetFeedTransportSelection.Detect(true,PathProvider,_=>null),
                ResetFeedTransportSelection.Detect(true,PathProvider,_=>throw new UnauthorizedAccessException()),ResetFeedTransportSelection.Detect(true,()=>"relative",_=>new(7,0))})
                Check.Equal(ResetFeedTransport.PowerShell7Json,candidate.Transport);
        });
        asyncTest("reset curl: selected PS7 network or policy failure never falls through to curl",async()=>{
            var ps=0;var curl=0;var route=new Lazy<ResetFeedTransportDecision>(()=>new(ResetFeedTransport.PowerShell7Json,ResetFeedTransportReason.SuitablePowerShell));
            using var handler=new ResetFeedSelectedHandler(route,new HttpHandler(_=>{ps++;return new HttpResponseMessage(HttpStatusCode.Forbidden);}),new HttpHandler(_=>{curl++;throw new TestFailure("Unexpected executable switch");}));
            using var http=new HttpClient(handler);using var response=await http.GetAsync(ResetFeedClient.UpstreamEndpoint);
            Check.Equal(HttpStatusCode.Forbidden,response.StatusCode);Check.Equal(1,ps);Check.Equal(0,curl);
        });
        test("reset curl: immutable fixed anonymous HTTPS command, no config or redirects",()=>{
            foreach(var source in Order)
            {
                var start=CurlResetFeedRunner.CreateStartInfo(Path.Combine(Path.GetTempPath(),"curl.exe"),source);
                Check.False(start.UseShellExecute);Check.True(start.CreateNoWindow&&start.RedirectStandardInput&&start.RedirectStandardOutput&&start.RedirectStandardError);
                Check.True(start.Arguments.StartsWith("-q ",StringComparison.Ordinal)||start.Arguments.StartsWith("\"-q\" ",StringComparison.Ordinal));
                foreach(var flag in new[]{"--no-location","--no-netrc","--no-ssl-auto-client-cert","--no-proxy-ssl-auto-client-cert","--suppress-connect-headers","--max-time","--connect-timeout","--max-filesize","65536","--request","GET","--include",ResetFeedClient.GetEndpoint(source).AbsoluteUri}) Check.Contains(flag,start.Arguments);
                foreach(var forbidden in new[]{"--insecure","--location ","--proxy ","--noproxy","--user ","--cacert","--resolve","--connect-to"}) Check.False(start.Arguments.Contains(forbidden,StringComparison.Ordinal));
            }
        });
        test("reset curl: only anonymous matching system and curl proxy route permitted",()=>{
            var destination=ResetFeedClient.UpstreamEndpoint;var direct=new FixedProxy(null);var address=new Uri("http://proxy.example:8080/");var proxied=new FixedProxy(address);
            Check.Equal(TrustedSystemCurlFailure.None,TrustedSystemCurl.ValidateProxy(destination,direct,direct,Env()));
            Check.Equal(TrustedSystemCurlFailure.None,TrustedSystemCurl.ValidateProxy(destination,proxied,proxied,Env(("HTTPS_PROXY","http://proxy.example:8080"))));
            Check.Equal(TrustedSystemCurlFailure.ProxyRouteUnsupported,TrustedSystemCurl.ValidateProxy(destination,proxied,proxied,Env()));
            Check.Equal(TrustedSystemCurlFailure.ProxyRouteUnsupported,TrustedSystemCurl.ValidateProxy(destination,proxied,proxied,Env(("HTTPS_PROXY","http://different.example:8080"))));
            Check.Equal(TrustedSystemCurlFailure.ProxyRouteUnsupported,TrustedSystemCurl.ValidateProxy(destination,proxied,proxied,Env(("HTTPS_PROXY","http://proxy.example:8080"),("NO_PROXY","codex-resets.com"))));
            Check.Equal(TrustedSystemCurlFailure.None,TrustedSystemCurl.ValidateProxy(destination,direct,direct,Env(("HTTPS_PROXY","proxy.example:8080"),("NO_PROXY","codex-resets.com"))));
            Check.Equal(TrustedSystemCurlFailure.ProxyCredentialsPresent,TrustedSystemCurl.ValidateProxy(destination,direct,direct,Env(("HTTPS_PROXY","http://user:secret@proxy.example:8080"))));
            proxied.Credentials=new NetworkCredential("test","test");Check.Equal(TrustedSystemCurlFailure.ProxyCredentialsPresent,TrustedSystemCurl.ValidateProxy(destination,proxied,proxied,Env()));
            Check.Equal(TrustedSystemCurlFailure.EnvironmentUnsupported,TrustedSystemCurl.ValidateProxy(destination,direct,direct,Env(("SSLKEYLOGFILE","synthetic"))));
            Check.Equal(TrustedSystemCurlFailure.ProxyInspectionFailed,TrustedSystemCurl.ValidateProxy(destination,new FixedProxy(null){Throws=true},direct,Env()));
        });
        asyncTest("reset curl: HTTP versions and interim headers decoded, raw GitHub text accepted only on mirror",async()=>{
            foreach(var source in Order)
            {
                var body=source==ResetFeedSource.Upstream?Api:Mirror(Now);var type=source==ResetFeedSource.Mirror?"text/plain; charset=utf-8":"application/json; charset=utf-8";
                using var response=CurlResetFeedRunner.Decode(source,Http(body,type,version:"HTTP/2"),0,Now);Check.Equal(HttpStatusCode.OK,response.StatusCode);
                Check.Equal(body,await response.Content.ReadAsStringAsync());Check.Equal("application/json",response.Content.Headers.ContentType!.MediaType);
            }
            using var interim=CurlResetFeedRunner.Decode(ResetFeedSource.Upstream,Bytes("HTTP/1.1 103 Early Hints\r\nLink: <https://example.test>\r\n\r\n").Concat(Http(Api)).ToArray(),0,Now);
            Check.Equal(Api,await interim.Content.ReadAsStringAsync());
            Check.Throws<ResetFeedFileException>(()=>CurlResetFeedRunner.Decode(ResetFeedSource.Cloudflare,Http(Mirror(Now),"text/plain"),0,Now));
        });
        test("reset curl: redirect and 429 retain only actual HTTP status and bounded Retry-After",()=>{
            using var redirected=CurlResetFeedRunner.Decode(ResetFeedSource.Upstream,Http("",status:302,extra:"Location: https://other.invalid/\r\n"),0,Now);
            Check.Equal(HttpStatusCode.Found,redirected.StatusCode);
            using var limited=CurlResetFeedRunner.Decode(ResetFeedSource.Cloudflare,Http("rate",status:429,extra:"Retry-After: 120\r\n"),0,Now);
            Check.Equal((HttpStatusCode)429,limited.StatusCode);Check.Equal(TimeSpan.FromSeconds(120),limited.Headers.RetryAfter!.Delta!.Value);
            using var huge=CurlResetFeedRunner.Decode(ResetFeedSource.Cloudflare,Http("rate",status:429,extra:"Retry-After: 604801\r\n"),0,Now);Check.Null(huge.Headers.RetryAfter);
        });
        test("reset curl: strict header/body limits, duplicate fields, bad encoding, inconsistent length, invalid UTF8",()=>{
            foreach(var payload in new[]{Bytes("HTTP/1.1 200 OK\r\n\r\n{}"),Http("{}","text/html"),Http("{}",extra:"Content-Type: application/json\r\n"),
                Http("{}",extra:"Content-Encoding: gzip\r\n"),Http("{}",extra:"Transfer-Encoding: chunked\r\n"),Http("{}",extra:"Content-Length: 5\r\n"),
                Bytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 10\r\n\r\n{}"),
                Bytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nX: "+new string('a',32768)+"\r\n\r\n{}"),Http(new string('a',65537)),
                Bytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n\r\n").Concat(new byte[]{0xff}).ToArray()})
                Check.Throws<ResetFeedFileException>(()=>CurlResetFeedRunner.Decode(ResetFeedSource.Upstream,payload,0,Now));
            foreach(var (code,expected) in new[]{(28,ResetFeedFileFailure.RequestTimeout),(63,ResetFeedFileFailure.OutputTooLarge),(7,ResetFeedFileFailure.FetchFailed)})
            {
                try { CurlResetFeedRunner.Decode(ResetFeedSource.Upstream,Array.Empty<byte>(),code,Now);throw new TestFailure("Expected curl failure"); }
                catch(ResetFeedFileException error){Check.Equal(expected,error.Failure);Check.Equal(code,error.ChildExitCode!.Value);}
            }
        });
        asyncTest("reset curl: actual core chain with simulated absent PS7, upstream forbidden, Worker succeeds",async()=>{
            var starts=new List<ResetFeedSource>();var decision=MissingDecision();
            var runner=new CurlResetFeedRunner(()=>Path.Combine(Path.GetTempPath(),"curl.exe"),_=>TrustedSystemCurlFailure.None,start=>{
                var source=Order.Single(s=>start.Arguments.Contains(ResetFeedClient.GetEndpoint(s).AbsoluteUri,StringComparison.Ordinal));starts.Add(source);
                return new Fake(source==ResetFeedSource.Upstream?Http("denied",status:403):Http(Mirror(Now)));
            },()=>Now);
            using var chain=new ResetFeedClient(Order.Select(s=>ResetFeedClient.CreateSource(s,decision,runner,()=>Now)).ToArray());
            var result=await chain.FetchAsync();Check.True(result.IsSuccess);Check.Equal(ResetFeedSource.Cloudflare,result.Source!.Value);
            Check.True(starts.SequenceEqual(Order.Take(2)));Check.Equal(ResetFeedTransport.WindowsCurl,result.Diagnostic!.Transport);
            Check.Equal(ResetFeedTransportReason.MissingPowerShell,result.Diagnostic.TransportReason);
            Check.Equal(ResetFeedSourceDisposition.NotNeeded,result.SourceObservations![2].Disposition);
            Check.Equal(403,result.SourceObservations[0].Diagnostic!.HttpStatus!.Value);
            Check.Equal(ResetFeedPresentation.Identity("forecast","https://x.com/thsottiaux/status/2136595292728484104"),ResetFeedPresentation.Create(result,Now).EventIdentity);
        });
        asyncTest("reset curl: real runner and core entry classify stale Worker, valid GitHub, source skips, no raw content",async()=>{
            var decision=MissingDecision();var starts=new List<ResetFeedSource>();
            var runner=new CurlResetFeedRunner(()=>Path.Combine(Path.GetTempPath(),"curl.exe"),_=>TrustedSystemCurlFailure.None,start=>{
                var source=Order.Single(s=>start.Arguments.Contains(ResetFeedClient.GetEndpoint(s).AbsoluteUri,StringComparison.Ordinal));starts.Add(source);
                return new Fake(source==ResetFeedSource.Upstream?Http("PRIVATE_BODY",status:403):Http(Mirror(source==ResetFeedSource.Cloudflare?Now.AddHours(-2):Now),source==ResetFeedSource.Mirror?"text/plain":"application/json"));
            },()=>Now);
            using var chain=new ResetFeedClient(Order.Select(s=>new ResetFeedClient(new CurlResetFeedHandler(runner,s),utcNow:()=>Now,
                requireMirror:ResetFeedClient.IsMirrorSource(s),requireUpstreamFreshness:s==ResetFeedSource.Upstream,disableCache:true,endpoint:ResetFeedClient.GetEndpoint(s),source:s,transportChoice:decision,transport:ResetFeedTransport.WindowsCurl)).ToArray());
            _=decision.Value;
            var result=await chain.FetchAsync();Check.True(result.IsSuccess);Check.Equal(ResetFeedSource.Mirror,result.Source!.Value);Check.True(starts.SequenceEqual(Order));
            var observations=result.SourceObservations!;Check.Equal(3,observations.Count);Check.Equal(ResetFeedDataParse.Expired,observations[1].Parse);
            Check.Equal(ResetFeedHiddenReason.DataExpired,observations[1].HiddenReason);Check.Equal(ResetFeedDataParse.Passed,observations[2].Parse);
            var view=ResetFeedPresentation.Create(result,Now);
            var text=ResetFeedDiagnosticText.Format(new(null,new(1,Now,Now,result),null),view,Now);
            Check.Contains("resetFeed scope=LastCompletedRoundOnly",text);Check.Contains("source=Cloudflare disposition=Attempted",text);Check.Contains("parse=Expired hiddenReason=DataExpired",text);Check.False(text.Contains("PRIVATE_BODY"));Check.False(text.Contains("https://"));
        });
        asyncTest("reset curl: route rejection and absent system curl never launch",async()=>{
            foreach(var (resolver,guard,expected) in new (Func<string?>,TrustedSystemCurlFailure,ResetFeedFileFailure)[]{(()=>null,TrustedSystemCurlFailure.None,ResetFeedFileFailure.MissingCurl),
                (()=>Path.Combine(Path.GetTempPath(),"curl.exe"),TrustedSystemCurlFailure.ProxyRouteUnsupported,ResetFeedFileFailure.ProxyRouteUnsupported)})
            {
                using var runner=new CurlResetFeedRunner(resolver,_=>guard,_=>throw new TestFailure("Unexpected launch"));
                try{using var response=await runner.FetchAsync(ResetFeedSource.Upstream,CancellationToken.None);throw new TestFailure("Expected rejection");}
                catch(ResetFeedFileException error){Check.Equal(expected,error.Failure);}
            }
        });
        asyncTest("reset curl: cancellation and oversized stdout retain owned process cleanup",async()=>{
            foreach(var oversized in new[]{false,true})
            {
                var fake=new Fake(oversized?new byte[CurlResetFeedRunner.HeaderLimit+ResetFeedParser.MaximumBodyBytes+1]:Array.Empty<byte>(),immediate:false);
                using var runner=new CurlResetFeedRunner(()=>Path.Combine(Path.GetTempPath(),"curl.exe"),_=>TrustedSystemCurlFailure.None,_=>fake);
                using var cancel=new CancellationTokenSource(TimeSpan.FromMilliseconds(oversized?2000:200));
                if(oversized){var error=await Check.ThrowsAsync<ResetFeedFileException>(runner.FetchAsync(ResetFeedSource.Upstream,cancel.Token));Check.Equal(ResetFeedFileFailure.OutputTooLarge,error.Failure);}
                else await Check.ThrowsAsync<OperationCanceledException>(runner.FetchAsync(ResetFeedSource.Upstream,cancel.Token));
                Check.True(fake.Terminated);Check.True(fake.Disposed);
            }
        });
    }
    private sealed class HttpHandler(Func<HttpRequestMessage,HttpResponseMessage> action):HttpMessageHandler
    {protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)=>Task.FromResult(action(request));}
    private sealed class FixedProxy(Uri? address):IWebProxy
    {
        public bool Throws;public ICredentials? Credentials{get;set;}public Uri GetProxy(Uri destination)=>Throws?throw new IOException("PRIVATE_PROXY_PATH"):address??destination;
        public bool IsBypassed(Uri host)=>address is null;
    }
    private sealed class Fake(byte[] bytes,bool immediate=true):IOwnedQuotaProcess
    {
        public bool Terminated,Disposed; public bool HasOwnedProcess{get;private set;} public CliStartOperation StartOperation=>CliStartOperation.ManagedProcessStart;
        public TextReader StandardOutput{get;}=new StreamReader(new MemoryStream(bytes));public TextReader StandardError{get;}=new StringReader("PRIVATE_STDERR");public TextWriter StandardInput{get;}=new StringWriter();
        public bool Start(){HasOwnedProcess=true;return true;}public void RequestTermination()=>Terminated=true;
        public OwnedProcessExit ObserveExit()=>immediate||Terminated?new(true,true,0):new(false,false);
        public void Dispose(){Disposed=true;StandardOutput.Dispose();StandardError.Dispose();StandardInput.Dispose();}
    }
}
