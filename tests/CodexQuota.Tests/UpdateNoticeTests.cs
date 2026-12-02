using CodexQuota.Core;

internal static class UpdateNoticeTests
{
    internal static void Register(Action<string, Action> test)
    {
        test("update popup: only exact same-version success is accepted and only once", () =>
        {
            var gate = new UpdateNotice();
            var version = new Version(0, 2, 45, 0);
            foreach (var status in new[] { null, "", "更新成功 0.2.44.0", "更新未完成，已恢复旧版。", "更新成功 0.2.45.0 extra" })
                Check.False(gate.TryTake(status, version, TimeSpan.Zero));
            Check.True(gate.TryTake(UpdateNotice.SuccessStatus(version), version, TimeSpan.FromSeconds(1)));
            Check.False(gate.TryTake(UpdateNotice.SuccessStatus(version), version, TimeSpan.FromSeconds(2)));
        });
        test("update popup: confirmation is bounded and automatic dismissal is twenty seconds", () =>
        {
            var version = new Version(0, 2, 45, 0);
            Check.False(new UpdateNotice().TryTake(UpdateNotice.SuccessStatus(version), version, UpdateNotice.ConfirmationWait));
            Check.Equal(TimeSpan.FromSeconds(20), UpdateNotice.Duration);
        });
        test("update popup: structured three-line preview retains complete notes and determines More", () =>
        {
            var notes = UpdateNotice.Parse("自动用卡|提前 10 分钟\r\n备用来源|核对账号\n有限重试|失败后重试\n更新提示|新增气泡\n无分隔符\n|不完整");
            Check.Equal("自动用卡", notes[0].Heading);
            Check.Equal("提前 10 分钟", notes[0].Detail);
            Check.Equal(4, notes.Length);
            Check.Equal("新增气泡", notes[3].Detail);
            Check.True(UpdateNotice.HasMore(notes.Length, false));
            Check.True(UpdateNotice.HasMore(2, true));
            Check.False(UpdateNotice.HasMore(UpdateNotice.PreviewLimit, false));
        });
    }
}
