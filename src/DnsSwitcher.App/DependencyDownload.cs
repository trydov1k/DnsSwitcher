namespace DnsSwitcher.App;

internal static class DependencyDownload
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });

    public static async Task SaveAsync(Uri source, string destination, int sizeLimit, CancellationToken cancellation,
        bool sameHostOnly = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var uri = source;
        try
        {
            for (var redirects = 0; redirects < 6; redirects++)
            {
                if (uri.Scheme != Uri.UriSchemeHttps || (sameHostOnly && uri.Authority != source.Authority))
                    throw new InvalidOperationException("Сервер перенаправил загрузку на неподдерживаемый адрес.");

                using var response = await Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                {
                    uri = new Uri(uri, location);
                    continue;
                }

                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > sizeLimit)
                    throw new InvalidDataException("Скачанный файл превышает допустимый размер.");

                await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
                await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var buffer = new byte[81920];
                var remaining = sizeLimit;
                int count;
                while ((count = await input.ReadAsync(buffer, deadline.Token)) != 0)
                {
                    remaining -= count;
                    if (remaining < 0)
                        throw new InvalidDataException("Скачанный файл превышает допустимый размер.");
                    await output.WriteAsync(buffer.AsMemory(0, count), deadline.Token);
                }
                return;
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new TimeoutException("Загрузка не завершилась за пять минут.");
        }

        throw new InvalidOperationException("Сервер слишком много раз перенаправил запрос на загрузку.");
    }
}
