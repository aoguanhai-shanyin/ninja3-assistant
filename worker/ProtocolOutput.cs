using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Ninja3Worker;

internal static partial class ProtocolOutput
{
    private static ProtocolWriter? outputWriter;
    public static void Publish(string name, object value) => outputWriter!.Publish(name, value);
    public static void Complete() => outputWriter!.Complete();
    public static object Verify() => ProtocolOutputReplay.Verify();

    public static void Start()
    {
        const int stdout = -11;
        const int stderr = -12;
        const uint sameAccess = 2;
        nint process = GetCurrentProcess();
        nint output = GetStdHandle(stdout);
        nint diagnostics = GetStdHandle(stderr);
        if (!DuplicateHandle(process, output, process, out SafeFileHandle handle, 0, false, sameAccess))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        try
        {
            // The MuMu DLL writes directly to native stdout. Only the managed protocol
            // writer retains the original output pipe.
            if (output != diagnostics)
            {
                RedirectCrt(2, 1);
                if (!SetStdHandle(stdout, diagnostics))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            Console.SetOut(Console.Error);
            outputWriter = new(new StreamWriter(new FileStream(handle, FileAccess.Write), new UTF8Encoding(false)));
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    private static partial nint GetStdHandle(int kind);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetStdHandle(int kind, nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateHandle(nint source, nint handle, nint target,
        out SafeFileHandle copy, uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritable, uint options);

    [LibraryImport("ucrtbase.dll", EntryPoint = "_dup2")]
    private static partial int RedirectCrt(int source, int target);
}

internal sealed class ProtocolWriter
{
    private sealed class Message(string name, object value, long kills)
    {
        public readonly string Name = name;
        public readonly object Value = value;
        public long Kills = kills;
        public bool Replaceable => Name is "metrics" or "training" or "hayabusa_hit" or "boss_profile_timing" || Name == "status" && Value is string;
    }

    private const int Capacity = 32;
    private readonly object gate = new();
    private readonly LinkedList<Message> pending = new();
    private readonly Thread thread;
    private long kills;
    private int images;
    private bool closing;
    private Exception? fault;
    internal int Queued { get { lock (gate) return pending.Count; } }

    public ProtocolWriter(TextWriter writer)
    {
        thread = new Thread(() => Drain(writer)) { IsBackground = true, Name = "Worker JSON output" };
        thread.Start();
    }

    public void Publish(string name, object value)
    {
        lock (gate)
        {
            CheckOpen();
            if (name == "kill" && value is int increment)
            {
                kills = checked(kills + increment);
                Monitor.PulseAll(gate);
                return;
            }
            if (name == "screenshot" && images != 0)
            {
                name = "command_error";
                value = "上一张截图尚未输出。";
            }
            var message = new Message(name, value, 0);
            bool image = name is "screenshot" or "video_frame";
            // Training emits its combat summary from the frame thread; keep one slot
            // available even when every ordinary slot contains a mandatory reply.
            bool timing = name == "combat-timing";
            int limit = timing ? Capacity + 1 : Capacity;
            long until = Environment.TickCount64 + 5000;
            while (pending.Count >= limit || image && images != 0)
            {
                if (name is "hayabusa_hit" or "boss_profile_timing") return; // Debug telemetry must not delay command replies.
                if (pending.Count >= limit && MakeRoom(timing))
                    continue;
                if (message.Replaceable || timing)
                    return;
                int remaining = (int)(until - Environment.TickCount64);
                if (remaining <= 0 || !Monitor.Wait(gate, remaining))
                    throw new IOException("Worker protocol consumer did not accept pending replies.");
                CheckOpen();
            }
            message.Kills = kills;
            kills = 0;
            pending.AddLast(message);
            if (image) images++;
            Monitor.PulseAll(gate);
        }
    }

    private bool MakeRoom(bool replaceTiming)
    {
        for (var node = pending.First; node is not null; node = node.Next)
        {
            if (!node.Value.Replaceable && !(replaceTiming && node.Value.Name == "combat-timing")) continue;
            // Dropping a stale status never drops or reorders its preceding kill count.
            if (node.Next is { } next) next.Value.Kills += node.Value.Kills;
            else kills += node.Value.Kills;
            pending.Remove(node);
            return true;
        }
        return false;
    }

    private void CheckOpen()
    {
        if (fault is not null) throw new IOException("Worker protocol output failed.", fault);
        if (closing) throw new InvalidOperationException("Worker protocol output is closed.");
    }

    public void Complete()
    {
        lock (gate)
        {
            closing = true;
            Monitor.PulseAll(gate);
        }
        if (!thread.Join(TimeSpan.FromSeconds(5)))
            throw new IOException("Worker protocol output did not flush before exit.");
        if (fault is not null)
            throw new IOException("Worker protocol output failed.", fault);
    }

    private void Drain(TextWriter writer)
    {
        try
        {
            using (writer)
            {
                while (true)
                {
                    Message? message = null;
                    long count;
                    lock (gate)
                    {
                        while (pending.Count == 0 && kills == 0 && !closing)
                            Monitor.Wait(gate);
                        if (pending.First is { } first)
                        {
                            message = first.Value;
                            pending.RemoveFirst();
                            if (message.Name is "screenshot" or "video_frame") images--;
                            count = message.Kills;
                        }
                        else
                        {
                            count = kills;
                            kills = 0;
                            if (count == 0 && closing) break;
                        }
                        Monitor.PulseAll(gate);
                    }
                    while (count > 0)
                    {
                        int increment = (int)Math.Min(count, int.MaxValue);
                        Write("kill", increment);
                        count -= increment;
                    }
                    if (message is not null) Write(message.Name, message.Value);
                    writer.Flush();
                }
            }
        }
        catch (Exception error)
        {
            lock (gate)
            {
                fault = error;
                Monitor.PulseAll(gate);
            }
        }
        void Write(string name, object value) =>
            writer.WriteLine(ProtocolJson.Serialize(new { @event = name, value }));
    }
}
