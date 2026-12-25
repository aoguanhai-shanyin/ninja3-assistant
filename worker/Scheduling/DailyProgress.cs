using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Ninja3Worker;

internal enum PeriodicCheck { Patrol, Village, FamilyBoss }

internal sealed class DailyProgress
{
    public const int RegionalBossDailyLimit = 10;
    internal sealed record Progress(int Version, DateOnly Day, int MonthlySignIns);
    internal sealed record ArenaGaleProgress(int Version, DateOnly Day, bool Settled);
    internal sealed record DeadlineProgress(int Version, DateTimeOffset Finishes);
    internal sealed record HouseProgress(int Version, byte[] Portrait, DateTimeOffset? RetryAt, string? Character = null);
    internal sealed record RiceProgress(int Version, DateOnly Day, int SentUpperBound);
    internal sealed record PetProgress(int Version, DateOnly Day, int MaterialsUsed);
    internal sealed record RegionalBossProgress(int Version, DateOnly Day, string[] SettlementIds);
    internal sealed record AbyssProgress(int Version, DateOnly Day, int Completed, string[] SettlementIds);
    internal sealed record QuizAnswer(string? Correct, string[] Wrong);
    internal sealed record QuizProgress(int Version, Dictionary<string, QuizAnswer> Answers);

    private readonly string path;
    private readonly string quizLockName;
    private readonly string regionalBossLockName;

    public DailyProgress(string folder, int index, string? directory = null)
    {
        directory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Ninja3Assistant", "progress-v1");
        string key = FormattableString.Invariant($"{Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)).ToLowerInvariant()}\n{index}");
        string file = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json";
        path = Path.Combine(directory, file);
        string fullPath = Path.GetFullPath(path).ToUpperInvariant();
        quizLockName = @"Local\Ninja3AssistantQuiz-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath)));
        regionalBossLockName = @"Local\Ninja3AssistantRegionalBoss-" +
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath)));
    }

    public int? ReadMonthlySignIns(DateOnly day)
        => Read(path, day);

    public bool ReadFreeAttempt(DateOnly day, FreeDailyKind kind) =>
        Read(Path.ChangeExtension(path, $"{kind.ToString().ToLowerInvariant()}.json"), day) == 1;

    // A full sweep of the visible UP banners is separate from a single calendar receipt.
    private string SignInSweep => Path.ChangeExtension(path, "limited-sweep.json");
    public bool ReadLimitedSignIn(DateOnly day) => Read(SignInSweep, day) == 1;
    public bool ReadRankRewards(DateOnly day) => Read(Path.ChangeExtension(path, "rank.json"), day) == 1;

    public ArenaGaleProgress? ReadArenaGale(DateOnly day)
    {
        try
        {
            string file = Path.ChangeExtension(path, "arena-gale.json");
            var saved = JsonSerializer.Deserialize(File.ReadAllText(file), WorkerDataJson.Default.ArenaGaleProgress);
            return saved is { Version: 1 } && saved.Day == day ? saved : null;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public void RecordArenaGale(DateOnly day, bool settled) =>
        Write(Path.ChangeExtension(path, "arena-gale.json"), new ArenaGaleProgress(1, day, settled),
            WorkerDataJson.Default.ArenaGaleProgress);

    public int ReadWorkshopAttempts(DateOnly week) =>
        Read(Path.ChangeExtension(path, "workshop.json"), week, CreativeWorkshop.AttemptLimit) ?? 0;

    public int ConfirmWorkshopAttempt(DateOnly week, int gameCount)
    {
        using var guard = new QuizFileLock(regionalBossLockName + "-Workshop");
        int count = Math.Min(CreativeWorkshop.AttemptLimit, Math.Max(gameCount, ReadWorkshopAttempts(week)) + 1);
        Confirm(Path.ChangeExtension(path, "workshop.json"), week, count);
        return count;
    }

    public int ReadAbyssChallenges(DateOnly day) => AbyssState(day).Completed;

    private AbyssProgress AbyssState(DateOnly day)
    {
        string file = Path.ChangeExtension(path, "family-abyss.json");
        try
        {
            var saved = JsonSerializer.Deserialize(File.ReadAllText(file), WorkerDataJson.Default.AbyssProgress);
            if (saved is { Version: 2, Completed: >= 0, SettlementIds: not null } && saved.Day == day) return saved;
            return new(2, day, saved is { Version: 1 } ? Read(file, day, int.MaxValue) ?? 0 : 0, []);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(2, day, 0, []);
        }
    }

    public int ConfirmAbyssCount(DateOnly day, int gameCount)
    {
        using var guard = new QuizFileLock(regionalBossLockName + "-Abyss");
        var state = AbyssState(day);
        if (gameCount <= state.Completed) return state.Completed;
        Write(Path.ChangeExtension(path, "family-abyss.json"), state with { Completed = gameCount }, WorkerDataJson.Default.AbyssProgress);
        return gameCount;
    }

    public int ConfirmAbyssSettlement(DateOnly day, string settlementId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settlementId);
        using var guard = new QuizFileLock(regionalBossLockName + "-Abyss");
        var state = AbyssState(day);
        if (state.SettlementIds.Contains(settlementId, StringComparer.Ordinal)) return state.Completed;
        var updated = state with { Completed = state.Completed + 1, SettlementIds = [..state.SettlementIds, settlementId] };
        Write(Path.ChangeExtension(path, "family-abyss.json"), updated, WorkerDataJson.Default.AbyssProgress);
        return updated.Completed;
    }

    public DateTimeOffset? ReadHouseDeadline(DateTimeOffset now) =>
        ReadDeadline("house.json", now.AddDays(7));

    // The portrait survives claiming the reward, a restart and the 05:00 daily reset.
    // A retry is not a training deadline and must never release the five reserved rice balls.
    public HouseProgress? ReadHouseProgress()
    {
        try
        {
            var saved = JsonSerializer.Deserialize(File.ReadAllText(Path.ChangeExtension(path, "house-training.json")),
                WorkerDataJson.Default.HouseProgress);
            return saved is { Version: 1, Portrait.Length: HousePortrait.Length } ? saved : null;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return null;
        }
    }

    public void RecordHouseProgress(HouseProgress saved) =>
        Write(Path.ChangeExtension(path, "house-training.json"), saved, WorkerDataJson.Default.HouseProgress);

    private static string DeadlineFile(PeriodicCheck check) => check switch
    {
        PeriodicCheck.Patrol => "patrol.json",
        PeriodicCheck.Village => "village.json",
        PeriodicCheck.FamilyBoss => "family-boss.json",
        _ => throw new ArgumentOutOfRangeException(nameof(check))
    };

    public DateTimeOffset? ReadRecheck(PeriodicCheck check, DateTimeOffset now)
    {
        if (check != PeriodicCheck.FamilyBoss) return ReadDeadline(DeadlineFile(check), now.AddDays(1));
        // A family room waits 15 minutes, or until the weekly reset after an explicit limit.
        var due = ReadDeadline(DeadlineFile(check), now.AddDays(7));
        // Expired room retries start as ordinary extras, without displacing a high-priority bounty.
        if (due <= now) return null;
        return due > now + FamilyBoss.RetryInterval && due != FamilyBoss.NextWeek(now) ? null : due;
    }

    public void ConfirmRecheck(PeriodicCheck check, DateOnly day, DateTimeOffset? recheckAt)
    {
        // A successful check without a countdown is exhausted until the next game day.
        // Store the original day's reset even if the save crosses 05:00.
        var due = recheckAt ?? new DateTimeOffset(day.AddDays(1).ToDateTime(new TimeOnly(5, 0)), TimeSpan.FromHours(8));
        WriteDeadline(DeadlineFile(check), due);
    }

    private DateTimeOffset? ReadDeadline(string suffix, DateTimeOffset latest)
    {
        try
        {
            string file = Path.ChangeExtension(path, suffix);
            DeadlineProgress? stored = JsonSerializer.Deserialize(File.ReadAllText(file), WorkerDataJson.Default.DeadlineProgress);
            return stored is { Version: 1 } && stored.Finishes > DateTimeOffset.UnixEpoch && stored.Finishes <= latest
                ? stored.Finishes : null;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return null;
        }
    }

    private static int? Read(string file, DateOnly day, int maximum = 25)
    {
        try
        {
            Progress? progress = JsonSerializer.Deserialize(File.ReadAllText(file), WorkerDataJson.Default.Progress);
            return progress is { Version: 1 } && progress.Day == day && progress.MonthlySignIns >= 0 && progress.MonthlySignIns <= maximum
                ? progress.MonthlySignIns : null;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return null;
        }
    }

    public void ConfirmMonthlySignIns(DateOnly day, int count)
        => Confirm(path, day, count);

    public void ConfirmFreeAttempt(DateOnly day, FreeDailyKind kind) =>
        Confirm(Path.ChangeExtension(path, $"{kind.ToString().ToLowerInvariant()}.json"), day, 1);

    public void ConfirmLimitedSignIn(DateOnly day) => Confirm(SignInSweep, day, 1);
    public void ConfirmRankRewards(DateOnly day) => Confirm(Path.ChangeExtension(path, "rank.json"), day, 1);

    public void ConfirmHouseDeadline(DateTimeOffset finishes)
    {
        WriteDeadline("house.json", finishes);
        if (ReadHouseProgress() is { RetryAt: not null } saved) RecordHouseProgress(saved with { RetryAt = null });
    }

    private void WriteDeadline(string suffix, DateTimeOffset finishes) =>
        Write(Path.ChangeExtension(path, suffix), new DeadlineProgress(1, finishes), WorkerDataJson.Default.DeadlineProgress);

    public int ReadPetMaterialsUsed(DateOnly day)
    {
        try
        {
            string file = Path.ChangeExtension(path, "pet.json");
            var stored = JsonSerializer.Deserialize(File.ReadAllText(file), WorkerDataJson.Default.PetProgress);
            return stored is { Version: 1, MaterialsUsed: >= 0 and <= PetPatrol.DailyLimit } && stored.Day == day
                ? stored.MaterialsUsed : 0;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return 0;
        }
    }

    public void ConfirmPetMaterialsUsed(DateOnly day, int used) =>
        Write(Path.ChangeExtension(path, "pet.json"), new PetProgress(1, day, used), WorkerDataJson.Default.PetProgress);

    public int ReadRegionalBossWins(DateOnly day)
    {
        using var guard = new QuizFileLock(regionalBossLockName);
        var stored = ReadRegionalBossProgress();
        return stored?.Day == day ? stored.SettlementIds.Length : 0;
    }

    public bool ConfirmRegionalBossWin(DateOnly day, string settlementId, bool successful = true)
    {
        if (!successful)
            return false;
        ArgumentException.ThrowIfNullOrWhiteSpace(settlementId);
        using var guard = new QuizFileLock(regionalBossLockName);
        var stored = ReadRegionalBossProgress();
        if (stored is not null && stored.Day > day)
            return false;
        string[] wins = stored?.Day == day ? stored.SettlementIds : [];
        if (wins.Length >= RegionalBossDailyLimit || wins.Contains(settlementId, StringComparer.Ordinal))
            return false;
        Write(Path.ChangeExtension(path, "regional-boss.json"), new RegionalBossProgress(1, day, [.. wins, settlementId]),
            WorkerDataJson.Default.RegionalBossProgress);
        return true;
    }

    private RegionalBossProgress? ReadRegionalBossProgress()
    {
        try
        {
            var stored = JsonSerializer.Deserialize(File.ReadAllText(Path.ChangeExtension(path, "regional-boss.json")),
                WorkerDataJson.Default.RegionalBossProgress);
            if (stored is not { Version: 1, SettlementIds: { Length: <= RegionalBossDailyLimit } wins } ||
                wins.Any(string.IsNullOrWhiteSpace) || wins.Distinct(StringComparer.Ordinal).Count() != wins.Length)
                throw new InvalidDataException("地区首领进度文件无效。");
            return stored;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    internal FileStream OpenQuizSnapshot()
    {
        // ReplaceFile on Windows can temporarily exclude new openers. Once opened,
        // a delete-sharing handle keeps the old snapshot alive while a later writer replaces it.
        using var guard = new QuizFileLock(quizLockName);
        return new(Path.ChangeExtension(path, "quiz.json"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    }

    public Dictionary<string, QuizAnswer> ReadQuizAnswers()
    {
        try
        {
            using var snapshot = OpenQuizSnapshot();
            var stored = JsonSerializer.Deserialize(snapshot, WorkerDataJson.Default.QuizProgress);
            if (stored is { Version: 1, Answers: { } answers })
                return answers;
            throw new InvalidDataException("老板娘题库版本无效。");
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    public void SaveQuizAnswers(Dictionary<string, QuizAnswer> answers)
    {
        using var guard = new QuizFileLock(quizLockName);
        Write(Path.ChangeExtension(path, "quiz.json"), new QuizProgress(1, answers), WorkerDataJson.Default.QuizProgress);
    }

    private sealed class QuizFileLock : IDisposable
    {
        private readonly Mutex mutex;

        public QuizFileLock(string name)
        {
            mutex = new Mutex(false, name);
            try { mutex.WaitOne(); }
            catch (AbandonedMutexException) { } // This thread now owns the mutex.
        }

        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    public int RemainingRiceGifts(DateOnly day)
    {
        try
        {
            string file = Path.ChangeExtension(path, "rice-gifts.json");
            var state = JsonSerializer.Deserialize(File.ReadAllText(file), WorkerDataJson.Default.RiceProgress);
            if (state is not { Version: 1, SentUpperBound: >= 0 and <= 15 } || state.Day > day)
                return 0;
            return state.Day == day ? 15 - state.SentUpperBound : 15;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return 15;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return 0;
        }
    }

    public bool ReserveRiceGifts(DateOnly day, int count)
    {
        using var guard = new Mutex(false, "Local\\Ninja3Assistant.RiceGifts." + Path.GetFileNameWithoutExtension(path));
        try { guard.WaitOne(); }
        catch (AbandonedMutexException) { }
        try
        {
            int remaining = RemainingRiceGifts(day);
            if (count <= 0 || count > remaining || day != GameDay(DateTimeOffset.Now))
                return false;
            Write(Path.ChangeExtension(path, "rice-gifts.json"), new RiceProgress(1, day, 15 - remaining + count),
                WorkerDataJson.Default.RiceProgress);
            return true;
        }
        finally
        {
            guard.ReleaseMutex();
        }
    }

    private static void Confirm(string file, DateOnly day, int count)
        => Write(file, new Progress(1, day, count), WorkerDataJson.Default.Progress);

    private static void Write<T>(string file, T value, JsonTypeInfo<T> type)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string staged = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(staged, JsonSerializer.Serialize(value, type));
            try { File.Move(staged, file); }
            catch (IOException) when (File.Exists(file))
            {
                // On Windows ReplaceFile keeps an open, delete-sharing reader on its old snapshot.
                File.Replace(staged, file, destinationBackupFileName: null);
            }
        }
        finally
        {
            File.Delete(staged);
        }
    }

    public static DateOnly GameDay(DateTimeOffset now) =>
        DateOnly.FromDateTime(now.UtcDateTime.AddHours(3));
}
