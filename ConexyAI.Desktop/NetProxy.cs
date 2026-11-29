using System.Net;

namespace ConexyAI.Desktop;

/// <summary>
/// HTTP_PROXY: прокси для сервера и SignalR. Поддерживаются http://, https://, socks4://, socks5://.
/// Локальные адреса идут напрямую — иначе локальный тестовый сервер «пропадёт» за прокси.
/// </summary>
public static class NetProxy
{
    // PROXY_BYPASS_REGEX: BypassList — это список РЕГУЛЯРНЫХ выражений, а не файловых масок. Прежние
    // маски ["localhost", "127.0.0.1", "::1", "*.local"] давали невалидный regex "*.local", и WebProxy
    // бросал ArgumentException уже при создании: любая настройка прокси (файл настроек, переменные
    // окружения, `conexy proxy set`) роняла клиент вместо того, чтобы просто пойти через прокси.
    //
    // Причина, по которой шаблоны выглядят «длиннее хоста»: .NET проверяет их не по хосту, а по строке
    // "схема://хост[:порт]" (WebProxy.IsMatchInBypassList), поэтому схема и порт в шаблоне должны быть
    // допустимы — иначе якорь ^localhost$ не совпал бы ни разу.
    private static readonly string[] LocalBypassPatterns =
    [
        @"^([a-z][a-z0-9+.-]*://)?localhost(:\d+)?$",
        @"^([a-z][a-z0-9+.-]*://)?127\.0\.0\.1(:\d+)?$",
        @"^([a-z][a-z0-9+.-]*://)?\[?::1\]?(:\d+)?$",
        @"^([a-z][a-z0-9+.-]*://)?.*\.local(:\d+)?$",
    ];

    public static IWebProxy? FromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Equals("off", StringComparison.OrdinalIgnoreCase))
            return null;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return null;
        if (uri.Scheme is not ("http" or "https" or "socks4" or "socks4a" or "socks5" or "socks5h"))
            return null;

        try
        {
            return new WebProxy(uri)
            {
                BypassProxyOnLocal = true,
                BypassList = LocalBypassPatterns,
            };
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            // DEFENSIVE_PROXY: испорченная конфигурация прокси не должна ронять клиент и не должна
            // блокировать выход в сеть. Без прокси работаем напрямую — ровно как при пустой настройке;
            // эту же ветку использует IsValid, поэтому пользователь увидит "неверный прокси".
            return null;
        }
    }

    public static bool IsValid(string? url) =>
        string.IsNullOrWhiteSpace(url)
        || url.Equals("off", StringComparison.OrdinalIgnoreCase)
        || FromUrl(url) is not null;

    /// <summary>Адрес без логина и пароля — для сообщений и журналов.</summary>
    public static string Describe(string? url) =>
        url is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? $"{uri.Scheme}://{uri.Host}:{uri.Port}"
            : "напрямую";
}
