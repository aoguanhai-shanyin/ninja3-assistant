using System.Diagnostics;
using System.IO;

namespace Ninja3Assistant;

// Worker stdout is the JSON event protocol. Stderr also contains arbitrary native SDK output.
internal static class WorkerDiagnostics
{
    private const int MaxBytes = 1024 * 1024;

    public static Task DrainAsync(Process process, int index)
    {
        var reader = process.StandardError;
        int pid = process.Id;
        return Task.Run(async () =>
        {
            try
            {
                var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Ninja3Assistant", "logs");
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, $"worker-{index}.log");
                long nextFlush = 0;
                while (true)
                {
                    using (var log = File.AppendText(path))
                    {
                        while (log.BaseStream.Position < MaxBytes)
                        {
                            if (await reader.ReadLineAsync().ConfigureAwait(false) is not { } line) return;
                            log.WriteLine($"{DateTimeOffset.Now:O} [{pid}] {line}");
                            if (Environment.TickCount64 < nextFlush) continue;
                            log.Flush();
                            nextFlush = Environment.TickCount64 + 1000;
                        }
                    }
                    File.Move(path, Path.ChangeExtension(path, "previous.log"), overwrite: true);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A full disk or a locked log must not fill the pipe and stall the game.
                await reader.BaseStream.CopyToAsync(Stream.Null).ConfigureAwait(false);
            }
        });
    }
}
