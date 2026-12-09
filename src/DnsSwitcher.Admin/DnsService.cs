using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using DnsSwitcher.Infrastructure;

namespace DnsSwitcher.Admin;

[SupportedOSPlatform("windows")]
internal sealed class DnsService(Func<string[], StreamReader, StreamWriter, CancellationToken, int> execute)
    : ServiceBase
{
    private readonly CancellationTokenSource stopping = new();
    private Task? worker;

    protected override void OnStart(string[] args) => worker = Task.Run(() => ListenAsync(stopping.Token));

    protected override void OnStop()
    {
        stopping.Cancel();
        worker?.Wait(TimeSpan.FromSeconds(15));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            stopping.Dispose();
        base.Dispose(disposing);
    }

    private async Task ListenAsync(CancellationToken cancellation)
    {
        var permissions = new PipeSecurity();
        permissions.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        permissions.SetOwner(system);
        permissions.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        permissions.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            TrialPipe.ClientAccess, AccessControlType.Allow));

        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                using var pipe = NamedPipeServerStreamAcl.Create(TrialPipe.Name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, permissions);
                await pipe.WaitForConnectionAsync(cancellation);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                int result = 5;
                if (IsInstalledClient(pipe))
                {
                    using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    opening.CancelAfter(TimeSpan.FromSeconds(10));
                    var request = await TrialPipe.ReadRequestAsync(reader, opening.Token);
                    var arguments = request is null ? null : JsonSerializer.Deserialize<string[]>(request);
                    result = arguments is { Length: > 0 } && arguments[0] is "apply" or "reset" or "trial"
                        ? execute(arguments, reader, writer, cancellation) : 2;
                }
                writer.WriteLine(result);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return;
            }
            catch (Exception) when (!cancellation.IsCancellationRequested)
            {
                await Task.Delay(200, cancellation).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            catch (Exception) when (cancellation.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private static bool IsInstalledClient(NamedPipeServerStream pipe)
    {
        using var client = Process.GetProcessById(TrialPipe.ClientProcessId(pipe));
        var executable = client.MainModule?.FileName;
        return string.Equals(executable, Path.Combine(AppContext.BaseDirectory, "DnsSwitcher.App.exe"),
                   StringComparison.OrdinalIgnoreCase)
            || string.Equals(executable, Path.Combine(AppContext.BaseDirectory, "dnsswitcher.exe"),
                   StringComparison.OrdinalIgnoreCase);
    }
}
