using System.Net.Http;
using System.Buffers;
using System.IO;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace FluxRoute.Services;

internal sealed class TgWsProxyOptions
{
    internal string ListenHost { get; init; } = "127.0.0.1";
    internal int ListenPort { get; init; } = 1443;
    internal byte[] Secret { get; init; } = Array.Empty<byte>();
    internal IReadOnlyDictionary<int, string> DataCenterTargets { get; init; } =
        new Dictionary<int, string>();
    internal bool CloudflareEnabled { get; init; } = true;
    internal bool CloudflarePriority { get; init; } = false;
    internal bool CfUsePlainWebSocket { get; init; } = true;
    internal bool CloudflareDomainEnabled { get; init; }
    internal string CloudflareDomain { get; init; } = string.Empty;
    internal IReadOnlyList<string> CloudflareWorkerDomains { get; init; } = Array.Empty<string>();
    internal int BufferSize { get; init; } = 256 * 1024;
    internal int MaxConcurrentSessions { get; init; } = 16;
    internal bool PreferIPv4 { get; init; } = true;
    internal bool Verbose { get; init; }
}

/// <summary>Embedded local MTProto-to-WebSocket bridge.</summary>
internal sealed class TgWsProxyServer : IDisposable, IAsyncDisposable
{
    private static readonly string[] DefaultDataCenterHosts =
    [
        "149.154.175.50",
        "149.154.167.51",
        "149.154.175.100",
        "149.154.167.91",
        "149.154.171.5"
    ];
    private static readonly int[] TcpFallbackPorts = [443, 80, 5222];
    private static readonly IReadOnlyDictionary<int, string> DefaultSpecialDataCenterHosts =
        new Dictionary<int, string> { [203] = "91.105.192.100" };

    private static readonly string[] DefaultTestDataCenterHosts =
    [
        "149.154.175.10",
        "149.154.167.40",
        "149.154.175.117"
    ];

    // Keep the upstream fallback pool available even when no custom Cloudflare
    // domain or Worker has been configured.
    private static readonly string[] DefaultCloudflareDomains =
    [
        "pclead.co.uk", "offshor.co.uk", "cakeisalie.co.uk", "noskomnadzor.co.uk",
        "lovetrue.co.uk", "sorokdva.co.uk", "pyatdesyatdva.co.uk", "kartoshka.co.uk",
        "sorokodin.co.uk", "pyatdesyatodin.co.uk", "notelega.co.uk", "ebally.co.uk",
        "nebally.co.uk", "havegreatday.co.uk", "pomogite.co.uk", "fixtelega.co.uk",
        "sadnews.co.uk", "onedaychamp.co.uk", "stopblocking.co.uk", "nothingthere.co.uk"
    ];

    private readonly object _gate = new();
    private readonly ConcurrentDictionary<int, Task> _sessions = new();

    /// <summary>
    /// Эпоха работы сервера: увеличивается на каждом запуске. Сессии, начатые в прошлой эпохе,
    /// не меняют состояние маршрутов и не пишут его на диск после Stop/Start (ревью 3).
    /// </summary>
    private long _epoch;
    private CancellationTokenSource? _stopCts;
    private TcpListener? _listener;
    private TgWsProxyOptions? _options;
    private int _sessionId;
    private readonly TgWsProxyDnsResolver _dnsResolver;
    private readonly TgProxyRouteStateStore _routeStateStore;

    /// <param name="httpClientFactory">
    /// Фабрика HTTP-клиентов приложения: резолвер DoH берёт именованный клиент из DI,
    /// а не создаёт <c>new HttpClient</c> (ревью 2).
    /// </param>
    /// <param name="routeStateStore">Хранилище маршрутов; позволяет проверять восстановленное состояние.</param>
    internal TgWsProxyServer(
        IHttpClientFactory? httpClientFactory = null,
        TgProxyRouteStateStore? routeStateStore = null)
    {
        _dnsResolver = new TgWsProxyDnsResolver(
            httpClientFactory?.CreateClient(Core.Services.HttpClientNames.Doh));
        _routeStateStore = routeStateStore ?? new TgProxyRouteStateStore();
    }
    private readonly ConcurrentDictionary<string, long> _routeCooldowns = new();
    private readonly ConcurrentDictionary<string, string> _preferredRoutes = new();
    private readonly SemaphoreSlim _dialSlots = new(16, 16);
    private readonly Dictionary<string, long> _nextProbe = new();

    // ═══ v1.7.2 (issue #104): состояние маршрутов переживает перезапуск приложения и ПК ═══
    private int _routeStateSavePending;

    internal readonly record struct WebSocketCandidate(
        string Target, string Host, string RouteKey, bool ResolveTarget, bool IsFront, bool PlainWs = false)
    {
        internal int Port => PlainWs ? 80 : 443;
    }
    internal readonly record struct TcpFallbackCandidate(string Target, int Port, string RouteKey);

    private sealed class UpstreamDidNotRelayException(string message) : IOException(message);

    internal bool IsRunning { get; private set; }
    internal event Action<string>? Log;
    internal event Action<string>? FirstResponse;

    internal void Start(TgWsProxyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Secret.Length != 16)
            throw new ArgumentException("TG Proxy secret must contain 16 bytes.", nameof(options));
        if (options.ListenPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(options.ListenPort));

        lock (_gate)
        {
            if (IsRunning) return;
            _routeCooldowns.Clear();
            _preferredRoutes.Clear();
            _nextProbe.Clear();
            RestoreRouteState();
            IPAddress address = ResolveListenAddress(options.ListenHost);
            _listener = new TcpListener(address, options.ListenPort);
            _listener.Start();
            _stopCts = new CancellationTokenSource();
            _options = options;
            IsRunning = true;
            _epoch++;
        }

        WriteLog($"▶ TG WS Proxy (C#) слушает {options.ListenHost}:{options.ListenPort}");
        if (options.CloudflareEnabled && options.CfUsePlainWebSocket)
            WriteLog("⚠ CF-прокси и Worker: WS:80 без TLS. Прямые WebSocket: WSS:443.");
        var sessionPool = new SemaphoreSlim(
            Math.Clamp(options.MaxConcurrentSessions, 1, 64),
            Math.Clamp(options.MaxConcurrentSessions, 1, 64));
        _ = AcceptLoopAsync(_listener, _stopCts.Token, sessionPool);
    }

    /// <summary>
    /// Останавливает сервер. Активные сессии не меняют состояние маршрутов после остановки:
    /// эпоха увеличивается, а само ожидание завершения сессий ограничено временем (ревью 3).
    /// </summary>
    internal void Stop() => _ = StopAsync();

    /// <summary>
    /// Останавливает сервер и ограниченно ждёт завершения активных сессий (draining).
    /// </summary>
    /// <param name="drainTimeout">Предельное время ожидания завершения сессий.</param>
    internal async Task StopAsync(TimeSpan? drainTimeout = null, bool disposeAfterStop = false)
    {
        CancellationTokenSource? cts;
        TcpListener? listener;
        Task[] activeSessions;
        var disposedImmediately = false;
        lock (_gate)
        {
            if (!IsRunning)
            {
                // Ревью 5: даже для уже остановленного сервера освобождаем резолвер — иначе
                // Dispose()/DisposeAsync() после Stop() оставлял бы ресурсы занятыми.
                activeSessions = [];
                disposedImmediately = disposeAfterStop;
                if (disposeAfterStop)
                {
                    try { _dnsResolver.Dispose(); } catch { }
                }

                return;
            }

            IsRunning = false;
            cts = _stopCts;
            listener = _listener;
            _stopCts = null;
            _listener = null;
            _options = null;
            _epoch++;
            activeSessions = _sessions.Values.ToArray();
        }

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }

        // Сохраняем состояние маршрутов на выходе: следующее подключение Telegram начнётся
        // с уже проверенного маршрута (issue #104).
        try { PersistRouteState(); } catch { }

        if (activeSessions.Length > 0)
        {
            var timeout = drainTimeout ?? TimeSpan.FromSeconds(3);
            try
            {
                await Task.WhenAll(activeSessions).WaitAsync(timeout).ConfigureAwait(false);
                WriteLog($"⏹ Активные сессии TG Proxy завершены ({activeSessions.Length}).");
            }
            catch (TimeoutException)
            {
                WriteLog($"⚠️ Часть сессий TG Proxy не завершилась за {timeout.TotalSeconds:0} с — они больше не влияют на маршруты.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                WriteLog($"⚠️ Ошибка ожидания сессий TG Proxy: {ex.Message}");
            }
        }

        _sessions.Clear();

        if (disposeAfterStop && !disposedImmediately)
        {
            try { _dnsResolver.Dispose(); } catch { }
        }

        WriteLog("⏹ TG WS Proxy остановлен");
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct, SemaphoreSlim sessionPool)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(ct);
                client.NoDelay = true;
                var listenerOptions = _options;
                var sessionEpoch = Volatile.Read(ref _epoch);
                client.ReceiveBufferSize = listenerOptions?.BufferSize ?? 256 * 1024;
                client.SendBufferSize = listenerOptions?.BufferSize ?? 256 * 1024;
                try
                {
                    // Queue incoming clients instead of dropping them when the active-session limit is reached.
                    await sessionPool.WaitAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    client.Dispose();
                    break;
                }

                int id = Interlocked.Increment(ref _sessionId);
                var task = HandleClientAsync(id, client, ct, sessionEpoch);
                _sessions[id] = task;
                _ = task.ContinueWith(_ =>
                {
                    _sessions.TryRemove(id, out Task? removedTask);
                    try { sessionPool.Release(); } catch (ObjectDisposedException) { }
                },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { }
        catch (SocketException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            WriteLog($"⚠ Ошибка listener TG Proxy: {ex.Message}");
        }
    }

    private async Task HandleClientAsync(int id, TcpClient client, CancellationToken serverToken, long epoch)
    {
        using (client)
        using (NetworkStream local = client.GetStream())
        {
            var options = _options;
            if (options is null) return;

            try
            {
                byte[] handshake = await ReadExactAsync(local, TgWsProxyProtocol.HandshakeSize,
                    TimeSpan.FromSeconds(10), serverToken);
                if (!TgWsProxyProtocol.TryDecodeHandshake(handshake, options.Secret, out var info) || info is null)
                {
                    WriteLog($"⚠ #{id}: неверный MTProto handshake");
                    return;
                }

                byte[] relayHandshake = TgWsProxyProtocol.CreateRelayHandshake(info.ProtocolTag, info.WireDataCenter);
                using var crypto = TgWsProxyProtocol.CreateCrypto(info.ClientKeyMaterial, options.Secret, relayHandshake);
                WriteLog($"#{id}: DC{info.DataCenter}{(info.IsMedia ? " media" : string.Empty)} подключение");

                var websocketCandidates = OrderWebSocketCandidates(info, options, epoch);
                if (websocketCandidates.Count == 0)
                    WriteLog($"#{id}: все WebSocket-маршруты DC{info.DataCenter} на паузе; пробуем TCP fallback.");

                // Bound pre-relay work across all candidates, including DNS. Established
                // relays keep the server lifetime token and are not limited by this budget.
                using var websocketBudget = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
                websocketBudget.CancelAfter(TimeSpan.FromSeconds(24));
                long started = Environment.TickCount64;
                void ReportReply(string transport)
                {
                    if (serverToken.IsCancellationRequested) return;
                    WriteLog($"#{id}: первый ответ через {transport} передан клиенту за {Environment.TickCount64 - started} мс");
                    FirstResponse?.Invoke($"{DateTime.Now:HH:mm:ss} · DC{info.DataCenter}{(info.IsMedia ? " media" : "")} · {transport}");
                }

                async Task<TgWsSocket> Dial(WebSocketCandidate candidate, CancellationToken token)
                {
                    // Give the preferred route a head start without waiting for its timeout.
                    if (candidate != websocketCandidates[0] && Environment.TickCount64 - started < 200)
                        await Task.Delay(200, token);
                    await _dialSlots.WaitAsync(token);
                    try
                    {
                        string? candidateTarget = candidate.ResolveTarget
                            ? await _dnsResolver.ResolveIpv4Async(candidate.Target, token)
                            : candidate.Target;
                        if (string.IsNullOrWhiteSpace(candidateTarget))
                            throw new IOException("DNS не вернул адрес");

                        return await TgWsSocket.ConnectAsync(
                            candidateTarget, candidate.Host, candidate.Host,
                            info.IsTest ? "/apiws_test" : "/apiws",
                            options.BufferSize, options.PreferIPv4, TimeSpan.FromSeconds(8), token,
                            candidate.Port, useTls: !candidate.PlainWs);
                    }
                    finally { _dialSlots.Release(); }
                }

                void Failed(WebSocketCandidate route, Exception error)
                {
                    MarkRouteFailure(info.DataCenter, info.IsMedia, route.RouteKey, route.IsFront, epoch);
                    if (options.Verbose || error is UpstreamDidNotRelayException)
                        WriteLog($"#{id}: WS {route.Host}:{route.Port} недоступен — {error.Message}");
                }

                var selected = await SelectSocketAsync(websocketCandidates, Dial, Failed, websocketBudget.Token);
                if (serverToken.IsCancellationRequested && selected is null) return;
                if (selected is { } winner)
                {
                    var (candidate, ws) = winner;
                    await using var connection = ws;
                    try
                    {
                        // Only the winning upgrade sees the MTProto handshake. Never replay it.
                        await ws.SendBinaryAsync(relayHandshake, websocketBudget.Token);
                        websocketBudget.CancelAfter(Timeout.InfiniteTimeSpan);
                        WriteLog($"#{id}: WebSocket {candidate.Host} открыт, ожидаем данные");
                        await BridgeWebSocketAsync(local, ws.ReceiveDataAsync, ws.SendBatchAsync, crypto, relayHandshake,
                            info.TransportWord, options, serverToken, () =>
                            {
                                MarkRouteSuccess(info.DataCenter, info.IsMedia, candidate.RouteKey, epoch);
                                ReportReply($"WS {candidate.Host}:{candidate.Port}");
                            });
                    }
                    catch (Exception ex) when (!serverToken.IsCancellationRequested)
                    {
                        Failed(candidate, ex);
                    }
                    return;
                }
                if (websocketBudget.IsCancellationRequested)
                    WriteLog($"#{id}: исчерпан общий бюджет подключения WebSocket; пробуем TCP fallback.");

                var tcpCandidates = OrderTcpFallbackCandidates(info, options);
                if (tcpCandidates.Count == 0)
                {
                    WriteLog($"#{id}: все TCP fallback-маршруты DC{info.DataCenter} на паузе.");
                }
                else
                {
                    foreach (var candidate in tcpCandidates)
                    {
                        using var tcp = options.PreferIPv4
                            ? new TcpClient(AddressFamily.InterNetwork)
                            : new TcpClient();
                        tcp.NoDelay = true;
                        tcp.ReceiveBufferSize = options.BufferSize;
                        tcp.SendBufferSize = options.BufferSize;
                        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
                        connectTimeout.CancelAfter(TimeSpan.FromSeconds(3));
                        try
                        {
                            await tcp.ConnectAsync(candidate.Target, candidate.Port, connectTimeout.Token);
                        }
                        catch (OperationCanceledException) when (serverToken.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException || !serverToken.IsCancellationRequested)
                        {
                            MarkRouteFailure(info.DataCenter, info.IsMedia, candidate.RouteKey, isFront: false, epoch);
                            WriteLog($"#{id}: TCP fallback {candidate.Target}:{candidate.Port} не подключился — {ex.Message}");
                            continue;
                        }

                        try
                        {
                            // Once the relay handshake or client payload is sent, the MTProto
                            // crypto stream cannot safely be replayed to another upstream. If this
                            // endpoint fails, cool it down so a new client session tries the next one.
                            await BridgeTcpAsync(local, tcp, relayHandshake, crypto, options, serverToken, firstResponse: () =>
                            {
                                MarkTcpRouteSuccess(info.DataCenter, info.IsMedia, candidate.RouteKey, epoch);
                                ReportReply($"TCP {candidate.Target}:{candidate.Port}");
                            });
                            WriteLog($"#{id}: TCP fallback {candidate.Target}:{candidate.Port} завершён");
                        }
                        catch (UpstreamDidNotRelayException ex)
                        {
                            MarkRouteFailure(info.DataCenter, info.IsMedia, candidate.RouteKey, isFront: false, epoch);
                            WriteLog($"#{id}: TCP fallback {candidate.Target}:{candidate.Port} недоступен — {ex.Message}");
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            MarkRouteFailure(info.DataCenter, info.IsMedia, candidate.RouteKey, isFront: false, epoch);
                            WriteLog($"#{id}: TCP fallback {candidate.Target}:{candidate.Port} завершился ошибкой — {ex.Message}");
                        }
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (serverToken.IsCancellationRequested) { }
            catch (EndOfStreamException) { }
            catch (Exception ex)
            {
                WriteLog($"⚠ #{id}: ошибка сессии — {ex.Message}");
            }
        }
    }

    // Only probe early when TCP is also exhausted. Never clear the entire cooldown table.
    private IReadOnlyList<WebSocketCandidate> TryProbePausedRoute(
        TgWsProxyProtocol.HandshakeInfo info, TgWsProxyOptions options, long epoch)
    {
        string key = GetRoutePreferenceKey(info.DataCenter, info.IsMedia);
        lock (_gate)
        {
            long now = Environment.TickCount64;
            if (_epoch != epoch || _nextProbe.GetValueOrDefault(key) > now) return [];
            _nextProbe[key] = now + 10_000;
            return BuildWebSocketCandidates(info, options)
                .OrderBy(c => _routeCooldowns.GetValueOrDefault(BuildRouteStateKey(info.DataCenter, info.IsMedia, c.RouteKey)))
                .Take(1).ToArray();
        }
    }

    internal static async Task<(WebSocketCandidate Route, T Socket)?> SelectSocketAsync<T>(
        IReadOnlyList<WebSocketCandidate> routes, Func<WebSocketCandidate, CancellationToken, Task<T>> dial,
        Action<WebSocketCandidate, Exception> failed, CancellationToken budget) where T : class, IAsyncDisposable
    {
        using var race = CancellationTokenSource.CreateLinkedTokenSource(budget);
        T? winner = null;
        WebSocketCandidate route = default;
        try
        {
            await Parallel.ForEachAsync(routes.DistinctBy(c => c.RouteKey, StringComparer.OrdinalIgnoreCase),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = race.Token }, async (candidate, ct) =>
                {
                    T socket;
                    try { socket = await dial(candidate, ct); }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        if (!ct.IsCancellationRequested) failed(candidate, ex);
                        return;
                    }
                    if (!ct.IsCancellationRequested && Interlocked.CompareExchange(ref winner, socket, null) is null)
                    {
                        route = candidate;
                        race.Cancel();
                    }
                    else await socket.DisposeAsync();
                });
        }
        catch (OperationCanceledException) when (race.IsCancellationRequested) { }
        if (winner is null) return null;
        if (!budget.IsCancellationRequested) return (route, winner);
        await winner.DisposeAsync();
        return null;
    }

    internal static async Task<bool> BridgeWebSocketAsync(Stream local,
        Func<CancellationToken, Task<byte[]?>> receiveDataAsync,
        Func<IReadOnlyList<byte[]>, CancellationToken, Task> sendBatchAsync,
        TgWsProxyProtocol.CryptoBridge crypto, byte[] relayHandshake,
        uint transport, TgWsProxyOptions options, CancellationToken serverToken, Action? firstResponse = null)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        var ct = linked.Token;
        var splitter = new TgPacketSplitter(relayHandshake, transport);
        long firstClientByteAt = 0;
        int upstreamResponded = 0;
        var noRelay = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task ClientToUpstream()
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Max(16 * 1024, options.BufferSize));
            try
            {
                while (true)
                {
                    int read = await local.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                    if (read == 0)
                    {
                        await sendBatchAsync(splitter.Flush(), ct);
                        break;
                    }

                    Interlocked.CompareExchange(ref firstClientByteAt, Environment.TickCount64, 0);
                    byte[] plain = crypto.ClientDecrypt.Transform(buffer.AsSpan(0, read));
                    byte[] encrypted = crypto.UpstreamEncrypt.Transform(plain);
                    await sendBatchAsync(splitter.Push(encrypted), ct);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        async Task UpstreamToClient()
        {
            try
            {
                while (true)
                {
                    byte[]? packet = await receiveDataAsync(ct);
                    if (packet is null) break;
                    if (packet.Length == 0) continue;
                    byte[] plain = crypto.UpstreamDecrypt.Transform(packet);
                    byte[] encrypted = crypto.ClientEncrypt.Transform(plain);
                    await local.WriteAsync(encrypted, ct);
                    if (Interlocked.Exchange(ref upstreamResponded, 1) == 0) firstResponse?.Invoke();
                }
            }
            catch (OperationCanceledException) { }
        }

        async Task MonitorFirstResponse()
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(500, ct);
                    long firstByte = Volatile.Read(ref firstClientByteAt);
                    if (firstByte != 0 && Volatile.Read(ref upstreamResponded) == 0
                        && Environment.TickCount64 - firstByte >= 10_000)
                    {
                        noRelay.TrySetResult(true);
                        return;
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        Task clientTask = ClientToUpstream();
        Task upstreamTask = UpstreamToClient();
        Task monitorTask = MonitorFirstResponse();
        // Отменяем второе направление только после фиксации причины завершения:
        // иначе отменённое чтение могло завершиться раньше инициатора закрытия.
        Task first = await Task.WhenAny(clientTask, upstreamTask, noRelay.Task);
        bool noRelayTriggered = first == noRelay.Task;

        // Both bridge loops share the CryptoBridge lifetime. Do not return until
        // both loops have observed cancellation; otherwise the caller can dispose
        // AES transforms while the other direction is still in Transform().
        linked.Cancel();
        Exception? bridgeException = null;
        try { await Task.WhenAll(clientTask, upstreamTask, monitorTask); }
        catch (Exception ex) { bridgeException = ex; }

        if (serverToken.IsCancellationRequested) return false;
        if (noRelayTriggered)
            throw new UpstreamDidNotRelayException("Telegram не ответил через этот WebSocket-маршрут за 10 секунд");

        if (Volatile.Read(ref upstreamResponded) != 0) return true;

        // #104, #106: закрытие клиентом ничего не говорит о маршруте. Закрытие со стороны
        // WS до ответа — отказ, даже если клиент ещё не успел отправить первый пакет.
        if (first == clientTask) return false;
        throw new UpstreamDidNotRelayException(bridgeException?.Message
            ?? "WebSocket закрылся до первого ответа Telegram");
    }
    internal static async Task<bool> BridgeTcpAsync(NetworkStream local, TcpClient upstream,
        byte[] relayHandshake, TgWsProxyProtocol.CryptoBridge crypto,
        TgWsProxyOptions options, CancellationToken serverToken,
        TimeSpan? firstResponseTimeout = null, Action? firstResponse = null)
    {
        using NetworkStream remote = upstream.GetStream();
        await remote.WriteAsync(relayHandshake.ToArray(), serverToken);
        await remote.FlushAsync(serverToken);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        var ct = linked.Token;
        long firstClientByteAt = 0;
        int upstreamResponded = 0;
        long responseTimeoutMs = Math.Max(1, (long)(firstResponseTimeout ?? TimeSpan.FromSeconds(10)).TotalMilliseconds);
        var noRelay = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task ForwardUp()
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Max(16 * 1024, options.BufferSize));
            try
            {
                while (true)
                {
                    int read = await local.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                    if (read == 0) break;
                    Interlocked.CompareExchange(ref firstClientByteAt, Environment.TickCount64, 0);
                    byte[] plain = crypto.ClientDecrypt.Transform(buffer.AsSpan(0, read));
                    await remote.WriteAsync(crypto.UpstreamEncrypt.Transform(plain), ct);
                }
            }
            catch (OperationCanceledException) { }
            finally { ArrayPool<byte>.Shared.Return(buffer); linked.Cancel(); }
        }

        async Task ForwardDown()
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Max(16 * 1024, options.BufferSize));
            try
            {
                while (true)
                {
                    int read = await remote.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                    if (read == 0) break;
                    byte[] plain = crypto.UpstreamDecrypt.Transform(buffer.AsSpan(0, read));
                    await local.WriteAsync(crypto.ClientEncrypt.Transform(plain), ct);
                    if (Interlocked.Exchange(ref upstreamResponded, 1) == 0) firstResponse?.Invoke();
                }
            }
            catch (OperationCanceledException) { }
            finally { ArrayPool<byte>.Shared.Return(buffer); linked.Cancel(); }
        }

        async Task MonitorFirstResponse()
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    long sentAt = Volatile.Read(ref firstClientByteAt);
                    if (sentAt != 0 && Volatile.Read(ref upstreamResponded) == 0
                        && Environment.TickCount64 - sentAt >= responseTimeoutMs)
                    {
                        noRelay.TrySetResult(true);
                        linked.Cancel();
                        return;
                    }

                    await Task.Delay(100, ct);
                }
            }
            catch (OperationCanceledException) { }
        }

        Task upstreamTask = ForwardUp();
        Task clientTask = ForwardDown();
        Task monitorTask = MonitorFirstResponse();
        Task first = await Task.WhenAny(upstreamTask, clientTask, noRelay.Task);
        linked.Cancel();

        // Wait for both directions before disposing the upstream socket and crypto.
        try { await Task.WhenAll(upstreamTask, clientTask, monitorTask); } catch { }

        // The timeout monitor signals noRelay before cancelling the socket reads.
        // Either cancelled read can win WhenAny before the asynchronous signal is observed.
        if (noRelay.Task.IsCompletedSuccessfully)
            throw new UpstreamDidNotRelayException("Telegram не ответил через TCP-маршрут за 10 секунд");

        if ((first == clientTask || first == upstreamTask) && Volatile.Read(ref upstreamResponded) == 0
            && Volatile.Read(ref firstClientByteAt) != 0)
            throw new UpstreamDidNotRelayException("TCP-маршрут закрылся до первого ответа Telegram");

        return Volatile.Read(ref upstreamResponded) != 0;
    }
    internal IReadOnlyList<WebSocketCandidate> OrderWebSocketCandidates(
        TgWsProxyProtocol.HandshakeInfo info, TgWsProxyOptions options, long epoch = 0)
    {
        int dc = TgWsProxyProtocol.GetWebSocketDataCenter(info.DataCenter);
        string preferenceKey = GetRoutePreferenceKey(dc, info.IsMedia);
        var candidates = BuildWebSocketCandidates(info, options).ToList();
        var fresh = candidates
            .Where(candidate => !IsRouteCooling(dc, info.IsMedia, candidate.RouteKey))
            .ToList();
        // Не сбрасываем cooldown всех маршрутов одновременно: иначе при полном отказе upstream
        // каждая новая сессия снова перебирала бы те же WS-хосты. Если и TCP на паузе,
        // разрешаем одну пробу на DC и тип трафика раз в 10 секунд.
        if (fresh.Count == 0)
            return OrderTcpFallbackCandidates(info, options).Count > 0 ? []
                : TryProbePausedRoute(info, options, epoch);

        if (_preferredRoutes.TryGetValue(preferenceKey, out string? preferred))
        {
            var preferredCandidates = fresh.Where(candidate => candidate.RouteKey == preferred).ToList();
            fresh = preferredCandidates.Concat(fresh.Where(candidate => candidate.RouteKey != preferred)).ToList();
        }

        return fresh;
    }

    internal IReadOnlyList<TcpFallbackCandidate> OrderTcpFallbackCandidates(
        TgWsProxyProtocol.HandshakeInfo info, TgWsProxyOptions options)
    {
        int dc = TgWsProxyProtocol.GetWebSocketDataCenter(info.DataCenter);
        return ResolveDataCenterTargets(info.DataCenter, info.IsTest, options)
            .SelectMany(target => TcpFallbackPorts.Select(port =>
            {
                string routeKey = $"tcp:{target}:{port}";
                return new TcpFallbackCandidate(target, port, routeKey);
            }))
            .Where(candidate => !IsRouteCooling(dc, info.IsMedia, candidate.RouteKey))
            .ToArray();
    }

    private IReadOnlyList<WebSocketCandidate> BuildWebSocketCandidates(
        TgWsProxyProtocol.HandshakeInfo info, TgWsProxyOptions options)
    {
        string directTarget = ResolveDataCenterTarget(info.DataCenter, info.IsTest, options);
        int domainDataCenter = TgWsProxyProtocol.GetWebSocketDataCenter(info.DataCenter);
        string normalA = $"kws{domainDataCenter}.web.telegram.org";
        string normalB = $"kws{domainDataCenter}-1.web.telegram.org";
        var hosts = info.IsMedia ? new[] { normalB, normalA } : new[] { normalA, normalB };
        var candidates = new List<WebSocketCandidate>();

        foreach (string host in hosts)
        {
            string target = string.IsNullOrWhiteSpace(directTarget) ? host : directTarget;
            candidates.Add(new WebSocketCandidate(target, host, $"direct:{host}", false, false));
        }

        var frontCandidates = new List<WebSocketCandidate>();
        if (options.CloudflareEnabled && options.CloudflareDomainEnabled
            && !string.IsNullOrWhiteSpace(options.CloudflareDomain))
        {
            string baseDomain = options.CloudflareDomain.Trim().TrimEnd('.');
            string cfHost = baseDomain.Contains("{dc}", StringComparison.OrdinalIgnoreCase)
                ? baseDomain.Replace("{dc}", domainDataCenter.ToString(), StringComparison.OrdinalIgnoreCase)
                : $"kws{domainDataCenter}.{baseDomain}";
            frontCandidates.Add(new WebSocketCandidate(cfHost, cfHost, $"front:{cfHost}", true, true));
        }

        if (options.CloudflareEnabled)
        {
            foreach (string workerDomain in options.CloudflareWorkerDomains)
            {
                string workerHost = workerDomain.Trim().TrimEnd('.');
                if (string.IsNullOrWhiteSpace(workerHost)) continue;
                frontCandidates.Add(new WebSocketCandidate(workerHost, workerHost,
                    $"front:{workerHost}", true, true));
            }

            foreach (string baseDomain in DefaultCloudflareDomains)
            {
                string frontHost = $"kws{domainDataCenter}.{baseDomain}";
                frontCandidates.Add(new WebSocketCandidate(frontHost, frontHost,
                    $"front:{frontHost}", true, true));
            }
        }

        // Keep WSS cooldowns and preferred routes separate from WS on port 80.
        if (options.CfUsePlainWebSocket)
            for (int i = 0; i < frontCandidates.Count; i++)
                frontCandidates[i] = frontCandidates[i] with { PlainWs = true, RouteKey = $"front80:{frontCandidates[i].Host}" };

        if (options.CloudflarePriority && !info.IsMedia)
            candidates.InsertRange(0, frontCandidates);
        else
            candidates.AddRange(frontCandidates);
        return candidates;
    }

    internal static string BuildRouteStateKey(int dataCenter, bool isMedia, string routeKey)
    {
        int dc = TgWsProxyProtocol.GetWebSocketDataCenter(dataCenter);
        return $"{dc}|{(isMedia ? "media" : "main")}|{routeKey}";
    }

    private static string GetRoutePreferenceKey(int dataCenter, bool isMedia)
    {
        int dc = TgWsProxyProtocol.GetWebSocketDataCenter(dataCenter);
        return $"{dc}|{(isMedia ? "media" : "main")}";
    }

    private bool IsRouteCooling(int dc, bool isMedia, string routeKey)
    {
        string key = BuildRouteStateKey(dc, isMedia, routeKey);
        if (!_routeCooldowns.TryGetValue(key, out long expires)) return false;
        if (expires > Environment.TickCount64) return true;
        _routeCooldowns.TryRemove(key, out _);
        return false;
    }

    private void MarkRouteFailure(int dataCenter, bool isMedia, string routeKey, bool isFront, long epoch)
    {
        if (epoch != Volatile.Read(ref _epoch))
            return;

        string key = BuildRouteStateKey(dataCenter, isMedia, routeKey);
        _routeCooldowns[key] = Environment.TickCount64
            + (isFront ? 30_000 : 60_000);
        ScheduleRouteStateSave();
    }

    private void MarkRouteSuccess(int dataCenter, bool isMedia, string routeKey, long epoch)
    {
        if (epoch != Volatile.Read(ref _epoch))
            return;

        string key = BuildRouteStateKey(dataCenter, isMedia, routeKey);
        _routeCooldowns.TryRemove(key, out _);
        _preferredRoutes[GetRoutePreferenceKey(dataCenter, isMedia)] = routeKey;
        ScheduleRouteStateSave();
    }

    private void MarkTcpRouteSuccess(int dataCenter, bool isMedia, string routeKey, long epoch)
    {
        if (epoch != Volatile.Read(ref _epoch))
            return;

        _routeCooldowns.TryRemove(BuildRouteStateKey(dataCenter, isMedia, routeKey), out _);
        ScheduleRouteStateSave();
    }

    /// <summary>
    /// Восстанавливает сохранённые маршруты: последний удачный становится первым кандидатом,
    /// а неудачные с прошлого запуска остаются в паузе (issue #104).
    /// </summary>
    internal void RestoreRouteState()
    {
        var state = _routeStateStore.Load();
        long nowTicks = DateTimeOffset.UtcNow.UtcTicks;

        foreach (var (key, routeKey) in state.PreferredRoutes)
        {
            if (!string.IsNullOrWhiteSpace(routeKey))
                _preferredRoutes[key] = routeKey;
        }

        foreach (var (key, untilUtcTicks) in state.CooldownUntilUtcTicks)
        {
            long remainingMs = (untilUtcTicks - nowTicks) / TimeSpan.TicksPerMillisecond;
            if (remainingMs > 0)
                _routeCooldowns[key] = Environment.TickCount64 + remainingMs;
        }

        if (_preferredRoutes.Count > 0 || _routeCooldowns.Count > 0)
            WriteLog($"↻ Состояние маршрутов восстановлено: предпочтений {_preferredRoutes.Count}, на паузе {_routeCooldowns.Count}.");
    }

    /// <summary>
    /// Отложенная запись состояния маршрутов: успешные переключения и паузы идут пачками,
    /// а файл маленький, поэтому пишем не чаще раза в секунду.
    /// </summary>
    private void ScheduleRouteStateSave()
    {
        if (Interlocked.Exchange(ref _routeStateSavePending, 1) == 1)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1000).ConfigureAwait(false);
                PersistRouteState();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                WriteLog($"⚠ Не удалось сохранить состояние маршрутов TG Proxy: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _routeStateSavePending, 0);
            }
        });
    }

    private void PersistRouteState()
    {
        var cooldowns = new Dictionary<string, long>(StringComparer.Ordinal);
        long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        foreach (var (key, expiresAtTick) in _routeCooldowns)
        {
            long remainingMs = expiresAtTick - Environment.TickCount64;
            if (remainingMs > 0)
                cooldowns[key] = nowTicks + remainingMs * TimeSpan.TicksPerMillisecond;
        }

        _routeStateStore.Save(new TgProxyRouteState(
            new Dictionary<string, string>(_preferredRoutes, StringComparer.Ordinal),
            cooldowns));
    }

    internal static IReadOnlyList<string> ResolveDataCenterTargets(
        int dataCenter, bool isTest, TgWsProxyOptions options)
    {
        if (options.DataCenterTargets.TryGetValue(dataCenter, out string? configured)
            && !string.IsNullOrWhiteSpace(configured))
        {
            string customTarget = configured.Trim();
            string defaultTarget = ResolveDefaultDataCenterTarget(dataCenter, isTest);
            return string.IsNullOrWhiteSpace(defaultTarget)
                || string.Equals(customTarget, defaultTarget, StringComparison.OrdinalIgnoreCase)
                    ? [customTarget]
                    : [customTarget, defaultTarget];
        }

        string target = ResolveDefaultDataCenterTarget(dataCenter, isTest);
        return string.IsNullOrWhiteSpace(target) ? [] : [target];
    }

    private static string ResolveDataCenterTarget(int dataCenter, bool isTest, TgWsProxyOptions options) =>
        ResolveDataCenterTargets(dataCenter, isTest, options).FirstOrDefault() ?? string.Empty;

    private static string ResolveDefaultDataCenterTarget(int dataCenter, bool isTest)
    {
        if (!isTest && DefaultSpecialDataCenterHosts.TryGetValue(dataCenter, out string? special))
            return special;
        if (isTest)
            return dataCenter is >= 1 and <= 3 ? DefaultTestDataCenterHosts[dataCenter - 1] : string.Empty;
        return dataCenter is >= 1 and <= 5 ? DefaultDataCenterHosts[dataCenter - 1] : string.Empty;
    }

    private static IPAddress ResolveListenAddress(string host)
    {
        if (IPAddress.TryParse(host, out var address)) return address;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return IPAddress.Loopback;
        return IPAddress.Loopback;
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int length,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var buffer = new byte[length];
        int offset = 0;
        while (offset < length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, length - offset), timeoutCts.Token);
            if (read == 0) throw new EndOfStreamException();
            offset += read;
        }
        return buffer;
    }

    private void WriteLog(string text)
    {
        try { Log?.Invoke(text); } catch { }
    }

    /// <summary>
    /// Освобождает ресурсы. DNS-резолвер освобождается только ПОСЛЕ завершения активных сессий
    /// (ревью 4): раньше он уничтожался сразу, пока сессии ещё работали.
    /// </summary>
    public void Dispose() => _ = StopAsync(disposeAfterStop: true);

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await StopAsync(disposeAfterStop: true).ConfigureAwait(false);
}
