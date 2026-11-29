using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace DnsSwitcher.Infrastructure;

public sealed record TrialCommand(string Action, string? Address = null, string? Template = null);

[SupportedOSPlatform("windows")]
public static class TrialPipe
{
    public static string Name(Guid key) => $"DnsSwitcher.Trial.{key:N}";

    public static void VerifyClient(NamedPipeServerStream pipe, int expected)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var actual))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        Verify(actual, expected);
    }

    public static void VerifyServer(NamedPipeClientStream pipe, int expected)
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var actual))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        Verify(actual, expected);
    }

    private static void Verify(uint actual, int expected)
    {
        if (actual != expected)
            throw new UnauthorizedAccessException("Подключился неожиданный процесс DnsSwitcher.");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
}
