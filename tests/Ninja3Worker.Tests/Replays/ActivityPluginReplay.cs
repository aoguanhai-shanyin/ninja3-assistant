using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Ninja3Worker;

internal static class ActivityPluginReplay
{
    // The verification DLLs export this same factory on their own copy of this
    // type and return a closure with an anonymous (plugin-owned) payload.
    public static Func<object> Create() => () => new { version = 0 };
    private static int WrongSignature() => 0;

    public static object Verify(string first, string second, string incompatible, string mail)
    {
        var directory = Directory.CreateTempSubdirectory("ninja-activity-");
        try
        {
            var retired = Exercise(directory.FullName, first, second, incompatible);
            for (int i = 0; retired.IsAlive && i < 10; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            if (retired.IsAlive) throw new InvalidOperationException("旧版活动策略仍被引用。");
            VerifyVersionSelection(directory.FullName, first, second, incompatible);
            string saved = VerifyScheduledMail(directory.FullName, mail);
            return new { verified = true, reloaded = true, rejected = true, unloaded = true, versioned = true, scheduledMail = saved };
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void VerifyVersionSelection(string directory, string first, string second, string incompatible)
    {
        const string id = "test-activity";
        string legacy = Path.Combine(directory, id + ".dll");
        string current = Path.Combine(directory, ActivityPlugins.HostId.ToString(), id + ".dll");
        string previous = Path.Combine(directory, ActivityPlugins.HostId.ToString(), "previous", id + ".dll");
        string foreign = Path.Combine(directory, Guid.Empty.ToString(), id + ".dll");
        Directory.CreateDirectory(Path.GetDirectoryName(previous)!);
        Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
        File.Copy(second, foreign);
        File.Copy(first, legacy);
        var messages = new List<string>();
        using var live = Open();
        var parked = live.Resolve(Create)();
        string old = ActivityPlugins.VersionOf(parked());
        Check(parked, 1);
        File.Copy(second, current);
        File.Copy(first, previous);
        Check(live.Resolve(Create)(), 2);
        Check(parked, 1);
        if (ActivityPlugins.VersionOf(parked()) != old || old.EndsWith(":builtin", StringComparison.Ordinal))
            throw new InvalidOperationException("停驻的旧活动丢失了其实际版本。");
        File.Copy(incompatible, current, true);
        Check(live.Resolve(Create)(), 2);
        using (var restarted = Open())
        {
            Check(restarted.Resolve(Create)(), 1);
            int reports = messages.Count;
            Check(restarted.Resolve(Create)(), 1);
            if (messages.Count != reports) throw new InvalidOperationException("重复加载旧 ABI 的策略。");
            File.Copy(second, current, true);
            Check(restarted.Resolve(Create)(), 2);
        }
        File.WriteAllText(current, "broken");
        File.Copy(incompatible, previous, true);
        using (var restarted = Open()) Check(restarted.Resolve(Create)(), 0);
        File.WriteAllText(Path.ChangeExtension(current, ".builtin"), "");
        File.Delete(current);
        Check(live.Resolve(Create)(), 0);
        File.Delete(Path.ChangeExtension(current, ".builtin"));
        Check(live.Resolve(Create)(), 1);
        if (!File.ReadAllBytes(legacy).SequenceEqual(File.ReadAllBytes(first)) ||
            !File.ReadAllBytes(foreign).SequenceEqual(File.ReadAllBytes(second)))
            throw new InvalidOperationException("读取本版本覆盖改动了其他 Worker 的策略。");
        File.Copy(second, current);
        Check(live.Resolve(Create)(), 2);
        File.Copy(incompatible, legacy, true);
        File.Delete(current);
        Check(live.Resolve(Create)(), 0);
        int ignored = messages.Count;
        Check(live.Resolve(Create)(), 0);
        if (messages.Count != ignored) throw new InvalidOperationException("重复报告其他 Worker 的平铺版本。");

        ActivityPluginFile<Func<Func<object>>> Open() => new(id, legacy, messages.Add, versioned: true);
    }

    private static string VerifyScheduledMail(string directory, string candidate)
    {
        string path = Path.Combine(directory, "mail.dll");
        File.Copy(candidate, path);
        string? saved = null;
        var messages = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var source = new SimulatedFrames(0);
        using var daily = new DailySequence(messages.Enqueue);
        daily.Add("邮件奖励", () =>
        {
            var mail = Activities.MailboxRewards.For("mail", directory)("fixture-assets");
            return new(mail, mail, mail.Completion, () => saved = mail.CompletionStatus);
        });
        using var touch = new TouchLoop(new MockTouch());
        using var loop = new FrameLoop(source, daily, touch);
        if (!daily.Completion.Wait(TimeSpan.FromSeconds(5)) || saved != "fixture-assets:mail-v2" || loop.Fault is not null)
            throw new InvalidOperationException($"邮件策略调度验证失败：{saved}，{loop.Fault}，{string.Join("，", messages)}");
        return saved;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Exercise(string directory, string first, string second, string incompatible)
    {
        string path = Path.Combine(directory, "test-activity.dll");
        var messages = new List<string>();
        using var file = new ActivityPluginFile<Func<Func<object>>>("test-activity", path, messages.Add);
        ActivityPlugins.Verify<Func<Func<object>>>("test-activity", first, Create);
        try
        {
            ActivityPlugins.Verify<Func<Func<object>>>("different-activity", first, Create);
            throw new InvalidOperationException("接受了不属于当前活动的策略。");
        }
        catch (InvalidDataException) { }
        try
        {
            ActivityPlugins.Verify<Func<int>>("test-activity", first, WrongSignature);
            throw new InvalidOperationException("接受了签名不兼容的活动策略。");
        }
        catch (ArgumentException) { }
        Check(file.Resolve(Create)(), 0);
        File.WriteAllText(path, "incomplete");
        Check(file.Resolve(Create)(), 0);
        File.Copy(first, path, true);
        var old = file.Resolve(Create);
        var context = new WeakReference(AssemblyLoadContext.GetLoadContext(old.Method.Module.Assembly));
        var parked = old();
        Check(parked, 1);
        File.Copy(second, path, true);
        Check(file.Resolve(Create)(), 2);
        Check(parked, 1);
        File.WriteAllText(path, "incomplete");
        Check(file.Resolve(Create)(), 2);
        int reports = messages.Count;
        Check(file.Resolve(Create)(), 2);
        if (messages.Count != reports) throw new InvalidOperationException("重复加载损坏的活动策略。");
        File.Copy(incompatible, path, true);
        Check(file.Resolve(Create)(), 2);
        File.Delete(path);
        Check(file.Resolve(Create)(), 0);
        return context;
    }

    private static void Check(Func<object> read, int expected)
    {
        int actual = ProtocolJson.ToElement(read()).GetProperty("version").GetInt32();
        if (actual != expected) throw new InvalidOperationException($"期望策略版本 {expected}，实际为 {actual}。");
    }
}
