using System.Net.Http;

namespace FluxRoute.Core.Services;

/// <summary>
/// Минимальная реализация IHttpClientFactory для использования вне DI-контейнера
/// (WPF designer, юнит-тесты).
/// </summary>
public sealed class DefaultHttpClientFactory : IHttpClientFactory
{
    private static readonly DefaultHttpClientFactory _instance = new();
    public static DefaultHttpClientFactory Instance => _instance;

    public HttpClient CreateClient(string name) => CreateClient(name, TimeSpan.FromSeconds(10));

    /// <summary>
    /// Создаёт клиент вне DI-контейнера: используется тестами, дизайнером и сервисами,
    /// которые могут работать без хоста (ревью 3: прямое создание HttpClient в прикладном коде запрещено).
    /// </summary>
    public static HttpClient CreateClient(string name, TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            EnableMultipleHttp2Connections = true
        };

        _ = name;
        return new HttpClient(handler) { Timeout = timeout };
    }
}
