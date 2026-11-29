using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using DnsSwitcher.Core;
using DnsSwitcher.Infrastructure;

namespace DnsSwitcher.App;

internal sealed class DnsTrialSession : IAsyncDisposable
{
    private readonly Process process;
    private readonly NamedPipeClientStream pipe;
    private readonly StreamReader reader;
    private readonly StreamWriter writer;

    private DnsTrialSession(Process process, NamedPipeClientStream pipe)
    {
        this.process = process;
        this.pipe = pipe;
        reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true);
    }

    public static async Task<DnsTrialSession> StartAsync(NetworkBinding network, CancellationToken cancellation)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User?.Value ?? throw new InvalidOperationException("Не определён пользователь Windows.");
        var key = Guid.NewGuid();
        var launch = TrayApplication.AdminLaunch();
        foreach (var argument in new[] { "trial", network.AdapterId.ToString(), network.Fingerprint,
            key.ToString(), Environment.ProcessId.ToString(), owner })
            launch.ArgumentList.Add(argument);

        var process = TrayApplication.StartAdmin(launch);
        var pipe = new NamedPipeClientStream(".", TrialPipe.Name(key),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        var session = new DnsTrialSession(process, pipe);
        try
        {
            using var connected = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            connected.CancelAfter(TimeSpan.FromSeconds(12));
            var opening = pipe.ConnectAsync(connected.Token);
            var exiting = process.WaitForExitAsync(connected.Token);
            if (await Task.WhenAny(opening, exiting) == exiting)
            {
                await exiting;
                throw new InvalidOperationException(TrayApplication.AdminError(process.ExitCode));
            }
            await opening;
            TrialPipe.VerifyServer(pipe, process.Id);
            await session.ReadResponseAsync(connected.Token);
            await connected.CancelAsync();
            return session;
        }
        catch (Exception error)
        {
            await session.DisposeAsync();
            if (error is OperationCanceledException && !cancellation.IsCancellationRequested)
                throw new InvalidOperationException("Служебный процесс DNS не начал проверку вовремя.", error);
            throw;
        }
    }

    public Task ApplyAsync(ResolverResult candidate) =>
        SendAsync(new("apply", candidate.Resolver.Address.ToString(), candidate.Template?.AbsoluteUri));

    public Task KeepAsync() => SendAsync(new("commit"));

    public Task RevertAsync() => SendAsync(new("cancel"));

    private async Task SendAsync(TrialCommand command)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await writer.WriteLineAsync(JsonSerializer.Serialize(command).AsMemory(), deadline.Token);
        await writer.FlushAsync(deadline.Token);
        await ReadResponseAsync(deadline.Token);
    }

    private async Task ReadResponseAsync(CancellationToken cancellation)
    {
        var reply = await reader.ReadLineAsync(cancellation);
        if (!int.TryParse(reply, out var code))
            throw new IOException("Служебный процесс отключился во время проверки DNS.");
        if (code != 0)
            throw new InvalidOperationException(TrayApplication.AdminError(code));
    }

    public async ValueTask DisposeAsync()
    {
        pipe.Dispose(); // Closing the pipe also requests rollback after an interrupted test.
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            reader.Dispose();
            // The pipe is already closed. Every command was flushed before waiting for its reply.
            try { writer.Dispose(); }
            catch (Exception error) when (error is ObjectDisposedException or IOException) { }
            process.Dispose();
        }
    }
}
