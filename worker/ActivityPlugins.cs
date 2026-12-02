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
            message => ProtocolOutput.Publish("status", message))).Resolve(fallback);

    internal static string VersionOf(Delegate factory) => AssemblyLoadContext.GetLoadContext(factory.Method.Module.Assembly)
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

internal sealed class ActivityPluginFile<T>(string activityId, string path, Action<string> status) : IDisposable where T : Delegate
{
    private readonly object gate = new();
    private byte[]? lastHash;
    private ActivityLoadContext? active;
    private T? factory;

    public T Resolve(T fallback)
    {
        lock (gate)
        {
            if (lastHash is null && !File.Exists(path)) return fallback;
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                byte[] hash = SHA256.HashData(file);
                if (!hash.AsSpan().SequenceEqual(lastHash))
                {
                    // The handle pins these exact bytes through validation even if
                    // a new version is atomically renamed into place concurrently.
                    file.Position = 0;
                    (ActivityLoadContext Context, T Factory) plugin;
                    try
                    {
                        plugin = Load(activityId, file, fallback);
                    }
                    catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
                    {
                        lastHash = hash;
                        status($"活动策略 {Path.GetFileName(path)} 更新失败，沿用可用版本：{error.GetBaseException().Message}");
                        return factory ?? fallback;
                    }
                    string imageHash = Convert.ToHexString(hash);
                    plugin.Context.ImageHash = imageHash;
                    var previous = active;
                    factory = plugin.Factory;
                    active = plugin.Context;
                    previous?.Unload();
                    lastHash = hash;
                    status($"已载入活动策略 {Path.GetFileName(path)} ({imageHash[..12]})。");
                }
            }
            catch (FileNotFoundException) { Reset(); }
            catch (DirectoryNotFoundException) { Reset(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                status($"暂时无法读取活动策略 {Path.GetFileName(path)}：{error.Message}");
            }
            return factory ?? fallback;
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
            throw new InvalidDataException("活动策略与当前 Worker 构建不兼容。");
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
        factory = null;
    }

    public void Dispose()
    {
        lock (gate) Reset();
    }
}
