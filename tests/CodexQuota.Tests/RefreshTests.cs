using CodexQuota.Core;

static class RefreshTests
{
    private static DateTimeOffset Now => new(2026, 10, 2, 10, 0, 0, TimeSpan.Zero);

    public static void Register(Action<string, Action> test)
    {
        test("hover: first entry opens one popup session and staying never rearms", () =>
        {
            var gate = new HoverRefreshGate();
            Check.False(gate.IsInside);
            Check.True(gate.Enter());
            Check.True(gate.IsInside);
            for (var i = 0; i < 100; i++)
            {
                gate.ObservePointer(true);
                Check.False(gate.Enter());
            }
        });

        test("hover: pointer departure and reentry allow another popup session", () =>
        {
            var gate = new HoverRefreshGate();
            Check.True(gate.Enter());
            gate.ObservePointer(false);
            Check.False(gate.IsInside);
            Check.True(gate.Enter());
            Check.False(gate.Enter());
        });

        test("hover: explicit leave rearms entry and is idempotent", () =>
        {
            var gate = new HoverRefreshGate();
            Check.True(gate.Enter());
            gate.Leave();
            gate.Leave();
            Check.False(gate.IsInside);
            Check.True(gate.Enter());
        });

        test("hover: lost icon bounds are treated as departure", () =>
        {
            var gate = new HoverRefreshGate();
            Check.True(gate.Enter());
            // NativeTrayIcon calls Leave when Shell_NotifyIconGetRect has no bounds.
            gate.Leave();
            Check.False(gate.IsInside);
            Check.True(gate.Enter());
        });

        test("hover: observing inside alone does not consume first entry", () =>
        {
            var gate = new HoverRefreshGate();
            gate.ObservePointer(true);
            Check.True(gate.Enter());
        });

        test("refresh: startup can immediately perform an automatic read", () =>
        {
            var policy = new RefreshPolicy();
            Check.True(policy.CanRequest(Now));
            Check.True(policy.TryBegin(Now, RefreshTrigger.Automatic));
            Check.True(policy.InFlight);
            Check.False(policy.CanRequest(Now));
        });

        test("refresh: beginning an automatic read starts the 30 second cooldown immediately", () =>
        {
            var policy = new RefreshPolicy();
            Check.True(policy.TryBegin(Now, RefreshTrigger.Automatic));
            Check.Equal(Now.AddSeconds(30), policy.NextAutomaticRefresh);
            policy.Complete(ReadStatus.Ready, Now.AddSeconds(3));
            Check.False(policy.InFlight);
            Check.Equal(Now.AddSeconds(30), policy.NextAutomaticRefresh);
            Check.False(policy.TryBegin(Now.AddSeconds(30).AddTicks(-1), RefreshTrigger.Automatic));
            Check.True(policy.TryBegin(Now.AddSeconds(30), RefreshTrigger.Automatic));
        });

        foreach (var initiatingTrigger in Enum.GetValues<RefreshTrigger>())
        {
            var firstTrigger = initiatingTrigger;
            test($"refresh: {firstTrigger} in flight coalesces manual and automatic reads", () =>
            {
                var policy = new RefreshPolicy();
                Check.True(policy.TryBegin(Now, firstTrigger));
                foreach (var other in Enum.GetValues<RefreshTrigger>())
                    Check.False(policy.TryBegin(Now.AddSeconds(1), other));
                Check.True(policy.InFlight);
                Check.False(policy.CanRequest(Now.AddSeconds(1)));
                policy.Complete(ReadStatus.Ready, Now.AddSeconds(2));
                Check.False(policy.InFlight);
                Check.True(policy.TryBegin(Now.AddSeconds(2), RefreshTrigger.Manual));
            });
        }

        test("refresh: explicit manual read can advance and restart automatic polling", () =>
        {
            var policy = new RefreshPolicy();
            Check.True(policy.TryBegin(Now, RefreshTrigger.Automatic));
            policy.Complete(ReadStatus.Ready, Now.AddSeconds(2));
            Check.True(policy.TryBegin(Now.AddSeconds(20), RefreshTrigger.Manual));
            Check.Equal(Now.AddSeconds(50), policy.NextAutomaticRefresh);
            Check.False(policy.TryBegin(Now.AddSeconds(22), RefreshTrigger.Manual));
            Check.Equal(Now.AddSeconds(50), policy.NextAutomaticRefresh);
            policy.Complete(ReadStatus.Timeout, Now.AddSeconds(23));
            Check.False(policy.TryBegin(Now.AddSeconds(30), RefreshTrigger.Automatic));
            Check.True(policy.TryBegin(Now.AddSeconds(50), RefreshTrigger.Automatic));
        });

        test("refresh: ordinary failures keep the 30 second cadence anchored to start", () =>
        {
            var policy = new RefreshPolicy();
            var now = Now;
            foreach (var status in new[] { ReadStatus.Unavailable, ReadStatus.Timeout, ReadStatus.ProtocolError, ReadStatus.CliMissing })
            {
                Check.True(policy.TryBegin(now, RefreshTrigger.Automatic));
                policy.Complete(status, now.AddSeconds(4));
                Check.Equal(now.AddSeconds(30), policy.NextAutomaticRefresh);
                Check.False(policy.TryBegin(now.AddSeconds(30).AddTicks(-1), RefreshTrigger.Automatic));
                now = now.AddSeconds(30);
            }
            Check.True(policy.TryBegin(now, RefreshTrigger.Automatic));
        });

        test("refresh: expiration of interval never overlaps a long query", () =>
        {
            var policy = new RefreshPolicy();
            Check.True(policy.TryBegin(Now, RefreshTrigger.Manual));
            foreach (var trigger in Enum.GetValues<RefreshTrigger>())
                Check.False(policy.TryBegin(Now.AddSeconds(45), trigger));
            Check.Equal(Now.AddSeconds(30), policy.NextAutomaticRefresh);
            policy.Complete(ReadStatus.Timeout, Now.AddSeconds(45));
            Check.True(policy.TryBegin(Now.AddSeconds(45), RefreshTrigger.Automatic));
            Check.Equal(Now.AddSeconds(75), policy.NextAutomaticRefresh);
        });

        test("refresh: rate limit imposes a five-minute cooldown on every trigger", () =>
        {
            foreach (var trigger in Enum.GetValues<RefreshTrigger>())
            {
                var policy = new RefreshPolicy();
                Check.True(policy.TryBegin(Now, RefreshTrigger.Manual));
                policy.Complete(ReadStatus.RateLimited, Now);
                Check.False(policy.InFlight);
                Check.Equal<DateTimeOffset?>(Now.AddMinutes(5), policy.RateLimitCooldownUntil);
                Check.Equal(Now.AddMinutes(5), policy.NextAutomaticRefresh);
                foreach (var blockedAt in new[] { Now, Now.AddSeconds(30), Now.AddMinutes(5).AddTicks(-1) })
                {
                    Check.False(policy.CanRequest(blockedAt));
                    Check.False(policy.TryBegin(blockedAt, trigger));
                }
                Check.True(policy.CanRequest(Now.AddMinutes(5)));
                Check.True(policy.TryBegin(Now.AddMinutes(5), trigger));
            }
        });

        test("refresh: blocked attempts do not extend rate-limit cooldown", () =>
        {
            var policy = new RefreshPolicy();
            Check.True(policy.TryBegin(Now, RefreshTrigger.Automatic));
            policy.Complete(ReadStatus.RateLimited, Now);
            for (var second = 1; second < 300; second++)
                foreach (var trigger in Enum.GetValues<RefreshTrigger>())
                    Check.False(policy.TryBegin(Now.AddSeconds(second), trigger));
            Check.Equal<DateTimeOffset?>(Now.AddMinutes(5), policy.RateLimitCooldownUntil);
            Check.Equal(Now.AddMinutes(5), policy.NextAutomaticRefresh);
            Check.True(policy.TryBegin(Now.AddMinutes(5), RefreshTrigger.Manual));
        });

        test("refresh: repeated rate-limit response restarts five-minute cooldown", () =>
        {
            var policy = new RefreshPolicy();
            Check.True(policy.TryBegin(Now, RefreshTrigger.Automatic));
            policy.Complete(ReadStatus.RateLimited, Now);
            Check.True(policy.TryBegin(Now.AddMinutes(5), RefreshTrigger.Manual));
            policy.Complete(ReadStatus.RateLimited, Now.AddMinutes(5).AddSeconds(2));
            Check.Equal<DateTimeOffset?>(Now.AddMinutes(10).AddSeconds(2), policy.RateLimitCooldownUntil);
            Check.False(policy.TryBegin(Now.AddMinutes(10), RefreshTrigger.Manual));
            Check.True(policy.TryBegin(Now.AddMinutes(10).AddSeconds(2), RefreshTrigger.Automatic));
        });

        test("refresh: success after cooldown restores normal automatic cadence", () =>
        {
            var policy = new RefreshPolicy();
            Check.True(policy.TryBegin(Now, RefreshTrigger.Manual));
            policy.Complete(ReadStatus.Timeout, Now);
            Check.True(policy.TryBegin(Now.AddSeconds(1), RefreshTrigger.Manual));
            policy.Complete(ReadStatus.RateLimited, Now.AddSeconds(1));
            var resumed = Now.AddMinutes(5).AddSeconds(1);
            Check.True(policy.TryBegin(resumed, RefreshTrigger.Automatic));
            policy.Complete(ReadStatus.Ready, resumed);
            Check.True(policy.CanRequest(resumed));
            Check.Equal(resumed.AddSeconds(30), policy.NextAutomaticRefresh);
            Check.True(policy.TryBegin(resumed.AddSeconds(30), RefreshTrigger.Automatic));
            policy.Complete(ReadStatus.Unavailable, resumed.AddSeconds(30));
            Check.Equal(resumed.AddSeconds(60), policy.NextAutomaticRefresh);
        });

        test("refresh: hover popup entry does not alter the automatic deadline or start a read", () =>
        {
            var policy = new RefreshPolicy();
            var popup = new HoverRefreshGate();
            Check.True(policy.TryBegin(Now, RefreshTrigger.Automatic));
            policy.Complete(ReadStatus.Ready, Now.AddSeconds(2));
            Check.True(popup.Enter());
            popup.Leave();
            Check.True(popup.Enter());
            Check.False(policy.InFlight);
            Check.Equal(Now.AddSeconds(30), policy.NextAutomaticRefresh);
            Check.Equal("每 30 秒自动刷新", QuotaState.StatusText(ReadStatus.Ready));
        });
    }
}
