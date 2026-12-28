// SPDX-License-Identifier: MIT
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln.Host;

internal sealed record ToolRunResult(
    bool Succeeded,
    int? ExitCode,
    string? StoppedReason,
    bool SpawnForbidden,
    string Stdout,
    string Tail,
    string? FirstErrorLine,
    bool TimedOut = false);

/// <summary>Runs one cook-tool process inside a bounded process tree: on Windows a Win32 Job Object with
/// <c>KILL_ON_JOB_CLOSE</c> and optional <c>JOB_MEMORY</c> limit (falling back cleanly to <c>KILL_ON_JOB_CLOSE</c> if
/// Wine or a nested job rejects the memory flag); enforces total run timeout and silent/hung quiet timeout, with
/// bounded stdout/stderr line and tail buffers.</summary>
internal static class ServerCookJobRunner
{
    internal const int MaxLineChars = 4096;
    internal const int MaxTailChars = 64 * 1024;
    private static readonly TimeSpan AfterExitGrace = TimeSpan.FromSeconds(5);

    internal static ToolRunResult RunProcess(
        string program,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string?>? env,
        TimeSpan runTimeout,
        TimeSpan quietTimeout,
        long memoryLimitBytes,
        Action<bool, string>? onLine,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = program,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);
        if (env is not null)
        {
            foreach (var (k, v) in env)
            {
                if (v is null) psi.Environment.Remove(k);
                else psi.Environment[k] = v;
            }
        }

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException($"Process.Start returned null for {program}");
        }
        catch (Win32Exception e)
        {
            var forbidden = ServerCookPython.IsSpawnForbidden(e);
            var msg = forbidden
                ? $"this host forbids starting another program ({program}: {e.Message}, error {e.NativeErrorCode})"
                : $"cannot start {program}: {e.Message}";
            return new ToolRunResult(false, null, msg, forbidden, "", msg, msg);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            var forbidden = e is UnauthorizedAccessException;
            return new ToolRunResult(false, null, e.Message, forbidden, "", e.Message, e.Message);
        }

        using (process)
        {
            try { process.StandardInput.Close(); } catch { }
            using var job = OperatingSystem.IsWindows() ? WinJobObject.TryAttach(process, memoryLimitBytes) : null;

            var gate = new object();
            var stdoutBuf = new StringBuilder();
            var tailLines = new Queue<string>();
            var tailChars = 0;
            var tailTruncated = false;
            string? firstError = null;
            var lastOutputTicks = Stopwatch.GetTimestamp();

            void HandleLine(bool isErr, string raw)
            {
                var line = raw;
                Volatile.Write(ref lastOutputTicks, Stopwatch.GetTimestamp());
                lock (gate)
                {
                    if (!isErr && stdoutBuf.Length < MaxTailChars)
                        stdoutBuf.AppendLine(line);
                    tailLines.Enqueue(line);
                    tailChars += line.Length + 1;
                    while (tailChars > MaxTailChars && tailLines.Count > 1)
                    {
                        tailChars -= tailLines.Dequeue().Length + 1;
                        tailTruncated = true;
                    }
                    if (isErr && firstError is null && !string.IsNullOrWhiteSpace(line))
                        firstError = line.Trim();
                    try { onLine?.Invoke(isErr, line); } catch { }
                }
            }

            var outReader = Task.Run(() => DrainLines(process.StandardOutput, false, HandleLine));
            var errReader = Task.Run(() => DrainLines(process.StandardError, true, HandleLine));

            var started = Stopwatch.StartNew();
            var timedOut = false;
            string? stopped = null;
            TimeSpan? exitedAt = null;

            while (true)
            {
                var exited = process.HasExited;
                if (exited && exitedAt is null) exitedAt = started.Elapsed;
                var readersDone = outReader.IsCompleted && errReader.IsCompleted;
                if (exited && readersDone) break;

                if (ct.IsCancellationRequested)
                {
                    stopped = "stopped: the cook was canceled";
                    break;
                }
                if (runTimeout > TimeSpan.Zero && started.Elapsed >= runTimeout)
                {
                    timedOut = true;
                    stopped = $"stopped after {FormatDuration(runTimeout)}: a cook tool may take that long at most";
                    break;
                }
                var quietElapsed = TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - Volatile.Read(ref lastOutputTicks)) / (double)Stopwatch.Frequency);
                if (quietTimeout > TimeSpan.Zero && quietElapsed >= quietTimeout)
                {
                    timedOut = true;
                    stopped = $"stopped: the cook tool said nothing for {FormatDuration(quietTimeout)}";
                    break;
                }
                if (exitedAt is { } at && started.Elapsed - at >= AfterExitGrace)
                {
                    stopped = "a child process still holds the cook output open";
                    break;
                }

                Thread.Sleep(50);
            }

            if (stopped is not null || !process.HasExited || !outReader.IsCompleted || !errReader.IsCompleted)
            {
                TerminateTree(process, job);
            }

            try { Task.WhenAll(outReader, errReader).Wait(TimeSpan.FromSeconds(2)); } catch { }

            int? exitCode = null;
            try
            {
                if (!process.HasExited) process.WaitForExit(5000);
                if (process.HasExited) exitCode = process.ExitCode;
            }
            catch { }

            string stdout, tail;
            string? errLine;
            lock (gate)
            {
                stdout = stdoutBuf.ToString();
                var sb = new StringBuilder(tailChars + 4);
                if (tailTruncated) sb.Append("…\n");
                foreach (var l in tailLines) sb.Append(l).Append('\n');
                tail = sb.ToString();
                errLine = firstError;
            }

            var ok = stopped is null && exitCode == 0;
            return new ToolRunResult(ok, stopped is null ? exitCode : null, stopped, false, stdout, tail, errLine, timedOut);
        }
    }

    private static void DrainLines(StreamReader reader, bool isErr, Action<bool, string> handle)
    {
        try
        {
            var chunk = new char[4096];
            var line = new StringBuilder(MaxLineChars);
            int read;
            while ((read = reader.Read(chunk, 0, chunk.Length)) > 0)
            {
                for (var i = 0; i < read; ++i)
                {
                    var c = chunk[i];
                    if (c is '\n' or '\r')
                    {
                        if (line.Length != 0) handle(isErr, line.ToString());
                        line.Clear();
                    }
                    else if (line.Length < MaxLineChars) line.Append(c);
                    else line[MaxLineChars - 1] = '…';
                }
            }
            if (line.Length != 0) handle(isErr, line.ToString());
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    private static void TerminateTree(Process process, WinJobObject? job)
    {
        try { job?.Terminate(); } catch { }
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch { }
        try { process.WaitForExit(5000); } catch { }
    }

    private static string FormatDuration(TimeSpan d)
    {
        var s = (long)d.TotalSeconds;
        return s >= 120 ? $"{s / 60} minutes" : $"{s} seconds";
    }

    private sealed class WinJobObject : IDisposable
    {
        private const int JobObjectExtendedLimitInformationClass = 9;
        private const uint LimitKillOnJobClose = 0x00002000;
        private const uint LimitJobMemory = 0x00000200;

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimitInformation
        {
            public BasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int SetInformationJobObject(nint hJob, int infoClass, ref ExtendedLimitInformation info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int AssignProcessToJobObject(nint hJob, nint hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int TerminateJobObject(nint hJob, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int CloseHandle(nint handle);

        private nint _handle;

        private WinJobObject(nint handle) => _handle = handle;

        internal static WinJobObject? TryAttach(Process process, long memoryLimitBytes)
        {
            if (!OperatingSystem.IsWindows()) return null;
            var job = CreateJobObjectW(0, null);
            if (job == 0) return null;
            var info = new ExtendedLimitInformation();
            info.BasicLimitInformation.LimitFlags = LimitKillOnJobClose;
            if (memoryLimitBytes > 0)
            {
                info.BasicLimitInformation.LimitFlags |= LimitJobMemory;
                info.JobMemoryLimit = (nuint)memoryLimitBytes;
            }
            var size = (uint)Marshal.SizeOf<ExtendedLimitInformation>();
            if (SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ref info, size) == 0)
            {
                if (memoryLimitBytes > 0)
                {
                    // Wine or a nested host job may reject JOB_MEMORY while still allowing KILL_ON_JOB_CLOSE.
                    info = new ExtendedLimitInformation();
                    info.BasicLimitInformation.LimitFlags = LimitKillOnJobClose;
                    if (SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ref info, size) == 0)
                    {
                        CloseHandle(job);
                        return null;
                    }
                }
                else
                {
                    CloseHandle(job);
                    return null;
                }
            }
            if (AssignProcessToJobObject(job, process.Handle) == 0)
            {
                CloseHandle(job);
                return null;
            }
            return new WinJobObject(job);
        }

        internal void Terminate()
        {
            if (_handle != 0) TerminateJobObject(_handle, 1);
        }

        public void Dispose()
        {
            var h = Interlocked.Exchange(ref _handle, 0);
            if (h != 0) CloseHandle(h);
        }
    }
}
