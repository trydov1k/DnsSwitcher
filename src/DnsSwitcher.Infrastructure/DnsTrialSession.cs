using System.IO.Pipes;
using System.Security.Principal;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using DnsSwitcher.Core;

namespace DnsSwitcher.Infrastructure;

[SupportedOSPlatform("windows")]
public sealed class DnsTrialSession : IAsyncDisposable
{
    private readonly NamedPipeClientStream pipe = new(".", TrialPipe.Name, TrialPipe.ClientAccess, PipeOptions.Asynchronous,
        TokenImpersonationLevel.Identification, HandleInheritability.None);
    private readonly StreamReader reader;
    private readonly StreamWriter writer;

    private DnsTrialSession()
    {
        reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true);
    }

    public static async Task<DnsTrialSession> StartAsync(NetworkBinding network, CancellationToken cancellation)
    {
        var session = await ConnectAsync(cancellation);
        try
        {
            await session.SendAsync(new[] { "trial", network.AdapterId.ToString(), network.Fingerprint }, cancellation);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    public static async Task ApplyAsync(string[] arguments)
    {
        await using var session = await ConnectAsync(CancellationToken.None);
        await session.SendAsync(arguments, CancellationToken.None);
    }

    private static async Task<DnsTrialSession> ConnectAsync(CancellationToken cancellation)
    {
        var session = new DnsTrialSession();
        try
        {
            await session.pipe.ConnectAsync(5000, cancellation);
            TrialPipe.VerifyServer(session.pipe);
            return session;
        }
        catch (Exception error)
        {
            await session.DisposeAsync();
            if (error is TimeoutException)
                throw new InvalidOperationException("Служба DnsSwitcher недоступна. Проверьте, что она запущена.", error);
            throw;
        }
    }

    public Task ApplyAsync(ResolverResult candidate) =>
        SendAsync(new TrialCommand("apply", candidate.Resolver.Address.ToString(), candidate.Template?.AbsoluteUri),
            CancellationToken.None);

    public Task KeepAsync() => SendAsync(new TrialCommand("commit"), CancellationToken.None);

    public Task RevertAsync() => SendAsync(new TrialCommand("cancel"), CancellationToken.None);

    private async Task SendAsync<T>(T command, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await writer.WriteLineAsync(JsonSerializer.Serialize(command).AsMemory(), deadline.Token);
            await writer.FlushAsync(deadline.Token);
            var reply = await reader.ReadLineAsync(deadline.Token);
            if (!int.TryParse(reply, out var code))
                throw new IOException("Служба DnsSwitcher не вернула результат операции.");
            if (code != 0)
                throw new InvalidOperationException(AdminError(code));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new TimeoutException("Служба DnsSwitcher не ответила вовремя.");
        }
    }

    private static string AdminError(int status) => status switch
    {
        3 => "Windows не применила запрошенный режим DNS. Предыдущие настройки восстановлены.",
        4 => "Подключение или настройка DNS изменились. Повторите замер.",
        5 => "Служба DnsSwitcher отклонила запрос приложения.",
        6 => "Другая операция DNS ещё выполняется.",
        7 => "Не удалось подтвердить восстановление настроек DNS. Повторите операцию.",
        8 => "Сначала выключите DNS, назначенный приложением на прежнем адаптере.",
        9 => "Настройки DNS изменены извне. Текущая конфигурация сохранена.",
        _ => "Не удалось изменить настройки DNS."
    };

    public ValueTask DisposeAsync()
    {
        pipe.Dispose(); // Closing the pipe requests rollback after an interrupted test.
        reader.Dispose();
        try { writer.Dispose(); }
        catch (Exception error) when (error is ObjectDisposedException or IOException) { }
        return ValueTask.CompletedTask;
    }
}
