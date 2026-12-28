using System;
using System.Runtime.InteropServices;

namespace TrustSP.Helpers.ChildSession
{
    /// <summary>
    /// 读取真实 Windows 版本号。
    /// Environment.OSVersion 会受应用程序兼容性清单影响返回被虚报的版本，
    /// 这里直接调用 ntdll!RtlGetVersion 取内核版本，用于判断是否 Windows 11 及以上。
    /// </summary>
    internal static class OsVersionHelper
    {
        private static readonly Version CurrentVersion = GetOsVersion();

        internal static bool IsWindows11_OrGreater =>
            Environment.OSVersion.Platform == PlatformID.Win32NT
            && CurrentVersion >= new Version(10, 0, 22000);

        private static Version GetOsVersion()
        {
            var status = RtlGetVersion(out var versionInfo);
            if (status != 0)
            {
                return Environment.OSVersion.Version;
            }

            return new Version(
                (int)versionInfo.MajorVersion,
                (int)versionInfo.MinorVersion,
                (int)versionInfo.BuildNumber);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct OsVersionInfo
        {
            public uint Size;
            public uint MajorVersion;
            public uint MinorVersion;
            public uint BuildNumber;
            public uint PlatformId;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string ServicePack;
        }

        [DllImport("ntdll.dll")]
        private static extern int RtlGetVersion(out OsVersionInfo versionInfo);
    }
}