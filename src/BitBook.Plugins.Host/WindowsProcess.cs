// SPDX-License-Identifier: GPL-3.0-or-later
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BitBook.Plugins.Host;

/// <summary>
/// Starting a program in an AppContainer: <see cref="Process.Start()"/> can't, so this calls Windows' own
/// <c>CreateProcess</c> with the container's identity, exactly three inherited handles, and a job object.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsProcess
{
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateNoWindow = 0x08000000;
    private const int StartfUseStdHandles = 0x00000100;
    private const int AttributeHandleList = 0x00020002;
    private const int AttributeSecurityCapabilities = 0x00020009;
    private const int AttributeJobList = 0x0002000D;

    /// <summary>What to start, and how.</summary>
    /// <param name="Program">The program's full path.</param>
    /// <param name="Arguments">Its arguments.</param>
    /// <param name="Environment">All of its environment.</param>
    /// <param name="WorkingDirectory">Where it starts.</param>
    /// <param name="Container">The AppContainer's identity.</param>
    /// <param name="Job">The job it runs in from the start.</param>
    /// <param name="Input">Its standard input (inheritable).</param>
    /// <param name="Output">Its standard output (inheritable).</param>
    /// <param name="Error">Its standard error (inheritable).</param>
    public sealed record Launch(
        string Program, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment, string WorkingDirectory, SecurityIdentifier Container, Job Job,
        SafePipeHandle Input, SafePipeHandle Output, SafePipeHandle Error);

    /// <summary>The AppContainer identity that belongs to <paramref name="name"/>, registered or not.</summary>
    public static SecurityIdentifier AppContainerSid(string name)
    {
        Marshal.ThrowExceptionForHR(DeriveAppContainerSidFromAppContainerName(name, out IntPtr sid));
        try
        {
            return new SecurityIdentifier(sid);
        }
        finally
        {
            _ = FreeSid(sid);
        }
    }

    /// <summary>Starts the program. It runs only once its <see cref="Process"/> is ready to follow it.</summary>
    /// <exception cref="Win32Exception">Windows refused.</exception>
    public static Process Start(Launch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        using Memory memory = new();
        IntPtr handles = memory.Pointers(launch.Input.DangerousGetHandle(), launch.Output.DangerousGetHandle(), launch.Error.DangerousGetHandle());
        IntPtr jobs = memory.Pointers(launch.Job.DangerousGetHandle());
        byte[] sid = new byte[launch.Container.BinaryLength];
        launch.Container.GetBinaryForm(sid, 0);
        SecurityCapabilities capabilities = new() { AppContainerSid = memory.Bytes(sid) }; // none: no network, no libraries, nothing
        IntPtr capability = memory.Structure(capabilities);

        StartupInfoEx startup = new()
        {
            Size = Marshal.SizeOf<StartupInfoEx>(),
            Flags = StartfUseStdHandles,
            Input = launch.Input.DangerousGetHandle(),
            Output = launch.Output.DangerousGetHandle(),
            Error = launch.Error.DangerousGetHandle(),
            Attributes = memory.AttributeList(
                (AttributeHandleList, handles, 3 * IntPtr.Size),
                (AttributeSecurityCapabilities, capability, Marshal.SizeOf<SecurityCapabilities>()),
                (AttributeJobList, jobs, IntPtr.Size)),
        };
        IntPtr commandLine = memory.Text(WindowsCommandLine.Of([launch.Program, .. launch.Arguments]));
        IntPtr environment = memory.Text(string.Concat(launch.Environment.Select(v => $"{v.Key}={v.Value}\0")) + "\0");
        if (!CreateProcess(launch.Program, commandLine, IntPtr.Zero, IntPtr.Zero, inheritHandles: true,
            CreateSuspended | CreateUnicodeEnvironment | ExtendedStartupInfoPresent | CreateNoWindow, environment, launch.WorkingDirectory, ref startup, out ProcessInformation started))
        {
            throw new Win32Exception();
        }

        using SafeProcessHandle own = new(started.Process, ownsHandle: true);
        using SafeProcessHandle thread = new(started.Thread, ownsHandle: true); // closed the same way
        Process? process = null;
        try
        {
            process = Process.GetProcessById(started.ProcessId);
            _ = process.SafeHandle; // opened now, so its exit code can be read however soon it ends
            if (ResumeThread(started.Thread) == uint.MaxValue)
            {
                throw new Win32Exception();
            }

            return process;
        }
        catch
        {
            _ = TerminateProcess(own, 1);
            process?.Dispose();
            throw;
        }
    }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int CreateAppContainerProfile(string name, string displayName, string description, IntPtr capabilities, int count, out IntPtr sid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int DeleteAppContainerProfile(string name);

    [DllImport("advapi32.dll")]
    private static extern IntPtr FreeSid(IntPtr sid);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(
        string program, IntPtr commandLine, IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags,
        IntPtr environment, string workingDirectory, ref StartupInfoEx startup, out ProcessInformation started);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, IntPtr name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(Job job, int kind, ref JobLimits limits, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>A job object whose processes end when its last handle closes: with the daemon, however that ends.</summary>
    public sealed class Job : SafeHandleZeroOrMinusOneIsInvalid
    {
        private const int ExtendedLimitInformation = 9;
        private const uint KillOnJobClose = 0x2000;

        /// <summary>Creates it.</summary>
        public Job()
            : base(ownsHandle: true)
        {
            SetHandle(CreateJobObject(IntPtr.Zero, IntPtr.Zero));
            JobLimits limits = new() { LimitFlags = KillOnJobClose };
            if (IsInvalid || !SetInformationJobObject(this, ExtendedLimitInformation, ref limits, Marshal.SizeOf<JobLimits>()))
            {
                Win32Exception failure = new();
                Dispose();
                throw failure;
            }
        }

        /// <inheritdoc />
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    /// <summary>
    /// A container Windows knows: without this, starting a program in it fails with "file not found". It's the user's own (no
    /// administrator), with a folder under <c>%LOCALAPPDATA%\Packages</c>; both go when it's disposed. One left by a daemon
    /// that was killed is used again, and goes then.
    /// </summary>
    public sealed class Registration : IDisposable
    {
        private const int AlreadyExists = unchecked((int)0x800700B7);
        private readonly string _name;

        /// <summary>Registers it.</summary>
        /// <exception cref="InvalidOperationException">Windows refused.</exception>
        public Registration(string name)
        {
            _name = name;
            int result = CreateAppContainerProfile(name, "BitBook plugin", "Keeps a BitBook plugin from your files and the internet", IntPtr.Zero, 0, out IntPtr sid);
            if (result == 0)
            {
                _ = FreeSid(sid);
            }
            else if (result != AlreadyExists)
            {
                throw new InvalidOperationException($"The plugin's sandbox can't be set up here: {Marshal.GetExceptionForHR(result)?.Message}");
            }
        }

        /// <inheritdoc />
        public void Dispose() => _ = DeleteAppContainerProfile(_name); // a failure leaves it for the next start
    }

    /// <summary>Unmanaged memory for one call, freed together.</summary>
    private sealed class Memory : IDisposable
    {
        private readonly List<IntPtr> _blocks = [];
        private readonly List<IntPtr> _lists = [];

        public IntPtr Bytes(byte[] value)
        {
            IntPtr block = Block(value.Length);
            Marshal.Copy(value, 0, block, value.Length);
            return block;
        }

        public IntPtr Text(string value) => Bytes(Encoding.Unicode.GetBytes(value + "\0"));

        public IntPtr Pointers(params IntPtr[] values)
        {
            IntPtr block = Block(values.Length * IntPtr.Size);
            Marshal.Copy(values, 0, block, values.Length);
            return block;
        }

        public IntPtr Structure<T>(T value)
            where T : struct
        {
            IntPtr block = Block(Marshal.SizeOf<T>());
            Marshal.StructureToPtr(value, block, fDeleteOld: false);
            return block;
        }

        public IntPtr AttributeList(params (int Attribute, IntPtr Value, int Size)[] attributes)
        {
            IntPtr size = IntPtr.Zero;
            _ = InitializeProcThreadAttributeList(IntPtr.Zero, attributes.Length, 0, ref size); // fails, and says the size
            IntPtr list = Block(checked((int)size));
            if (!InitializeProcThreadAttributeList(list, attributes.Length, 0, ref size))
            {
                throw new Win32Exception();
            }

            _lists.Add(list);
            foreach ((int attribute, IntPtr value, int length) in attributes)
            {
                if (!UpdateProcThreadAttribute(list, 0, attribute, value, length, IntPtr.Zero, IntPtr.Zero))
                {
                    throw new Win32Exception();
                }
            }

            return list;
        }

        public void Dispose()
        {
            foreach (IntPtr list in _lists)
            {
                DeleteProcThreadAttributeList(list);
            }

            foreach (IntPtr block in _blocks)
            {
                Marshal.FreeHGlobal(block);
            }
        }

        private IntPtr Block(int size)
        {
            IntPtr block = Marshal.AllocHGlobal(size);
            _blocks.Add(block);
            return block;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Size;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public int CharactersX;
        public int CharactersY;
        public int Fill;
        public int Flags;
        public short ShowWindow;
        public short Reserved2Size;
        public IntPtr Reserved2;
        public IntPtr Input;
        public IntPtr Output;
        public IntPtr Error;
        public IntPtr Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityCapabilities
    {
        public IntPtr AppContainerSid;
        public IntPtr Capabilities;
        public int CapabilityCount;
        public int Reserved;
    }

    /// <summary><c>JOBOBJECT_EXTENDED_LIMIT_INFORMATION</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public long ProcessTime;
        public long JobTime;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSet;
        public UIntPtr MaximumWorkingSet;
        public uint ActiveProcesses;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
        public ulong ReadOperations;
        public ulong WriteOperations;
        public ulong OtherOperations;
        public ulong ReadBytes;
        public ulong WriteBytes;
        public ulong OtherBytes;
        public UIntPtr ProcessMemory;
        public UIntPtr JobMemory;
        public UIntPtr PeakProcessMemory;
        public UIntPtr PeakJobMemory;
    }
}
