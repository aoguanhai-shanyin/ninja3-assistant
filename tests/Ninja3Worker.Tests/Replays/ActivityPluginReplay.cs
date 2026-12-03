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
            string saved = VerifyScheduledMail(directory.FullName, mail);
            return new { verified = true, reloaded = true, rejected = true, unloaded = true, scheduledMail = saved };
        }
        finally { directory.Delete(recursive: true); }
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

        static void Check(Func<object> read, int expected)
        {
            int actual = ProtocolJson.ToElement(read()).GetProperty("version").GetInt32();
            if (actual != expected) throw new InvalidOperationException($"期望策略版本 {expected}，实际为 {actual}。");
        }
    }
}
