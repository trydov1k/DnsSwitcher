using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.ServiceProcess;
using DnsSwitcher.Infrastructure;

namespace DnsSwitcher.Admin;

[SupportedOSPlatform("windows")]
internal static class ServiceInstallation
{
    public static int Install()
    {
        var command = $"\"{Environment.ProcessPath}\" service";
        var result = Sc(Exists() ? "config" : "create", TrialPipe.ServiceName, "binPath=", command, "start=", "auto");
        if (result != 0)
            return result;

        using var service = new ServiceController(TrialPipe.ServiceName);
        if (service.Status == ServiceControllerStatus.Stopped)
            service.Start();
        service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
        return 0;
    }

    public static int Stop()
    {
        if (!Exists())
            return 0;

        using var service = new ServiceController(TrialPipe.ServiceName);
        if (service.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending))
            service.Stop();
        service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
        return 0;
    }

    public static int Remove(Func<int> cleanDns)
    {
        var result = Stop();
        if (result != 0)
            return result;
        result = cleanDns();
        if (result != 0)
            return result;
        return Exists() ? Sc("delete", TrialPipe.ServiceName) : 0;
    }

    private static bool Exists()
    {
        using var service = new ServiceController(TrialPipe.ServiceName);
        try { _ = service.Status; return true; }
        catch (InvalidOperationException error) when (error.InnerException is Win32Exception { NativeErrorCode: 1060 })
        {
            return false;
        }
    }

    private static int Sc(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить sc.exe.");
        process.WaitForExit();
        return process.ExitCode;
    }
}
