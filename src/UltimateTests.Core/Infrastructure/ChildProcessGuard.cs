using System.Diagnostics;
using System.Runtime.InteropServices;

namespace UltimateTests.Core.Infrastructure;

/// <summary>
/// Makes sure benchmark and compiler processes never outlive the app. Cancel and normal close already kill them;
/// this also covers a crash, Task Manager / kill, and closing the terminal:
/// <list type="bullet">
/// <item>Windows: every child joins a Job Object that Windows closes when the app ends for any reason
/// (KILL_ON_JOB_CLOSE), which kills the children and everything they started.</item>
/// <item>Linux/macOS: on SIGTERM / SIGHUP / SIGQUIT and on an unhandled exception the tracked process trees are killed
/// before the app exits. (Only SIGKILL cannot be intercepted.)</item>
/// </list>
/// </summary>
public static partial class ChildProcessGuard
{
    private static readonly Lock Gate = new();
    private static readonly HashSet<Process> Running = [];
    private static readonly List<PosixSignalRegistration> Signals = [];
    private static nint _job;
    private static bool _installed;

    /// <summary>Call once at start-up (GUI and CLI).</summary>
    public static void Install()
    {
        lock (Gate)
        {
            if (_installed)
            {
                return;
            }

            _installed = true;
        }

        if (OperatingSystem.IsWindows())
        {
            _job = CreateKillOnCloseJob();
        }
        else
        {
            foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGHUP, PosixSignal.SIGQUIT })
            {
                // Default handling (exit) continues afterwards because the context is not cancelled.
                Signals.Add(PosixSignalRegistration.Create(signal, _ => KillAll()));
            }
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) => KillAll();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => KillAll();
    }

    /// <summary>Tracks <paramref name="process"/> until the returned scope is disposed.</summary>
    internal static IDisposable TrackScope(Process process)
    {
        Track(process);
        return new Scope(process);
    }

    private sealed class Scope(Process process) : IDisposable
    {
        public void Dispose() => Untrack(process);
    }

    /// <summary>Registers a freshly started child.</summary>
    internal static void Track(Process process)
    {
        if (OperatingSystem.IsWindows() && _job != 0)
        {
            // Failure is not fatal: Cancel/close still kill the tree the normal way.
            _ = AssignProcessToJobObject(_job, process.Handle);
        }

        lock (Gate)
        {
            Running.Add(process);
        }
    }

    internal static void Untrack(Process process)
    {
        lock (Gate)
        {
            Running.Remove(process);
        }
    }

    /// <summary>Kills every tracked child process tree.</summary>
    public static void KillAll()
    {
        Process[] snapshot;
        lock (Gate)
        {
            snapshot = [.. Running];
        }

        foreach (var process in snapshot)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
            }
        }
    }

    private static nint CreateKillOnCloseJob()
    {
        var job = CreateJobObjectW(0, null);
        if (job == 0)
        {
            return 0;
        }

        var info = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = JobObjectLimitKillOnJobClose },
        };
        var ok = SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ref info, (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>());
        return ok ? job : 0; // the handle intentionally stays open for the app's lifetime; Windows closes it on exit
    }

    private const uint JobObjectLimitKillOnJobClose = 0x2000;
    private const int JobObjectExtendedLimitInformationClass = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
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
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateJobObjectW(nint attributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(nint job, int infoClass, ref JobObjectExtendedLimitInformation info, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint job, nint process);
}
