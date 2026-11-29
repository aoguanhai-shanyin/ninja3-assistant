using System.Diagnostics;

namespace Ninja3Worker;

internal static class RegionalBossProgressReplay
{
    private static readonly DateOnly Day = new(2026, 11, 27);

    public static async Task<object> Verify(string[] args)
    {
        int childOption = Array.IndexOf(args, "--progress-child");
        if (childOption >= 0)
        {
            if (childOption + 1 >= args.Length)
                throw new ArgumentException("--progress-child requires a temporary progress directory.");
            return VerifyChild(args[childOption + 1]);
        }

        var directory = Directory.CreateTempSubdirectory("ninja3-regional-progress-");
        try
        {
            string folder = Path.Combine(directory.FullName, "mumu");
            var progress = new DailyProgress(folder, 1, directory.FullName);
            Check(progress.ReadRegionalBossWins(Day) == 0, "An unused instance already has regional boss wins.");
            Check(!progress.ConfirmRegionalBossWin(Day, "defeat", successful: false) &&
                !progress.ConfirmRegionalBossWin(Day, "interrupted", successful: false) &&
                new DailyProgress(folder, 1, directory.FullName).ReadRegionalBossWins(Day) == 0,
                "A failed or interrupted run was counted.");
            Check(progress.ConfirmRegionalBossWin(Day, "opening-win") &&
                !progress.ConfirmRegionalBossWin(Day, "opening-win") && progress.ReadRegionalBossWins(Day) == 1,
                "Repeated settlement frames counted the same win more than once.");

            var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("Missing Worker path."))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add("--mode");
            start.ArgumentList.Add("verify-regional-boss-progress");
            start.ArgumentList.Add("--progress-child");
            start.ArgumentList.Add(directory.FullName);
            using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start progress replay child.");
            Task<string> output = child.StandardOutput.ReadToEndAsync();
            Task<string> errors = child.StandardError.ReadToEndAsync();
            try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
            catch
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
                throw;
            }
            string childOutput = await output, childErrors = await errors;
            var restarted = new DailyProgress(folder, 1, directory.FullName);
            Check(child.ExitCode == 0 && restarted.ReadRegionalBossWins(Day) == 2 &&
                !restarted.ConfirmRegionalBossWin(Day, "after-restart"),
                $"Progress did not survive a separate Worker process: {childErrors} {childOutput}");

            bool[] accepted = await Task.WhenAll(Enumerable.Range(0, 8).Select(index => Task.Run(() =>
                new DailyProgress(folder, 1, directory.FullName).ConfirmRegionalBossWin(Day, $"parallel-{index % 2}"))));
            Check(accepted.Count(value => value) == 2 && restarted.ReadRegionalBossWins(Day) == 4,
                "Concurrent repeated settlements lost or duplicated wins.");
            for (int index = 4; index < DailyProgress.RegionalBossDailyLimit - 1; index++)
                Check(restarted.ConfirmRegionalBossWin(Day, $"fill-{index}"), "A distinct successful settlement was not stored.");
            bool[] finalSlot = await Task.WhenAll(Enumerable.Range(0, 4).Select(index => Task.Run(() =>
                new DailyProgress(folder, 1, directory.FullName).ConfirmRegionalBossWin(Day, $"last-slot-{index}"))));
            Check(finalSlot.Count(value => value) == 1 && restarted.ReadRegionalBossWins(Day) == 10 &&
                !restarted.ConfirmRegionalBossWin(Day, "eleventh-win"),
                "Regional boss wins exceeded the daily limit of ten.");
            Check(new DailyProgress(folder, 2, directory.FullName).ReadRegionalBossWins(Day) == 0 &&
                new DailyProgress(Path.Combine(directory.FullName, "other-mumu"), 1, directory.FullName)
                    .ReadRegionalBossWins(Day) == 0, "Regional boss progress leaked to another emulator instance.");

            DateTimeOffset beforeReset = new(2026, 11, 28, 4, 59, 59, TimeSpan.FromHours(8));
            DateOnly nextDay = DailyProgress.GameDay(beforeReset.AddSeconds(1));
            Check(DailyProgress.GameDay(beforeReset) == Day && nextDay == Day.AddDays(1) &&
                restarted.ReadRegionalBossWins(nextDay) == 0, "Regional boss progress did not reset at Beijing 05:00.");
            Check(restarted.ConfirmRegionalBossWin(nextDay, "new-day-win") &&
                !restarted.ConfirmRegionalBossWin(Day, "late-old-day-win") &&
                !restarted.ConfirmRegionalBossWin(nextDay, "new-day-defeat", successful: false) &&
                new DailyProgress(folder, 1, directory.FullName).ReadRegionalBossWins(nextDay) == 1,
                "A stale day or failed result changed the new day's successful count.");
            return new { verified = true, crossProcessRestart = true, duplicateSettlementRejected = true,
                failureAndInterruptionIgnored = true, concurrentDuplicateSubmissions = 8, concurrentWinsAdded = 2,
                instanceIsolation = true, dailyLimit = 10, beijingResetHour = 5, staleDayRejected = true };
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static object VerifyChild(string directory)
    {
        var progress = new DailyProgress(Path.Combine(directory, "mumu"), 1, directory);
        Check(progress.ReadRegionalBossWins(Day) == 1 && !progress.ConfirmRegionalBossWin(Day, "opening-win"),
            "A restarted Worker did not read the previous settlement identity.");
        Check(progress.ConfirmRegionalBossWin(Day, "after-restart") && progress.ReadRegionalBossWins(Day) == 2,
            "A restarted Worker failed to store its next successful settlement.");
        return new { verified = true, restartedWins = 2 };
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
