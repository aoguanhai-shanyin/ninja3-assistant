using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;

namespace Ninja3Worker;

internal sealed class ActivityLoadContext() : AssemblyLoadContext(isCollectible: true)
{
    internal string? ImageHash { get; set; }

    // A strategy ships as a single assembly. All its dependencies, including
    // Ninja3Worker's frame and input types, come from the installed host.
    protected override Assembly Load(AssemblyName name) => Default.LoadFromAssemblyName(name);
}

internal static class ActivityPlugins
{
    internal const string HostMetadata = "Ninja3WorkerMvid";
    internal static Guid HostId => typeof(ActivityPlugins).Assembly.ManifestModule.ModuleVersionId;
    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ninja3Assistant", "activities");

    // Called by an activity factory on its preparation thread. Never retain the
    // supplied fallback. The declaring type identifies the activity factory.
    public static T Resolve<T>(string id, T fallback, string? directory = null) where T : Delegate =>
        Cache<T>.Files.GetOrAdd((directory ?? DirectoryPath, id), static key => new(key.Id, Path.Combine(key.Directory, key.Id + ".dll"),
            message => ProtocolOutput.Publish("status", message), versioned: true)).Resolve(fallback);

    internal static string VersionOf(Delegate factory) => VersionOf(factory.Method.Module.Assembly);
    internal static string VersionOf(object activity) => activity is Delegate factory
        ? VersionOf(factory) : VersionOf(activity.GetType().Assembly);
    private static string VersionOf(Assembly assembly) => AssemblyLoadContext.GetLoadContext(assembly)
        is ActivityLoadContext { ImageHash: { } hash } ? $"{HostId}:sha256:{hash}" : $"{HostId}:builtin";

    public static void Verify<T>(string id, string dll, T fallback) where T : Delegate
    {
        using var file = new FileStream(dll, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var plugin = ActivityPluginFile<T>.Load(id, file, fallback);
        plugin.Context.Unload();
    }

    private static class Cache<T> where T : Delegate
    {
        internal static readonly ConcurrentDictionary<(string Directory, string Id), ActivityPluginFile<T>> Files = new();
    }
}

internal sealed class ActivityPluginFile<T>(string activityId, string path, Action<string> status, bool versioned = false)
    : IDisposable where T : Delegate
{
    private const string HostMismatch = "活动策略与当前 Worker 构建不兼容。";
    private readonly object gate = new();
    // An explicit DLL path (e.g. a replay) must always verify that exact file.
    private readonly string? hostDirectory = versioned
        ? Path.Combine(Path.GetDirectoryName(path)!, ActivityPlugins.HostId.ToString()) : null;
    private byte[]? lastHash;
    private string? lastPath;
    private string? lastFailure;
    private ActivityLoadContext? active;
    private T? factory;

    public T Resolve(T fallback)
    {
        lock (gate)
        {
            string selected = path;
            if (hostDirectory is not null)
            {
                string scoped = Path.Combine(hostDirectory, activityId + ".dll");
                if (File.Exists(scoped)) selected = scoped;
                else if (File.Exists(Path.ChangeExtension(scoped, ".builtin")))
                {
                    Reset();
                    return fallback;
                }
                // Removing a scoped override retires it, even if the remaining
                // legacy file belongs to a different build and cannot bind.
                else if (lastPath == scoped) Reset();
            }
            if (lastHash is null && !File.Exists(selected)) return fallback;
            try
            {
                using var file = Open(selected);
                byte[] hash = SHA256.HashData(file);
                lastFailure = null;
                if (selected != lastPath || !hash.AsSpan().SequenceEqual(lastHash))
                {
                    // The handle pins these exact bytes through validation even if
                    // a new version is atomically renamed into place concurrently.
                    file.Position = 0;
                    try
                    {
                        Activate(file, hash, fallback);
                    }
                    catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
                    {
                        // A legacy override may belong to another running Worker. Never
                        // rewrite or quarantine it from a reader in this process.
                        if (factory is null && selected != path) TryPrevious(fallback);
                        string cause = error.GetBaseException().Message;
                        string current = factory is null ? "内置版本" : $"已加载版本 {active!.ImageHash![..12]}";
                        if (selected == path && hostDirectory is not null && cause == HostMismatch)
                            status($"已跳过其他 Worker 构建的旧策略 {Path.GetFileName(path)}，使用{current}。");
                        else
                            status($"活动策略 {Path.GetFileName(path)} 未启用，使用{current}：{cause}");
                    }
                    // Remember the attempted bytes even when another version is in use.
                    lastPath = selected;
                    lastHash = hash;
                }
            }
            catch (FileNotFoundException) { Reset(); }
            catch (DirectoryNotFoundException) { Reset(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (lastFailure != error.Message)
                {
                    if (factory is null && selected != path) TryPrevious(fallback);
                    status($"暂时无法读取活动策略 {Path.GetFileName(path)}：{error.Message}");
                }
                lastFailure = error.Message;
            }
            return factory ?? fallback;
        }
    }

    private static FileStream Open(string file) =>
        new(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    private void Activate(Stream file, byte[] hash, T fallback)
    {
        string imageHash = Convert.ToHexString(hash);
        if (active?.ImageHash == imageHash) return;
        var plugin = Load(activityId, file, fallback);
        plugin.Context.ImageHash = imageHash;
        var previous = active;
        factory = plugin.Factory;
        active = plugin.Context;
        previous?.Unload();
        status($"已载入活动策略 {Path.GetFileName(path)} ({imageHash[..12]})。");
    }

    private void TryPrevious(T fallback)
    {
        string previous = Path.Combine(hostDirectory!, "previous", activityId + ".dll");
        if (!File.Exists(previous)) return;
        try
        {
            using var file = Open(previous);
            byte[] hash = SHA256.HashData(file);
            file.Position = 0;
            Activate(file, hash, fallback);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            status($"活动策略 {Path.GetFileName(path)} 上一版不可用：{error.GetBaseException().Message}");
        }
    }

    internal static (ActivityLoadContext Context, T Factory) Load(string id, Stream file, T fallback)
    {
        var context = new ActivityLoadContext();
        try
        {
            var assembly = context.LoadFromStream(file);
            var factory = Bind(id, assembly, context, fallback.Method.DeclaringType!.FullName!);
            RuntimeHelpers.PrepareDelegate(factory);
            return (context, factory);
        }
        catch
        {
            context.Unload();
            throw;
        }
    }

    private static T Bind(string activityId, Assembly assembly, ActivityLoadContext context, string factoryType)
    {
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToArray();
        string? hostId = metadata.SingleOrDefault(item => item.Key == ActivityPlugins.HostMetadata)?.Value;
        if (!Guid.TryParse(hostId, out var id) || id != ActivityPlugins.HostId)
            throw new InvalidDataException(HostMismatch);
        if (metadata.SingleOrDefault(item => item.Key == "Ninja3Activity")?.Value != activityId)
            throw new InvalidDataException("活动策略标识与文件名不符。");
        // Pin shared dependencies before retiring a generation. Executing or
        // parked objects from it can finish lazy code paths after Unload begins.
        foreach (var reference in assembly.GetReferencedAssemblies())
            context.LoadFromAssemblyName(reference);
        var type = assembly.GetType(factoryType, throwOnError: true)!;
        var method = type.GetMethod("Create", BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingMethodException(type.FullName, "Create");
        return method.CreateDelegate<T>();
    }

    private void Reset()
    {
        active?.Unload();
        active = null;
        lastHash = null;
        lastPath = null;
        lastFailure = null;
        factory = null;
    }

    public void Dispose()
    {
        lock (gate) Reset();
    }
}
