using CodexQuota.Core;

internal static class TrayPinTests
{
    public static void Register(Action<string, Action> test)
    {
        test("Win10 pin policy: only folded and not yet checked version may launch Settings", () =>
        {
            foreach (var placement in Enum.GetValues<TrayPinPlacement>())
            {
                Check.Equal(TrayPinDecision.Skip, TrayPinPolicy.Decide(false, false, placement, false));
                Check.Equal(TrayPinDecision.Skip, TrayPinPolicy.Decide(true, true, placement, false));
            }
            Check.Equal(TrayPinDecision.Attempt, TrayPinPolicy.Decide(true, false, TrayPinPlacement.Folded, false));
            Check.Equal(TrayPinDecision.Attempt, TrayPinPolicy.Decide(true, false, TrayPinPlacement.Folded, true));
            Check.Equal(TrayPinDecision.Wait, TrayPinPolicy.Decide(true, false, TrayPinPlacement.Visible, false));
            Check.Equal(TrayPinDecision.Skip, TrayPinPolicy.Decide(true, false, TrayPinPlacement.Visible, true));
            Check.Equal(TrayPinDecision.Wait, TrayPinPolicy.Decide(true, false, TrayPinPlacement.Unknown, true));
        });
        test("Win10 pin helper: only two known GUIDs, unique windows, numeric direct parent", () =>
        {
            var targets = new[] { new TrayPinTarget(101, TrayPinPolicy.Codex), new TrayPinTarget(102, TrayPinPolicy.Antigravity) };
            Check.True(TrayPinPolicy.TryParse(TrayPinPolicy.Arguments(123, targets).Split(' '), out var parent, out var parsed));
            Check.Equal(123, parent); Check.True(targets.SequenceEqual(parsed));
            foreach (var invalid in new[]
            {
                new[] { TrayPinPolicy.HelperArgument },
                new[] { TrayPinPolicy.HelperArgument, "0", "1", TrayPinPolicy.Codex.ToString("D") },
                new[] { TrayPinPolicy.HelperArgument, "123", "0", TrayPinPolicy.Codex.ToString("D") },
                new[] { TrayPinPolicy.HelperArgument, "123", "1", Guid.NewGuid().ToString("D") },
                TrayPinPolicy.Arguments(123, new[] { targets[0], targets[0] }).Split(' '),
                TrayPinPolicy.Arguments(123, new[] { targets[0], targets[1] with { Window = 101 } }).Split(' '),
                TrayPinPolicy.Arguments(123, targets).Split(' ').Concat(new[] { "102", TrayPinPolicy.Codex.ToString("D") }).ToArray()
            }) Check.False(TrayPinPolicy.TryParse(invalid, out _, out _));
            Check.Equal("{C0DA730B-8089-4679-9CE1-E44B70296F4B}_ToggleSwitch", TrayPinPolicy.ToggleId(TrayPinPolicy.Codex));
            Check.Equal("{21383DA8-CAE7-4763-9522-74F2D4D63EAF}_ToggleSwitch", TrayPinPolicy.ToggleId(TrayPinPolicy.Antigravity));
        });
    }
}
