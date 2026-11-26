using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace Monitoring.Agent.Collectors;

/// <summary>
/// Optional on-demand process dump. Kept behind an explicit Agent option because a full dump
/// can be large, contains process memory, and may briefly pause the target process.
/// </summary>
public static class ProcessDumpCapture
{
    public sealed record Result(string Status, string? Path, long? Bytes);

    public static Result TryCapture(
        int processId, string processName, string directory, int maxPerDay)
    {
        try
        {
            if (processId <= 0) return new Result("SkippedInvalidPid", null, null);
            Directory.CreateDirectory(directory);
            var today = DateTime.UtcNow.Date;
            var todayCount = Directory.EnumerateFiles(directory, "*.dmp", SearchOption.TopDirectoryOnly)
                .Count(path => File.GetLastWriteTimeUtc(path) >= today);
            if (todayCount >= Math.Clamp(maxPerDay, 1, 20))
                return new Result("SkippedDailyLimit", null, null);

            var safeName = new string(processName
                .Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').ToArray());
            if (string.IsNullOrWhiteSpace(safeName)) safeName = "process";
            var path = Path.Combine(directory,
                $"{safeName}-{processId}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.dmp");
            using var process = Process.GetProcessById(processId);
            using var file = File.Create(path);
            var ok = NativeMethods.MiniDumpWriteDump(
                process.Handle, processId, file.SafeFileHandle,
                MiniDumpType.WithFullMemory | MiniDumpType.WithHandleData |
                MiniDumpType.WithUnloadedModules | MiniDumpType.WithThreadInfo,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (!ok)
            {
                var error = new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                try { file.Close(); } catch { }
                try { File.Delete(path); } catch { }
                return new Result("Failed:" + error.NativeErrorCode, null, null);
            }
            file.Flush(true);
            var bytes = file.Length;
            return new Result("Captured", path, bytes);
        }
        catch (Exception ex)
        {
            return new Result("Failed:" + ex.GetType().Name, null, null);
        }
    }

    [Flags]
    private enum MiniDumpType : uint
    {
        WithHandleData = 0x00000002,
        WithUnloadedModules = 0x00000020,
        WithThreadInfo = 0x00001000,
        WithFullMemory = 0x00000002_0000
    }

    private static class NativeMethods
    {
        [DllImport("dbghelp.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool MiniDumpWriteDump(
            IntPtr hProcess, int processId, SafeHandle hFile, MiniDumpType dumpType,
            IntPtr exceptionParam, IntPtr userStreamParam, IntPtr callbackParam);
    }
}
