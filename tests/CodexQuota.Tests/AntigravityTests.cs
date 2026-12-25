using CodexQuota.Core;

internal static class AntigravityTests
{
    // Synthetic version of the observed official 1.5.32 schema, not an account record.
    public const string Fixture = """
        {"status":"SUCCESS","response":"ignored","command":{"name":"usage","data":{"groups":[
          {"name":"Gemini Models","buckets":[{"window":"weekly","remaining_fraction":0.42,"reset_time":"2030-01-06T00:00:00Z"},
          {"window":"5h","remaining_fraction":0.84,"reset_time":"2030-01-05T13:00:00Z"}]},
          {"name":"Claude and GPT models","buckets":[{"window":"weekly","remaining_fraction":0.76},
          {"window":"5h","remaining_fraction":0.95}]}
        ]}}}
        """;
    public static void Register(Action<string,Action> test, Action<string,Func<Task>> asyncTest)
    {
        test("Antigravity: exact official group/window schema, minimum weekly only", () =>
        {
            var result = AntigravityUsageParser.Parse(Fixture);
            Check.Equal(AntigravityReadStatus.Ready, result.Status);
            var data = result.Usage!;
            Check.Equal(2, data.Groups.Count);
            Check.Equal<int?>(42, data.TrayPercent);
            Check.Equal("5h", data.Groups[0].Buckets[0].Window);
            Check.Equal<int?>(84, data.Groups[0].Buckets[0].Percent);
            Check.Equal<int?>(76, data.Groups[1].Buckets[1].Percent);
            Check.Null(data.Groups[1].Buckets[1].ResetsAt);
            Check.Equal<DateTimeOffset?>(new DateTimeOffset(2030,1,6,0,0,0,TimeSpan.Zero), data.Groups[0].Buckets[1].ResetsAt);
            var view = AntigravityHoverContent.Create(data, DateTimeOffset.UtcNow, AntigravityReadStatus.Ready, DateTimeOffset.UtcNow);
            Check.Equal(2, view.Antigravity!.Groups.Count);
            Check.Equal("Claude / GPT", view.Antigravity.Groups[1].Name);
            Check.Null(view.OutputSpeed);
            Check.True(view.Cards.Count == 0 && !view.AccessibleText.Contains("重置卡", StringComparison.Ordinal));
            Check.True(HoverCardLayout.ContentHeight(view) > HoverCardLayout.HeaderHeight);
        });
        test("Antigravity: 0% is real, missing weekly and count-only never pretend to be percentage", () =>
        {
            var data = AntigravityUsageParser.Parse(Fixture.Replace("0.42", "0")).Usage!;
            Check.Equal<int?>(0, data.TrayPercent);
            var count = AntigravityUsageParser.Parse(Fixture.Replace("\"remaining_fraction\":0.42", "\"remaining_count\":18")).Usage!;
            Check.Null(count.TrayPercent);
            Check.Equal("18", count.Groups[0].Buckets[1].Display);
            var onlyFiveHours = AntigravityUsageParser.Parse(Fixture.Replace("\"weekly\"", "\"future-window\"")).Usage!;
            Check.Null(onlyFiveHours.TrayPercent);
        });
        test("Antigravity: malformed data is not a false zero or successful snapshot", () =>
        {
            foreach (var invalid in new[] { "{}", "[]", "{", Fixture.Replace("0.42", "-0.01"),
                Fixture.Replace("0.42", "1.01"), Fixture.Replace("0.42", "true"),
                Fixture.Replace("\"weekly\"", "\"5h\""), Fixture.Replace("\"name\":\"usage\"", "\"name\":\"other\"") })
                Check.Null(AntigravityUsageParser.Parse(invalid).Usage);
            Check.Equal(AntigravityReadStatus.RateLimited, AntigravityUsageParser.Parse("{\"status\":\"RATE_LIMITED\"}").Status);
            Check.Equal(AntigravityReadStatus.SignInRequired, AntigravityUsageParser.Parse("{\"status\":\"UNAUTHENTICATED\"}").Status);
        });
        test("Antigravity: timeout retains the last known values, explicit login or quota absence clears", () =>
        {
            var now = new DateTimeOffset(2030,1,5,8,0,0,TimeSpan.Zero);
            var state = new AntigravityDisplayState(AntigravityReadStatus.Connecting).Apply(AntigravityUsageParser.Parse(Fixture), now);
            var timeout = state.Apply(new(AntigravityReadStatus.Timeout), now.AddSeconds(30));
            Check.Equal<int?>(42, timeout.Usage!.TrayPercent);
            Check.Equal<DateTimeOffset?>(now, timeout.LastSuccess);
            var card = AntigravityHoverContent.Create(timeout.Usage, timeout.LastSuccess, timeout.Status, now.AddSeconds(30));
            Check.True(card.Antigravity!.Groups.SelectMany(group => group.Buckets).All(bucket => bucket.Stale));
            Check.Equal("查询超时，稍后重试", card.Status);
            Check.Null(timeout.Apply(new(AntigravityReadStatus.SignInRequired), now).Usage);
            Check.Null(timeout.Apply(new(AntigravityReadStatus.NoQuota), now).Usage);
        });
        test("Antigravity: independently discover CLI-only, desktop-only, absence and inaccessible evidence", () =>
        {
            var local = @"C:\Users\fixture\AppData\Local";
            var cli = Path.Combine(local, "agy", "bin", "agy.exe");
            var desktop = Path.Combine(local, "Programs", "antigravity", "Antigravity.exe");
            FileAttributes Probe(string path, string? installed) => path == installed ? FileAttributes.Normal : throw new FileNotFoundException();
            var onlyCli = AntigravityLocator.Discover(local, null, path => Probe(path, cli));
            Check.Equal<bool?>(true, onlyCli.Present);
            Check.Equal(cli, onlyCli.CliPath); Check.False(onlyCli.CanInstall);
            var onlyDesktop = AntigravityLocator.Discover(local, null, path => Probe(path, desktop));
            Check.Equal<bool?>(true, onlyDesktop.Present); Check.Null(onlyDesktop.CliPath); Check.True(onlyDesktop.CanInstall);
            var inaccessibleCli = AntigravityLocator.Discover(local, null, path => path == cli
                ? throw new UnauthorizedAccessException() : Probe(path, desktop));
            Check.Equal<bool?>(true, inaccessibleCli.Present);
            Check.False(inaccessibleCli.CanInstall);
            Check.Equal<bool?>(false, AntigravityLocator.Discover(local, null, path => Probe(path, null)).Present);
            var home = @"C:\Users\fixture";
            var extension = Path.Combine(home, ".vscode", "extensions", "google.google-antigravity-1.2.3");
            var onlyExtension = AntigravityLocator.Discover(local, null, path => Probe(path, Path.Combine(extension, "package.json")),
                home, directoriesOf: (_, _) => new[] { extension });
            Check.Equal<bool?>(true, onlyExtension.Present);
            Check.Null(onlyExtension.CliPath); Check.True(onlyExtension.CanInstall);
            Check.Null(AntigravityLocator.Discover(local, null, _ => throw new UnauthorizedAccessException()).Present);
        });
        test("provider visibility: Codex only, Antigravity only, both, neither and temporary probe failure", () =>
        {
            foreach (var codex in new[] { false, true })
            foreach (var ag in new[] { false, true })
            {
                var c = new HarnessPresence().Observe(codex);
                var a = new HarnessPresence().Observe(ag);
                Check.Equal(codex, c.Present); Check.Equal(ag, a.Present);
                Check.Equal(codex, c.Observe(null).Present); Check.Equal(ag, a.Observe(null).Present);
                Check.Equal(!codex, c.Observe(!codex).Present); Check.Equal(!ag, a.Observe(!ag).Present);
            }
        });
        test("official brand files: all four unmodified theme assets are embedded", () =>
        {
            foreach (var provider in new[] { "Codex", "Antigravity" })
            foreach (var theme in new[] { "Light", "Dark" })
            {
                using var resource = typeof(HoverCardModel).Assembly.GetManifestResourceStream("CodexQuota.Brand." + provider + "." + theme + ".png");
                Check.True(resource is not null && resource.Length > 1000);
                Check.Equal(137, resource!.ReadByte());
            }
        });
        test("Antigravity: blue healthy, amber warning, coral depleted digits, muted unknown; Codex stays mint", () =>
        {
            bool Color(RgbaImage img, byte r, byte g, byte b) => Enumerable.Range(0, img.Width * img.Height)
                .Any(i => img.Pixels[i*4] == r && img.Pixels[i*4+1] == g && img.Pixels[i*4+2] == b && img.Pixels[i*4+3] == 255);
            foreach (var p in new[] { 31, 100 }) Check.True(Color(TrayIconRasterizer.RenderFrame(64,p,p,antigravity:true),93,173,255));
            foreach (var p in new[] { 10, 30 }) Check.True(Color(TrayIconRasterizer.RenderFrame(64,p,p,antigravity:true),255,193,92));
            foreach (var p in new[] { 0, 9 }) Check.True(Color(TrayIconRasterizer.RenderFrame(64,p,p,antigravity:true),255,112,124));
            Check.True(Color(TrayIconRasterizer.RenderFrame(64,9,9,stale:true,antigravity:true),115,147,182));
            Check.True(Color(TrayIconRasterizer.Render(64,42),101,236,183));
            Check.False(Color(TrayIconRasterizer.RenderFrame(64,0,0,antigravity:true),93,173,255));
        });
        asyncTest("Antigravity: real owned process with synthetic usage-only entry point", async () =>
        {
            var exe = Path.Combine(AppContext.BaseDirectory, Environment.OSVersion.Platform == PlatformID.Win32NT
                ? "CodexQuota.Tests.exe" : "CodexQuota.Tests");
            Check.True(File.Exists(exe), "Test apphost not found.");
            var result = await AntigravityQuotaClient.ReadAsync(exe, CancellationToken.None);
            Check.Equal(AntigravityReadStatus.Ready, result.Status);
            Check.Equal<int?>(42, result.Usage!.TrayPercent);
        });
        asyncTest("Antigravity: owned slow query cancellation returns promptly without publishing fake quota", async () =>
        {
            var exe = Path.Combine(AppContext.BaseDirectory, Environment.OSVersion.Platform == PlatformID.Win32NT
                ? "CodexQuota.Tests.exe" : "CodexQuota.Tests");
            try
            {
                Environment.SetEnvironmentVariable("CODEX_QUOTA_TEST_AGY_SLOW", "1");
                using var cancel = new CancellationTokenSource(600);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var result = await AntigravityQuotaClient.ReadAsync(exe, cancel.Token);
                Check.Equal(AntigravityReadStatus.Unavailable, result.Status);
                Check.Null(result.Usage);
                Check.True(clock.Elapsed < TimeSpan.FromSeconds(8));
            }
            finally { Environment.SetEnvironmentVariable("CODEX_QUOTA_TEST_AGY_SLOW", null); }
        });
    }
}
