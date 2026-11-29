using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DnsSwitcher.Infrastructure;

public sealed record TrialCommand(string Action, string? Address = null, string? Template = null);

[SupportedOSPlatform("windows")]
public static class TrialPipe
{
    public const string ServiceName = "DnsSwitcher";
    public const string Name = "DnsSwitcher.DnsService.v1";
    public const PipeAccessRights ClientAccess =
        PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize | PipeAccessRights.ReadPermissions;

    public static int ClientProcessId(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var processId))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        return checked((int)processId);
    }

    public static void VerifyServer(NamedPipeClientStream pipe)
    {
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner?.IsWellKnown(WellKnownSidType.LocalSystemSid) != true)
            throw new UnauthorizedAccessException("Не удалось подтвердить подлинность службы DnsSwitcher.");
    }

    public static async Task<string?> ReadRequestAsync(StreamReader reader, CancellationToken cancellation)
    {
        var line = new StringBuilder();
        var buffer = new char[1];
        while (line.Length < 8192)
        {
            if (await reader.ReadAsync(buffer.AsMemory(), cancellation) == 0)
                return null;
            if (buffer[0] == '\n')
                return line.ToString();
            line.Append(buffer[0]);
        }

        throw new IOException("Слишком длинная команда DNS.");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
}
