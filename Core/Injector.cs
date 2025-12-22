// Copyright (c) Thanh Duy-Steve Author (@thanhduykx) - original contributions. https://github.com/thanhduykx
using System.Runtime.InteropServices;
using System.Text;

namespace FreezeTag.Core;

/// <summary>
/// Launches an exe suspended, injects build\timehook.dll via CreateRemoteThread+LoadLibraryW,
/// then resumes. The target date travels via the FREEZETAG_FREEZE_FT env var.
/// </summary>
public static class Injector
{
    public static IntPtr LaunchFrozen(string exe, string args, long freezeFileTime, string dllPath, string? workingDir = null)
    {
        Environment.SetEnvironmentVariable("FREEZETAG_FREEZE_FT", freezeFileTime.ToString()); // child inherits

        exe = Path.GetFullPath(exe);
        var dir = workingDir ?? Path.GetDirectoryName(exe) ?? "";

        if (!CreateProcessW(exe, $"{exe} {args}", IntPtr.Zero, IntPtr.Zero,
                bInheritHandles: false, dwCreationFlags: CREATE_SUSPENDED,
                lpEnvironment: IntPtr.Zero, lpCurrentDirectory: dir,
                ref _si, out var pi))
            throw new InvalidOperationException($"CreateProcess failed (win32 error {Marshal.GetLastWin32Error()})");

        try
        {
            InjectDll(pi.hProcess, dllPath);
        }
        catch
        {
            TerminateProcess(pi.hProcess, 1);
            CloseHandle(pi.hProcess); CloseHandle(pi.hThread);
            throw;
        }

        ResumeThread(pi.hThread);
        CloseHandle(pi.hThread);
        return pi.hProcess; // caller owns: wait + close
    }

    /// <summary>Waits for a frozen launch; returns (exitCode, timedOut).</summary>
    public static (int ExitCode, bool TimedOut) WaitFrozen(IntPtr hProcess, int timeoutSeconds)
    {
        bool exited = WaitForSingleObject(hProcess, (uint)(timeoutSeconds * 1000)) == 0 /* WAIT_OBJECT_0 */;
        if (!GetExitCodeProcess(hProcess, out int exitCode))
            exitCode = 0;
        CloseHandle(hProcess);
        return (exitCode, !exited);
    }

    /// <summary>Locates build\timehook.dll walking up from the app's base directory.</summary>
    public static string LocateHookDll()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "build", "timehook.dll");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("timehook.dll not found — run build-hook.ps1 first.");
    }

    private static void InjectDll(IntPtr hProcess, string dllPath)
    {
        var kernel32 = GetModuleHandleW("kernel32.dll");
        var loadLibraryW = GetProcAddress(kernel32, "LoadLibraryW");
        if (loadLibraryW == IntPtr.Zero)
            throw new InvalidOperationException("LoadLibraryW not found");

        var pathBytes = Encoding.Unicode.GetBytes(dllPath + "\0");
        var remote = VirtualAllocEx(hProcess, IntPtr.Zero, (UIntPtr)pathBytes.Length,
            MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (remote == IntPtr.Zero)
            throw new InvalidOperationException($"VirtualAllocEx failed (win32 error {Marshal.GetLastWin32Error()})");

        try
        {
            if (!WriteProcessMemory(hProcess, remote, pathBytes, (UIntPtr)pathBytes.Length, out _))
                throw new InvalidOperationException($"WriteProcessMemory failed (win32 error {Marshal.GetLastWin32Error()})");

            var hThread = CreateRemoteThread(hProcess, IntPtr.Zero, 0, loadLibraryW, remote, 0, out _);
            if (hThread == IntPtr.Zero)
                throw new InvalidOperationException($"CreateRemoteThread failed (win32 error {Marshal.GetLastWin32Error()})");
            try
            {
                WaitForSingleObject(hThread, 10_000);
                if (!GetExitCodeThread(hThread, out var exitCode) || exitCode == 0)
                    throw new InvalidOperationException("LoadLibraryW in target process failed (dll load error)");
            }
            finally { CloseHandle(hThread); }
        }
        finally
        {
            VirtualFreeEx(hProcess, remote, UIntPtr.Zero, MEM_RELEASE);
        }
    }

    // ---------------- Win32 ----------------

    private const uint CREATE_SUSPENDED = 0x4;
    private const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000, MEM_RELEASE = 0x8000;
    private const uint PAGE_READWRITE = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOW
    {
        public int cb;
        public IntPtr lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    private static STARTUPINFOW _si = new() { cb = Marshal.SizeOf<STARTUPINFOW>() };

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(
        string lpApplicationName, string lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes,
        bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment,
        string lpCurrentDirectory, ref STARTUPINFOW lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, UIntPtr nSize, out IntPtr written);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateRemoteThread(IntPtr hProcess, IntPtr lpThreadAttributes, uint dwStackSize,
        IntPtr lpStartAddress, IntPtr lpParameter, uint dwCreationFlags, out uint threadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeThread(IntPtr hThread, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out int exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string name);
}
