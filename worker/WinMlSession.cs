using Microsoft.ML.OnnxRuntime;
using Microsoft.Windows.AI.MachineLearning;

namespace Ninja3Worker;

internal static class WinMlSession
{
    private const string TensorRt = "NvTensorRtRtxExecutionProvider";

    public static async Task<(InferenceSession Session, string Backend)> Open(string path, bool useGpu,
        bool requireGpu, bool optimizeGraph = true, int cpuThreads = 1)
    {
        if (requireGpu && !useGpu)
            throw new ArgumentException("GPU cannot be both required and disabled.", nameof(requireGpu));
        using var options = new SessionOptions
        {
            EnableMemoryPattern = false, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL, IntraOpNumThreads = cpuThreads,
            GraphOptimizationLevel = optimizeGraph ? GraphOptimizationLevel.ORT_ENABLE_ALL : GraphOptimizationLevel.ORT_DISABLE_ALL
        };
        if (!useGpu) options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        var environment = OrtEnv.Instance();
        OrtEpDevice? device = null;
        if (useGpu)
        {
            try
            {
                await ExecutionProviderCatalog.GetDefault().RegisterCertifiedAsync();
                device = environment.GetEpDevices().FirstOrDefault(
                    ep => ep.EpName.Equals(TensorRt, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception error) when (!requireGpu && error is
                System.Runtime.InteropServices.COMException or OnnxRuntimeException or TypeLoadException
                or DllNotFoundException)
            {
                // The caller explicitly permits CPU if the provider is unavailable.
            }
        }
        if (device is null && requireGpu)
            throw new InvalidOperationException("Windows ML 未找到已安装的 TensorRT RTX 执行提供程序。");
        if (device is not null)
        {
            string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Ninja3Assistant", "winml-runtime-cache", $"dotnet-{typeof(OrtEnv).Assembly.GetName().Version}");
            Directory.CreateDirectory(cache);
            options.AppendExecutionProvider(environment, [device], new Dictionary<string, string>
            {
                ["nv_runtime_cache_path"] = cache
            });
            options.AddSessionConfigEntry("session.disable_cpu_ep_fallback", "1");
        }
        return (new InferenceSession(path, options), device?.EpName ?? "CPU");
    }
}
