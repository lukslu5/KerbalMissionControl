#pragma warning disable CS8603, CS8618, CS8625
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace KspMissionControl.Bridge.Core
{
    public sealed class CompanionLaunchPaths
    {
        public string CompanionExePath { get; set; }
        public string CompanionDirectory { get; set; }
        public string ModelsDir { get; set; }
        public string CacheDir { get; set; }
    }

    public static class CompanionProcessSupport
    {
        public static CompanionLaunchPaths ResolvePaths(string kspRootPath, string localAppDataPath = null)
        {
            string root = string.IsNullOrEmpty(kspRootPath) ? "." : kspRootPath;

            string companionDir = Path.GetFullPath(
                Path.Combine(root, "GameData", "KerbalMissionControl", "PluginData", "Companion"));
            string companionExe = Path.Combine(companionDir, "KspMissionControl.Companion.exe");
            string modelsDir = Path.Combine(companionDir, "models");
            string cacheDir = Path.Combine(companionDir, "ov_cache");

            return new CompanionLaunchPaths
            {
                CompanionExePath = companionExe,
                CompanionDirectory = companionDir,
                ModelsDir = modelsDir,
                CacheDir = cacheDir
            };
        }

        public static int AllocateFreeLoopbackPort()
        {
            TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            try
            {
                listener.Start();
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            finally
            {
                listener.Stop();
            }
        }

        public static string BuildCompanionArguments(int port, int parentPid, string modelsDir, string cacheDir)
        {
            return string.Format(
                "--serve --port {0} --parent-pid {1} --models-dir \"{2}\" --cache-dir \"{3}\"",
                port,
                parentPid,
                modelsDir ?? string.Empty,
                cacheDir ?? string.Empty);
        }
    }

    public sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeJobHandle() : base(true)
        {
        }

        protected override bool ReleaseHandle()
        {
            return JobObjectNative.CloseHandle(handle);
        }
    }

    public static class JobObjectNative
    {
        public const int JobObjectExtendedLimitInformation = 9;
        public const uint JobObjectLimitKillOnJobClose = 0x00002000u;

        [StructLayout(LayoutKind.Sequential)]
        public struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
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
        public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeJobHandle CreateJobObjectW(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetInformationJobObject(
            SafeJobHandle hJob,
            int jobObjectInfoClass,
            IntPtr lpJobObjectInfo,
            uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AssignProcessToJobObject(SafeJobHandle hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr hObject);

        public static SafeJobHandle CreateKillOnCloseJob(out int lastError)
        {
            lastError = 0;
            SafeJobHandle handle = CreateJobObjectW(IntPtr.Zero, null);
            if (handle == null || handle.IsInvalid)
            {
                lastError = Marshal.GetLastWin32Error();
                if (handle != null)
                {
                    handle.Dispose();
                }
                return null;
            }

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;

            int size = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ptr, (uint)size))
                {
                    lastError = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    return null;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            return handle;
        }
    }
}
