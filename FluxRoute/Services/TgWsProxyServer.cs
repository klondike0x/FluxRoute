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

    /// <param name="httpClientFactory">
    /// Фабрика HTTP-клиентов приложения: резолвер DoH берёт именованный клиент из DI,
    /// а не создаёт <c>new HttpClient</c> (ревью 2).
    /// </param>
    internal TgWsProxyServer(IHttpClientFactory? httpClientFactory = null)
    {
        _dnsResolver = new TgWsProxyDnsResolver(
            httpClientFactory?.CreateClient(Core.Services.HttpClientNames.Doh));
    }
    private readonly ConcurrentDictionary<string, long> _routeCooldowns = new();
    private readonly ConcurrentDictionary<string, string> _preferredRoutes = new();

    // ═══ v1.7.2 (issue #104): состояние маршрутов переживает перезапуск приложения и ПК ═══
    private readonly TgProxyRouteStateStore _routeStateStore = new();
    private int _routeStateSavePending;

    private readonly record struct WebSocketCandidate(
        string Target, string Host, string RouteKey, bool ResolveTarget, bool IsFront);

    private sealed class UpstreamDidNotRelayException(string message) : IOException(message);

    internal bool IsRunning { get; private set; }
    internal event Action<string>? Log;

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

                foreach (var candidate in OrderWebSocketCandidates(info, options))
                {
                    string? candidateTarget = candidate.ResolveTarget
                        ? await _dnsResolver.ResolveIpv4Async(candidate.Target, serverToken)
                        : candidate.Target;
                    if (string.IsNullOrWhiteSpace(candidateTarget))
                    {
                        MarkRouteFailure(info.DataCenter, info.IsMedia, candidate.RouteKey, candidate.IsFront, epoch);
                        if (options.Verbose)
                            WriteLog($"#{id}: DNS не разрешил {candidate.Host}");
                        continue;
                    }

                    bool bridgeStarted = false;
                    try
                    {
                        await using var ws = await TgWsSocket.ConnectAsync(
                            candidateTarget, candidate.Host, candidate.Host,
                            info.IsTest ? "/apiws_test" : "/apiws",
                            options.BufferSize, options.PreferIPv4, TimeSpan.FromSeconds(8), serverToken);
                        await ws.SendBinaryAsync(relayHandshake, serverToken);
                        WriteLog($"#{id}: WebSocket {candidate.Host} подключён через {candidateTarget}");
                        bridgeStarted = true;
                        await BridgeWebSocketAsync(local, ws, crypto, relayHandshake,
                            info.TransportWord, options, serverToken);
                        MarkRouteSuccess(info.DataCenter, info.IsMedia, candidate.RouteKey, epoch);
                        return;
                    }
                    catch (OperationCanceledException) when (serverToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        MarkRouteFailure(info.DataCenter, info.IsMedia, candidate.RouteKey, candidate.IsFront, epoch);
                        if (options.Verbose || ex is UpstreamDidNotRelayException)
                            WriteLog($"#{id}: WS {candidate.Host} недоступен — {ex.Message}");

                        // Once the bridge has read client bytes, the stream cannot be replayed
                        // through another upstream. Close this session so Telegram retries with
                        // the next route instead of receiving a truncated handshake.
                        if (bridgeStarted)
                            return;
                    }
                }

                string target = ResolveDataCenterTarget(info.DataCenter, info.IsTest, options);
                if (!string.IsNullOrWhiteSpace(target))
                {
                    try
                    {
                        await BridgeTcpAsync(local, target, relayHandshake, crypto, options, serverToken);
                        WriteLog($"#{id}: TCP fallback {target}:443 завершён");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        WriteLog($"#{id}: TCP fallback не удался — {ex.Message}");
                    }
                }
                else WriteLog($"#{id}: для DC{info.DataCenter} нет upstream target");
            }
            catch (OperationCanceledException) when (serverToken.IsCancellationRequested) { }
            catch (EndOfStreamException) { }
            catch (Exception ex)
            {
                WriteLog($"⚠ #{id}: ошибка сессии — {ex.Message}");
            }
        }
    }

    private static async Task BridgeWebSocketAsync(NetworkStream local, TgWsSocket ws,
        TgWsProxyProtocol.CryptoBridge crypto, byte[] relayHandshake,
        uint transport, TgWsProxyOptions options, CancellationToken serverToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        var ct = linked.Token;
        var splitter = new TgPacketSplitter(relayHandshake, transport);
        long firstClientByteAt = 0;
        int upstreamResponded = 0;
        var noRelay = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task SendPacketsAsync(IReadOnlyList<byte[]> packets)
        {
            if (packets.Count == 0) return;
            if (packets.Count == 1)
                await ws.SendBinaryAsync(packets[0], ct);
            else
                await ws.SendBatchAsync(packets, ct);
        }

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
                        await SendPacketsAsync(splitter.Flush());
                        break;
                    }

                    Interlocked.CompareExchange(ref firstClientByteAt, Environment.TickCount64, 0);
                    byte[] plain = crypto.ClientDecrypt.Transform(buffer.AsSpan(0, read));
                    byte[] encrypted = crypto.UpstreamEncrypt.Transform(plain);
                    await SendPacketsAsync(splitter.Push(encrypted));
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
                linked.Cancel();
            }
        }

        async Task UpstreamToClient()
        {
            try
            {
                while (true)
                {
                    byte[]? packet = await ws.ReceiveDataAsync(ct);
                    if (packet is null) break;
                    Interlocked.Exchange(ref upstreamResponded, 1);
                    byte[] plain = crypto.UpstreamDecrypt.Transform(packet);
                    byte[] encrypted = crypto.ClientEncrypt.Transform(plain);
                    await local.WriteAsync(encrypted, ct);
                }
            }
            catch (OperationCanceledException) { }
            finally { linked.Cancel(); }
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
                        linked.Cancel();
                        return;
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        Task clientTask = ClientToUpstream();
        Task upstreamTask = UpstreamToClient();
        Task monitorTask = MonitorFirstResponse();
        Task first = await Task.WhenAny(clientTask, upstreamTask, noRelay.Task);
        bool noRelayTriggered = first == noRelay.Task;

        // Both bridge loops share the CryptoBridge lifetime. Do not return until
        // both loops have observed cancellation; otherwise the caller can dispose
        // AES transforms while the other direction is still in Transform().
        linked.Cancel();
        Exception? bridgeException = null;
        try { await Task.WhenAll(clientTask, upstreamTask, monitorTask); }
        catch (Exception ex) { bridgeException = ex; }

        if (noRelayTriggered)
            throw new UpstreamDidNotRelayException("Telegram не ответил через этот WebSocket-маршрут за 10 секунд");

        if (first == upstreamTask && Volatile.Read(ref upstreamResponded) == 0
            && Volatile.Read(ref firstClientByteAt) != 0)
        {
            if (serverToken.IsCancellationRequested) return;
            if (bridgeException is not null)
                throw new UpstreamDidNotRelayException(bridgeException.Message);
            throw new UpstreamDidNotRelayException("WebSocket закрылся до первого ответа Telegram");
        }
    }
    private static async Task BridgeTcpAsync(NetworkStream local, string target,
        byte[] relayHandshake, TgWsProxyProtocol.CryptoBridge crypto,
        TgWsProxyOptions options, CancellationToken serverToken)
    {
        using var upstream = options.PreferIPv4
            ? new TcpClient(AddressFamily.InterNetwork)
            : new TcpClient();
        upstream.NoDelay = true;
        upstream.ReceiveBufferSize = options.BufferSize;
        upstream.SendBufferSize = options.BufferSize;
        await upstream.ConnectAsync(target, 443, serverToken);
        using NetworkStream remote = upstream.GetStream();
        await remote.WriteAsync(relayHandshake.ToArray(), serverToken);
        await remote.FlushAsync(serverToken);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        var ct = linked.Token;

        async Task ForwardUp()
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Max(16 * 1024, options.BufferSize));
            try
            {
                while (true)
                {
                    int read = await local.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                    if (read == 0) break;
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
                }
            }
            catch (OperationCanceledException) { }
            finally { ArrayPool<byte>.Shared.Return(buffer); linked.Cancel(); }
        }

        Task upstreamTask = ForwardUp();
        Task clientTask = ForwardDown();
        await Task.WhenAny(upstreamTask, clientTask);
        linked.Cancel();

        // Wait for both directions before disposing the upstream socket and crypto.
        try { await Task.WhenAll(upstreamTask, clientTask); } catch { }
    }
    private IReadOnlyList<WebSocketCandidate> OrderWebSocketCandidates(
        TgWsProxyProtocol.HandshakeInfo info, TgWsProxyOptions options)
    {
        int dc = TgWsProxyProtocol.GetWebSocketDataCenter(info.DataCenter);
        string preferenceKey = GetRoutePreferenceKey(dc, info.IsMedia);
        var candidates = BuildWebSocketCandidates(info, options).ToList();
        var fresh = candidates
            .Where(candidate => !IsRouteCooling(dc, info.IsMedia, candidate.RouteKey))
            .ToList();
        if (fresh.Count == 0) fresh = candidates;

        if (_preferredRoutes.TryGetValue(preferenceKey, out string? preferred))
        {
            var preferredCandidates = fresh.Where(candidate => candidate.RouteKey == preferred).ToList();
            fresh = preferredCandidates.Concat(fresh.Where(candidate => candidate.RouteKey != preferred)).ToList();
        }

        return fresh;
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

    /// <summary>
    /// Восстанавливает сохранённые маршруты: последний удачный становится первым кандидатом,
    /// а неудачные с прошлого запуска остаются в паузе (issue #104).
    /// </summary>
    private void RestoreRouteState()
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

    private static string ResolveDataCenterTarget(int dataCenter, bool isTest, TgWsProxyOptions options)
    {
        if (options.DataCenterTargets.TryGetValue(dataCenter, out string? configured)
            && !string.IsNullOrWhiteSpace(configured))
            return configured.Trim();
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