using System.IO;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace FluxRoute.Services;

/// <summary>Resolves Telegram WebSocket front domains without relying solely on ISP DNS.</summary>
internal sealed class TgWsProxyDnsResolver : IDisposable
{
    /// <summary>
    /// DoH-эндпоинты для JSON-ответа. Cloudflare отдаёт JSON только при явном
    /// <c>ct=application/dns-json</c> — без него запрос к /dns-query возвращает ошибку, и первая
    /// попытка всегда была пустой тратой времени (issue #104).
    /// </summary>
    private static readonly string[] DefaultDohEndpoints =
    [
        // IP literals avoid making the fallback depend on the system DNS resolver it replaces.
        "https://1.1.1.1/dns-query?ct=application/dns-json",
        "https://8.8.8.8/resolve"
    ];

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _systemResolver;
    private readonly string[] _dohEndpoints;

    private readonly ConcurrentDictionary<string, (string Ip, long Expires)> _cache = new();
    private long _dohDownUntil;

    /// <param name="httpClient">
    /// Клиент для DoH-запросов. В приложении передаётся из <c>IHttpClientFactory</c>
    /// (именованный клиент DoH), что соответствует правилам DI (ревью 2).
    /// </param>
    /// <param name="dohHandler">Обработчик HTTP для тестов (используется, если клиент не передан).</param>
    /// <param name="systemResolver">Системный резолвер (по умолчанию <see cref="Dns.GetHostAddressesAsync(string, CancellationToken)"/>).</param>
    /// <param name="dohEndpoints">Список DoH-эндпоинтов.</param>
    /// <param name="dohTimeout">Таймаут DoH-запроса.</param>
    internal TgWsProxyDnsResolver(
        HttpClient? httpClient = null,
        HttpMessageHandler? dohHandler = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? systemResolver = null,
        string[]? dohEndpoints = null,
        TimeSpan? dohTimeout = null)
    {
        _systemResolver = systemResolver
            ?? ((host, token) => Dns.GetHostAddressesAsync(host, token));
        _dohEndpoints = dohEndpoints is { Length: > 0 } ? dohEndpoints : DefaultDohEndpoints;

        // В приложении клиент приходит из DI. Резервный вариант нужен только тестам и дизайнеру,
        // поэтому SocketsHttpHandler настраивается здесь же (соединение переиспользуется).
        _ownsHttpClient = httpClient is null;
        _http = httpClient
            ?? new HttpClient(
                dohHandler ?? new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(4) },
                disposeHandler: dohHandler is null)
            {
                Timeout = dohTimeout ?? TimeSpan.FromSeconds(6)
            };
    }

    internal async Task<string?> ResolveIpv4Async(string host, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out IPAddress? address))
            return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? host : null;

        if (_cache.TryGetValue(host, out var cached) && cached.Expires > Environment.TickCount64)
            return cached.Ip;

        // ═══ v1.7.2 (issue #104): системный резолвер и DoH запускаются ПАРАЛЛЕЛЬНО, побеждает
        // первый непустой ответ. Раньше DoH шёл первым (два эндпоинта по 6 секунд), и на холодном
        // старте после включения ПК первое подключение Telegram ждало до 12 секунд только на DNS,
        // а после этого ещё и лестницу маршрутов.
        using var systemCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationTokenSource? dohCancellation = null;
        Task<string?>? dohTask = null;
        bool dohCacheContinuationOwnsCancellation = false;
        var systemTask = ResolveViaSystemAsync(host, systemCancellation.Token);
        var pending = new List<Task<string?>> { systemTask };
        if (Environment.TickCount64 >= Volatile.Read(ref _dohDownUntil))
        {
            dohCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            dohTask = ResolveViaDohAsync(host, dohCancellation.Token, cancellationToken);
            pending.Add(dohTask);
        }

        try
        {
            while (pending.Count > 0)
            {
                Task<string?> finished = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(finished);

                string? ip = await finished.ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(ip))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (ReferenceEquals(finished, dohTask))
                    {
                        // Ответ DoH независим от ISP DNS и пригоден для кэширования.
                        _cache[host] = (ip, Environment.TickCount64 + 300_000);
                        return ip;
                    }

                    // Системный ответ может быть подменён провайдером. Возвращаем его для быстрого
                    // fallback, но не кэшируем и не отменяем независимый DoH: когда тот завершится,
                    // его проверенный ответ обновит кэш для следующих запросов.
                    if (dohTask is not null && dohCancellation is not null)
                    {
                        if (dohTask.IsCompleted)
                        {
                            string? dohIp = await dohTask.ConfigureAwait(false);
                            if (!string.IsNullOrWhiteSpace(dohIp))
                            {
                                _cache[host] = (dohIp, Environment.TickCount64 + 300_000);
                                return dohIp;
                            }
                        }
                        else
                        {
                            dohCacheContinuationOwnsCancellation = true;
                            _ = CacheDohAnswerAsync(host, dohTask, dohCancellation);
                        }
                    }

                    return ip;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        finally
        {
            try { systemCancellation.Cancel(); } catch (ObjectDisposedException) { }
            if (!dohCacheContinuationOwnsCancellation && dohCancellation is not null)
            {
                try { dohCancellation.Cancel(); } catch (ObjectDisposedException) { }
                dohCancellation.Dispose();
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return null;
    }

    private async Task CacheDohAnswerAsync(
        string host,
        Task<string?> dohTask,
        CancellationTokenSource dohCancellation)
    {
        try
        {
            string? ip = await dohTask.ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(ip))
                _cache[host] = (ip, Environment.TickCount64 + 300_000);
        }
        catch (OperationCanceledException)
        {
            // The caller canceled while the background DoH query was in flight.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The original caller already received a provisional system-DNS answer.
            Debug.WriteLine($"Фоновый DoH не обновил DNS-кэш для {host}: {ex.Message}");
        }
        finally
        {
            dohCancellation.Dispose();
        }
    }

    private async Task<string?> ResolveViaSystemAsync(string host, CancellationToken cancellationToken)
    {
        try
        {
            IPAddress[] addresses = await _systemResolver(host, cancellationToken).ConfigureAwait(false);
            return addresses
                .FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?
                .ToString();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch
        {
            // Ниже попробует DoH или вызывающая сторона перейдёт к следующему маршруту.
            return null;
        }
    }

    private async Task<string?> ResolveViaDohAsync(
        string host,
        CancellationToken cancellationToken,
        CancellationToken requestCancellationToken)
    {
        bool anyResponse = false;
        try
        {
            foreach (string endpoint in _dohEndpoints)
            {
                try
                {
                    var result = await QueryDohAsync(endpoint, host, cancellationToken).ConfigureAwait(false);
                    anyResponse |= result.Reachable;
                    if (!string.IsNullOrWhiteSpace(result.Ip))
                        return result.Ip;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return null;
                }
                catch
                {
                    // Пробуем следующий DoH-сервер.
                }
            }
        }
        finally
        {
            // Если ни один DoH-сервер не ответил, ставим паузу: иначе каждый новый хост
            // снова тратил бы секунды на заблокированные эндпоинты.
            if (!anyResponse
                && !cancellationToken.IsCancellationRequested
                && !requestCancellationToken.IsCancellationRequested)
                Volatile.Write(ref _dohDownUntil, Environment.TickCount64 + 30_000);
        }

        return null;
    }

    private async Task<(string? Ip, bool Reachable)> QueryDohAsync(
        string endpoint, string host, CancellationToken cancellationToken)
    {
        string separator = endpoint.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"{endpoint}{separator}name={Uri.EscapeDataString(host)}&type=A");
        request.Headers.TryAddWithoutValidation("Accept", "application/dns-json");

        using HttpResponseMessage response = await _http.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return (null, true);

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("Answer", out JsonElement answer)
            || answer.ValueKind != JsonValueKind.Array)
            return (null, true);

        foreach (JsonElement item in answer.EnumerateArray())
        {
            if (!item.TryGetProperty("type", out JsonElement type)
                || type.ValueKind != JsonValueKind.Number
                || type.GetInt32() != 1
                || !item.TryGetProperty("data", out JsonElement data))
                continue;

            string? ip = data.GetString();
            if (IPAddress.TryParse(ip, out IPAddress? address)
                && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                return (address.ToString(), true);
        }

        return (null, true);
    }

    public void Dispose()
    {
        // Клиент из DI принадлежит фабрике — его не освобождаем.
        if (_ownsHttpClient)
            _http.Dispose();
    }
}
