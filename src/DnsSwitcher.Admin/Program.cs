using System.ComponentModel;
using System.IO.Pipes;
using System.Text;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Security.AccessControl;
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

    if (journal.Trial is not null)
    {
        if (RevertTrial(journal) == 7)
            return 7;
        journal = SwitchJournal.Read();
    }

    if (args is ["trial", var adapter, var fingerprintArg, var pipeKey, var peer, var userSid] &&
        Guid.TryParse(adapter, out var trialAdapter) && Guid.TryParse(pipeKey, out var key) &&
        int.TryParse(peer, out var processId) && processId > 0)
        return RunTrial(journal, trialAdapter, fingerprintArg, key, processId, userSid);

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
    NetworkBinding? binding = null, SwitchJournal? afterFailure = null)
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
            (afterFailure ?? journal).Write();
            return 4;
        }

        if (!before.Matches(desired))
            WindowsDns.Write(adapter, desired);
        if (!WindowsDns.Read(adapter).Matches(desired))
            throw new InvalidOperationException("Windows не подтвердила запрошенный режим DNS.");

        if (assignment is null && journal.Applied?.Adapter != adapter)
            assignment = journal.Applied;
        (journal with { Applied = assignment, Pending = null }).Write();
        return 0;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error.Message);
        if (!Recover(pending))
            return 7;
        (afterFailure ?? journal).Write();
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

[SupportedOSPlatform("windows")]
static int RunTrial(SwitchJournal initial, Guid adapter, string fingerprint, Guid key, int peer, string owner)
{
    var access = new PipeSecurity();
    var applicationUser = new SecurityIdentifier(owner);
    access.AddAccessRule(new PipeAccessRule(applicationUser, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
        AccessControlType.Allow));
    using var identity = WindowsIdentity.GetCurrent();
    if (identity.User is not { } administrator)
        return 5;
    access.AddAccessRule(new PipeAccessRule(administrator, PipeAccessRights.FullControl, AccessControlType.Allow));

    using var pipe = NamedPipeServerStreamAcl.Create(TrialPipe.Name(key), PipeDirection.InOut, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, access);
    using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(30));
    using var connection = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
    connection.CancelAfter(TimeSpan.FromSeconds(15));
    pipe.WaitForConnectionAsync(connection.Token).GetAwaiter().GetResult();
    TrialPipe.VerifyClient(pipe, peer);
    using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
    using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
    if (initial.Applied is { } prior && prior.Adapter != adapter &&
        NetworkBinding.List().Any(item => item.Id == prior.Adapter) &&
        WindowsDns.Read(prior.Adapter).Matches(prior.State))
    {
        writer.WriteLine(8);
        return 8;
    }

    var binding = NetworkBinding.Capture(adapter);
    if (!string.Equals(binding.Fingerprint, fingerprint, StringComparison.Ordinal))
    {
        writer.WriteLine(4);
        return 4;
    }

    (initial with { Trial = new TrialChange(adapter, WindowsDns.Read(adapter), initial.Applied) }).Write();
    try
    {
        writer.WriteLine(0);
        while (reader.ReadLineAsync(lifetime.Token).AsTask().GetAwaiter().GetResult() is { } line)
        {
            var journal = SwitchJournal.Read();
            var trial = journal.Trial!;
            var command = JsonSerializer.Deserialize<TrialCommand>(line);
            switch (command)
            {
                case { Action: "cancel" }:
                    var rollback = RevertTrial(journal);
                    writer.WriteLine(rollback);
                    return rollback;
                case { Action: "commit" } when trial.LastCandidate is { } last:
                    if (binding.IsCurrent() && WindowsDns.Read(adapter).Matches(last))
                    {
                        (journal with { Trial = null }).Write();
                        writer.WriteLine(0);
                        return 0;
                    }

                    writer.WriteLine(4);
                    continue;
                case { Action: "apply", Address: { } address } when Configuration.ParseIPv4(address) is not null:
                    var template = command.Template is { } url ? Configuration.ParseTemplate(url) : null;
                    if (command.Template is not null && template is null)
                        break;
                    var expected = trial.LastCandidate ?? trial.Before;
                    if (journal.Pending is not null || !WindowsDns.Read(adapter).Matches(expected))
                    {
                        writer.WriteLine(9);
                        continue;
                    }

                    var desired = DnsState.Manual(address, template?.AbsoluteUri);
                    var attempted = trial with { LastCandidate = desired };
                    var status = Change(journal with { Trial = attempted }, adapter, desired,
                        new Assignment(adapter, desired), binding, journal);
                    writer.WriteLine(status);
                    continue;
            }
            writer.WriteLine(2);
        }
    }
    finally
    {
        var remaining = SwitchJournal.Read();
        if (remaining.Trial is not null)
            RevertTrial(remaining);
    }

    return 0;
}

[SupportedOSPlatform("windows")]
static int RevertTrial(SwitchJournal journal)
{
    if (journal.Trial is not { } trial)
        return 0;

    if (journal.Pending is { } pending)
    {
        if (!Recover(pending))
            return 7;
        journal = journal with { Pending = null };
    }

    var current = WindowsDns.Read(trial.Adapter);
    if (current.Matches(trial.Before) || trial.LastCandidate is null)
    {
        (journal with { Applied = trial.PreviousAssignment, Trial = null }).Write();
        return 0;
    }

    if (!current.Matches(trial.LastCandidate) &&
        !(journal.Applied is { } applied && applied.Adapter == trial.Adapter && current.Matches(applied.State)))
    {
        (journal with { Applied = trial.PreviousAssignment, Trial = null }).Write();
        return 9;
    }

    var result = Change(journal, trial.Adapter, trial.Before, trial.PreviousAssignment);
    if (result != 0)
        return 7;
    (SwitchJournal.Read() with { Trial = null }).Write();
    return 0;
}
