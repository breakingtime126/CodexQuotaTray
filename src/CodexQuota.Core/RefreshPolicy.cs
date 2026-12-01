namespace CodexQuota.Core;

public enum RefreshTrigger { Automatic, Manual }

/// <summary>UI-thread state machine: single in-flight read, start-based 30s polling, explicit rate-limit cooldown.</summary>
public sealed class RefreshPolicy
{
    public static readonly TimeSpan NormalInterval = TimeSpan.FromSeconds(30);
    public bool InFlight { get; private set; }
    public DateTimeOffset NextAutomaticRefresh { get; private set; } = DateTimeOffset.MinValue;
    public DateTimeOffset RateLimitCooldownUntil { get; private set; } = DateTimeOffset.MinValue;

    public bool CanRequest(DateTimeOffset now) => !InFlight && now >= RateLimitCooldownUntil;
    public bool TryBegin(DateTimeOffset now, RefreshTrigger trigger)
    {
        if (!CanRequest(now) || (trigger == RefreshTrigger.Automatic && now < NextAutomaticRefresh)) return false;
        InFlight = true;
        // Any admitted trigger replaces the normal automatic deadline; rejected probes do not.
        NextAutomaticRefresh = now + NormalInterval;
        return true;
    }
    public void Complete(ReadStatus status, DateTimeOffset now)
    {
        InFlight = false;
        if (status == ReadStatus.RateLimited)
        {
            RateLimitCooldownUntil = now.AddMinutes(5);
            NextAutomaticRefresh = RateLimitCooldownUntil;
        }
        else
        {
            RateLimitCooldownUntil = DateTimeOffset.MinValue;
            // Keep the deadline set when this round began, whether or not it succeeded.
        }
    }
}
