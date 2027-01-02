using System.Runtime.InteropServices;

namespace CloudJump.Voice;

/// <summary>
/// CJ-P2-13R(e): Win32 job-object containment for the whisper server that
/// <see cref="DefaultProcessLauncher"/> spawns.
/// <para>
/// A job object created with <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> dies
/// with its owner: when the last handle to the job is closed — whether by an
/// orderly dispose or by CloudJump crashing / being killed (the OS reaps every
/// handle at process exit) — the kernel terminates every process still in the
/// job. This is what stops a 1-3 GB whisper server from being orphaned when
/// CloudJump dies.
/// </para>
/// <para>
/// Containment is deliberately limited to processes CloudJump ITSELF spawned:
/// assignment happens in <see cref="DefaultProcessLauncher.Start"/>, before
/// that call returns. Servers adopted via the probe-before-spawn /
/// adopt-or-start path (see <see cref="WhisperServerManager.StartAsync"/>) are
/// already running and may have been started independently by the user — they
/// never pass through the launcher, so they are never assigned to a job, and
/// killing them on CloudJump exit would destroy a server the user started on
/// their own.
/// </para>
/// </summary>
internal static class ProcessJobObject
{
    /// <summary><c>JobObjectInformationClass</c> value selecting the extended-limit struct (winnt.h).</summary>
    private const int JobObjectExtendedLimitInformation = 9;

    /// <summary>Limit flag: terminate every process in the job when its last handle is closed.</summary>
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    /// <summary>Creates an unnamed job object with KILL_ON_JOB_CLOSE applied.</summary>
    /// <returns>The job handle, or <see cref="IntPtr.Zero"/> when creation/configuration failed.</returns>
    public static IntPtr CreateKillOnCloseJob()
    {
        IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var info = new ExtendedLimitInformation
        {
            BasicLimitInformation = { LimitFlags = JobObjectLimitKillOnJobClose },
        };
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, Marshal.SizeOf<ExtendedLimitInformation>()))
        {
            CloseHandle(job);
            return IntPtr.Zero;
        }

        return job;
    }

    /// <summary>
    /// Assigns a process to the job. Best effort: returns false when the
    /// assignment is refused (e.g. the process already exited before we could
    /// assign it, as happens to the adopt-or-start duplicate on "port in use").
    /// </summary>
    public static bool Assign(IntPtr jobHandle, IntPtr processHandle)
        => jobHandle != IntPtr.Zero && processHandle != IntPtr.Zero && AssignProcessToJobObject(jobHandle, processHandle);

    /// <summary>
    /// Closes a job handle. Any process still alive inside the job is
    /// terminated at that point (KILL_ON_JOB_CLOSE). Safe on
    /// <see cref="IntPtr.Zero"/>.
    /// </summary>
    public static void Close(IntPtr jobHandle)
    {
        if (jobHandle != IntPtr.Zero)
        {
            CloseHandle(jobHandle);
        }
    }

    // ---- win32 ----------------------------------------------------------------

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int jobObjectInformationClass,
        ref ExtendedLimitInformation lpJobObjectInformation,
        int cbJobObjectInformationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    // ---- struct layouts (field-for-field mirrors of winnt.h) ------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong IoReadOperations;
        public ulong IoWriteOperations;
        public ulong OtherOperations;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}