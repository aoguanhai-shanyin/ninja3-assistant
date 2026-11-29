using System.Diagnostics;

namespace Ninja3Worker;

internal static class FamilyAbyssScheduleReplay
{
    private static readonly DateTimeOffset Friday = new(2026, 11, 27, 0, 0, 0, TimeSpan.FromHours(8));

    public static async Task<object> Verify(string? childDirectory = null)
    {
        DateOnly day = DailyProgress.GameDay(Friday.AddHours(20));
        if (childDirectory is not null)
        {
            var restart = new DailyProgress(childDirectory, 0, childDirectory);
            Check(restart.ReadAbyssChallenges(day) == 2, "重启后未读到已完成的两次挑战。");
            restart.ConfirmAbyssSettlement(day, "second");
            restart.ConfirmAbyssSettlement(day, "third");
            return new { verified = true, completed = 3 };
        }

        VerifySchedule();
        VerifyOptions();
        var directory = Directory.CreateTempSubdirectory("ninja3-family-abyss-");
        try
        {
            string path = directory.FullName;
            var progress = new DailyProgress(path, 0, path);
            Check(progress.ReadAbyssChallenges(day) == 0, "首次进入时挑战计数不为零。");
            progress.ConfirmAbyssSettlement(day, "first");
            progress.ConfirmAbyssSettlement(day, "second");
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
            start.ArgumentList.Add("--mode");
            start.ArgumentList.Add("verify-family-abyss-schedule");
            start.ArgumentList.Add("--abyss-progress-child");
            start.ArgumentList.Add(path);
            using var child = Process.Start(start) ?? throw new IOException("无法启动进度验证子进程。");
            var output = child.StandardOutput.ReadToEndAsync();
            var errors = child.StandardError.ReadToEndAsync();
            try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
            catch (TimeoutException)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
                throw;
            }
            Check(child.ExitCode == 0 && progress.ReadAbyssChallenges(day) == 3,
                $"子进程更新进度失败。{await output} {await errors}");
            Check(progress.ConfirmAbyssCount(day, 7) == 7 && progress.ConfirmAbyssCount(day, 5) == 7 &&
                progress.ConfirmAbyssSettlement(day, "third") == 7 &&
                progress.ConfirmAbyssSettlement(day, "fourth") == 8, "游戏次数校准后结算去重或累计错误。");
            Check(new DailyProgress(path, 1, path).ReadAbyssChallenges(day) == 0 &&
                progress.ReadAbyssChallenges(day.AddDays(7)) == 0, "挑战次数跨实例或跨周泄漏。");
        }
        finally { directory.Delete(recursive: true); }
        return new { verified = true, beijingTime = true, weeklyRollover = true, configuredRelays = true,
            crossProcessRestart = true, instanceIsolation = true };
    }

    private static void VerifySchedule()
    {
        var preparation = Friday.AddHours(19.5);
        var battle = Friday.AddHours(20);
        var close = Friday.AddHours(21);
        var rewards = close.AddMinutes(5);
        Window(preparation.AddTicks(-1));
        Window(preparation, prepare: true);
        Window(battle.AddTicks(-1), prepare: true);
        Window(battle, fight: true);
        Window(close.AddTicks(-1), fight: true);
        Window(close);
        Window(rewards.AddTicks(-1));
        Window(rewards, claim: true);
        Window(Friday.AddDays(1).AddTicks(-1), claim: true);
        Window(Friday.AddDays(1));
        Window(battle.AddDays(-1));
        Window(rewards.AddDays(1));
        foreach (var t in new[] { preparation.AddDays(-1), preparation, battle, close.AddTicks(-1) })
            Check(FamilyAbyssSchedule.Opening(t.ToUniversalTime(), false) == preparation, $"挑战开放时间错误 {t:o}");
        foreach (var t in new[] { close, rewards, preparation.AddDays(1) })
            Check(FamilyAbyssSchedule.Opening(t.ToUniversalTime(), false) == preparation.AddDays(7), $"下周挑战时间错误 {t:o}");
        Check(FamilyAbyssSchedule.Opening(battle, true) == rewards &&
              FamilyAbyssSchedule.Opening(rewards.AddMinutes(10), true) == rewards &&
              FamilyAbyssSchedule.Opening(Friday.AddDays(1), true) == rewards.AddDays(7), "领奖开放时间错误。");

        static void Window(DateTimeOffset local, bool prepare = false, bool fight = false, bool claim = false)
        {
            var utc = local.ToUniversalTime();
            Check(FamilyAbyssSchedule.PreparationOpen(utc) == prepare &&
                  FamilyAbyssSchedule.BattleOpen(utc) == fight &&
                  FamilyAbyssSchedule.RewardsOpen(utc) == claim, $"深渊时段错误 {local:o}");
        }
    }

    private static void VerifyOptions()
    {
        Check(FamilyAbyssOptions.Parse(_ => null) == new FamilyAbyssOptions(0, 0, 0, 1, "remaining", 2),
            "默认配队、接力或卡牌条件不一致。");
        var values = new Dictionary<string, string>
        {
            ["--abyss-squad"] = "20", ["--abyss-first-relay"] = "3", ["--abyss-second-relay"] = "1",
            ["--abyss-card-floor"] = "40", ["--abyss-percent-value"] = "5"
        };
        foreach (string mode in new[] { "floor", "completed", "remaining" })
        {
            values["--abyss-percent-mode"] = mode;
            Check(FamilyAbyssOptions.Parse(name => values.GetValueOrDefault(name)) ==
                new FamilyAbyssOptions(20, 3, 1, 40, mode, 5), $"配置解析错误 {mode}");
        }
        Reject("--abyss-first-relay", "1");
        Reject("--abyss-first-relay", "0");
        Reject("--abyss-second-relay", "4");
        Reject("--abyss-squad", "21");
        Reject("--abyss-card-floor", "0");
        Reject("--abyss-percent-value", "0");
        Reject("--abyss-percent-mode", "other");
        Reject("--abyss-paid-relay-date", "2026-11-26");
        Reject("--abyss-paid-relay-date", "2026/11/27");
        values["--abyss-paid-relay-date"] = "2026-11-27";
        var authorized = FamilyAbyssOptions.Parse(name => values.GetValueOrDefault(name));
        var now = DateTimeOffset.UtcNow;
        var approvedDay = new DateOnly(2026, 11, 27);
        Check(authorized.PaidRelayDay == approvedDay && authorized.AllowPaidRelay ==
            (DailyProgress.GameDay(now) == approvedDay && FamilyAbyssSchedule.BattleOpen(now)),
            "付费接力授权超出指定日期或挑战时段。");
        Check(!FamilyAbyssOptions.Parse(_ => null).AllowPaidRelay, "未授权时允许使用勾玉接力。");

        var exact = authorized with { PercentMode = "floor", PercentValue = 45 };
        Check(!exact.UsePercentCard(null, 5, 1) && !exact.UsePercentCard(44, 5, 1) &&
            exact.UsePercentCard(45, 5, 1) && !exact.UsePercentCard(46, 5, 1),
            "百分比卡必须等实战楼层等于指定值。");
        var after = authorized with { PercentMode = "completed", PercentValue = 3 };
        Check(!after.UsePercentCard(null, 2, null) && after.UsePercentCard(null, 3, null) &&
            after.UsePercentCard(null, 4, null), "百分比卡的累计挑战次数边界错误。");
        var below = authorized with { PercentMode = "remaining", PercentValue = 2 };
        Check(!below.UsePercentCard(null, 0, null) && !below.UsePercentCard(null, 0, 2) &&
            below.UsePercentCard(null, 0, 1), "百分比卡的剩余次数边界错误。");

        void Reject(string name, string raw)
        {
            try { FamilyAbyssOptions.Parse(key => key == name ? raw : values.GetValueOrDefault(key)); }
            catch (ArgumentException) { return; }
            throw new InvalidDataException($"错误接受了 {name} {raw}");
        }
    }

    private static void Check(bool valid, string reason)
    {
        if (!valid) throw new InvalidDataException(reason);
    }
}
