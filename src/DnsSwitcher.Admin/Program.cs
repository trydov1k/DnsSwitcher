using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security.Principal;
using DnsSwitcher.Core;
using DnsSwitcher.Infrastructure;

return OperatingSystem.IsWindows() ? Run(args) : 1;

[SupportedOSPlatform("windows")]
static int Run(string[] args)
{
    try
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            return 5;

        using var operationLock = new Mutex(false, @"Global\DnsSwitcher.DnsWrite");
        try
        {
            if (!operationLock.WaitOne(0))
                return 6;
        }
        catch (AbandonedMutexException)
        {
        }

        try
        {
            return Execute(args);
        }
        finally
        {
            operationLock.ReleaseMutex();
        }
    }
    catch (Exception error)
    {
        try { Console.Error.WriteLine(error.Message); }
        catch (IOException) { }
        return 1;
    }
}

[SupportedOSPlatform("windows")]
static int Execute(string[] args)
{
    var journal = SwitchJournal.Read();
    if (journal.Pending is { } pending)
    {
        if (!Recover(pending))
            return 7;
        journal = journal with { Pending = null };
        journal.Write();
    }

    if (args is ["uninstall"])
    {
        if (journal.Applied is { } assignment &&
            NetworkBinding.List().Any(adapter => adapter.Id == assignment.Adapter) &&
            WindowsDns.Read(assignment.Adapter).Matches(assignment.State))
            return Change(journal, assignment.Adapter, DnsState.Automatic, null);
        return 0;
    }

    if (args.Length < 2 || !Guid.TryParse(args[1], out var selected))
        return 2;

    if (args is ["reset", _])
        return Change(journal, selected, DnsState.Automatic, null);

    if (args is not ["apply", _, var ip, var url, var fingerprint] || Configuration.ParseIPv4(ip) is null)
        return 2;
    var expectedBinding = NetworkBinding.Capture(selected);
    if (!string.Equals(expectedBinding.Fingerprint, fingerprint, StringComparison.Ordinal))
        return 4;

    var template = url == "null" ? null : Configuration.ParseTemplate(url);
    if (url != "null" && template is null)
        return 2;

    if (journal.Applied is { } prior && prior.Adapter != selected &&
        NetworkBinding.List().Any(adapter => adapter.Id == prior.Adapter) &&
        WindowsDns.Read(prior.Adapter).Matches(prior.State))
        return 8;

    var desired = DnsState.Manual(ip, template?.AbsoluteUri);
    return Change(journal, selected, desired, new Assignment(selected, desired), expectedBinding);
}

[SupportedOSPlatform("windows")]
static int Change(SwitchJournal journal, Guid adapter, DnsState desired, Assignment? assignment,
    NetworkBinding? binding = null)
{
    var before = WindowsDns.Read(adapter);
    if (binding is not null && !binding.IsCurrent())
        return 4;

    var pending = new PendingChange(adapter, before, desired);
    (journal with { Pending = pending }).Write();
    try
    {
        if (binding is not null && !binding.IsCurrent())
        {
            journal.Write();
            return 4;
        }

        if (!before.Matches(desired))
            WindowsDns.Write(adapter, desired);
        if (!WindowsDns.Read(adapter).Matches(desired))
            throw new InvalidOperationException("Windows не подтвердила запрошенный режим DNS.");

        if (assignment is null && journal.Applied?.Adapter != adapter)
            assignment = journal.Applied;
        new SwitchJournal(assignment).Write();
        return 0;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error.Message);
        if (!Recover(pending))
            return 7;
        journal.Write();
        return 3;
    }
}

[SupportedOSPlatform("windows")]
static bool Recover(PendingChange pending)
{
    try
    {
        var current = WindowsDns.Read(pending.Adapter);
        if (current.Matches(pending.Before))
            return true;
        if (current.Matches(pending.Requested) ||
            current.SameServers(pending.Requested) && current.SameDoh(pending.Before) ||
            current.SameServers(pending.Before) && current.SameDoh(pending.Requested))
        {
            WindowsDns.Write(pending.Adapter, pending.Before);
            return WindowsDns.Read(pending.Adapter).Matches(pending.Before);
        }

        // The adapter has since been changed elsewhere. Preserve that configuration.
        return true;
    }
    catch (Exception error) when (error is Win32Exception or InvalidOperationException)
    {
        Console.Error.WriteLine(error.Message);
        return false;
    }
}
