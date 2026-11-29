using System.Net;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using ConexyAI.Desktop;

// ARG_DISPATCH: `--dir <папка>` не должен превращаться в подкоманду. Баг был реальный: `conexy --dir logout`
// выполнял logout и удалял ключ, `conexy --dir projects` печатал проекты, а папку с именем команды нельзя
// было открыть в чате. Здесь проверяется чистый разбор аргументов, без запуска клиента.
// PROXY_BYPASS_REGEX: BypassList — регулярные выражения; невалидная маска "*.local" роняла WebProxy и с ней
// любую настройку прокси. Проверяем, что шаблоны валидны и локальные адреса действительно идут напрямую.
internal static class DesktopCommandLineTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("desktop cli: option values are not subcommands (--dir logout must not log out)",
            OptionValuesAreNotCommandsAsync);
        TestRegistry.Add("desktop cli: the first positional token decides between a command and a chat",
            FirstPositionalDecidesAsync);
        TestRegistry.Add("desktop cli: window flags keep the chat path", FlagsKeepChatAsync);
        TestRegistry.Add("desktop cli: helper commands take their positional arguments after the command",
            ArgsAfterCommandAsync);
        TestRegistry.Add("net proxy: bypass entries are valid regexes and local hosts skip the proxy", BypassAsync);
        TestRegistry.Add("net proxy: unsupported or malformed proxy config falls back to direct", BadConfigAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static Task OptionValuesAreNotCommandsAsync()
    {
        // Раньше первый токен без "--" считался командой, поэтому эти запуски делали не то, что просили.
        Assert(CommandLine.FindCommand(["--dir", "logout"]) is null, "--dir logout is a folder, not the logout command");
        Assert(CommandLine.FindCommand(["--dir", "projects"]) is null, "--dir projects is a folder, not the projects command");
        Assert(CommandLine.FindCommand(["--dir", "help"]) is null, "--dir help is a folder, not the help command");
        Assert(CommandLine.FindCommand(["--key", "login"]) is null, "the key value is not the login command");
        Assert(CommandLine.FindCommand(["--dir"]) is null, "a dangling option opens the chat");
        Assert(CommandLine.FindCommand([]) is null, "no arguments open the chat");
        return Task.CompletedTask;
    }

    private static Task FirstPositionalDecidesAsync()
    {
        Assert(CommandLine.FindCommand(["projects", "add", "C:\\work"]) == "projects",
            "a command in the first position runs");
        Assert(CommandLine.FindCommand(["--dir", "C:\\work", "projects", "add", "x"]) == "projects",
            "options before the command are skipped");
        Assert(CommandLine.FindCommand(["login", "--url", "https://conexyai.ru"]) == "login",
            "options after the command do not hide it");
        Assert(CommandLine.FindCommand(["--url", "https://conexyai.ru", "login"]) == "login",
            "an option value before the command does not hide it");
        Assert(CommandLine.FindCommand(["help"]) == "help", "help is still a command");
        Assert(CommandLine.FindCommand(["--json", "doctor"]) == "doctor", "a flag before the command does not hide it");
        Assert(CommandLine.FindCommand(["remote", "full"]) == "remote", "subcommand arguments follow the command");

        // Первый позиционный токен решает судьбу запуска: файл перед словом «projects» — это чат с файлом.
        Assert(CommandLine.FindCommand(["notes.txt", "projects"]) is null,
            "a file in the first position keeps the chat");
        Assert(CommandLine.FindCommand(["--attach", "shot.png", "logout"]) is null,
            "an attachment list is not a command, even if a file is called logout");
        return Task.CompletedTask;
    }

    private static Task FlagsKeepChatAsync()
    {
        Assert(CommandLine.FindCommand(["--visual", "--dir", "C:\\work"]) is null, "--visual opens the chat window");
        Assert(CommandLine.FindCommand(["--visual", "--console"]) is null, "window flags open the chat");
        Assert(CommandLine.FindCommand(["--console"]) is null, "--console opens the chat console");
        Assert(CommandLine.FindCommand(["-p", "fix the tests"]) is null, "the headless prompt belongs to -p");
        return Task.CompletedTask;
    }

    private static Task ArgsAfterCommandAsync()
    {
        var args = new[] { "--dir", "C:\\work", "capturetest", "Окно", "shot.png" };
        var rest = CommandLine.ArgsAfter(args, "capturetest");
        Assert(rest.Length == 2 && rest[0] == "Окно" && rest[1] == "shot.png",
            "positional arguments are taken after the command token, not after args[1]");
        Assert(CommandLine.ArgsAfter(["--dir", "C:\\work"], "capturetest").Length == 0,
            "a missing command has no arguments");
        return Task.CompletedTask;
    }

    private static Task BypassAsync()
    {
        // Главный регресс: конструктор WebProxy не должен бросать ArgumentException на "*.local".
        var fromUrl = NetProxy.FromUrl("socks5://user:pass@127.0.0.1:1080");
        Assert(fromUrl is WebProxy, "a valid socks5 proxy URL creates a WebProxy");

        var proxy = (WebProxy)fromUrl!;
        Assert(proxy.BypassList.Length > 0, "local addresses must bypass the proxy");
        foreach (var pattern in proxy.BypassList)
            _ = new Regex(pattern); // невалидный шаблон бросил бы ArgumentException здесь и в самом WebProxy

        Assert(proxy.IsBypassed(new Uri("http://localhost:5000/")), "localhost goes direct");
        Assert(proxy.IsBypassed(new Uri("https://127.0.0.1:8443/")), "loopback IP goes direct");
        Assert(proxy.IsBypassed(new Uri("http://[::1]:5000/")), "IPv6 loopback goes direct");
        Assert(proxy.IsBypassed(new Uri("http://intranet.local:5000/")), "*.local goes direct");
        Assert(!proxy.IsBypassed(new Uri("https://conexyai.ru/")), "the public server still uses the proxy");
        return Task.CompletedTask;
    }

    private static Task BadConfigAsync()
    {
        Assert(NetProxy.FromUrl(null) is null, "no configured proxy is the direct path");
        Assert(NetProxy.FromUrl("off") is null, "off is the direct path");
        Assert(NetProxy.FromUrl("ftp://proxy:21") is null, "unsupported schemes fall back to direct");
        Assert(NetProxy.FromUrl("not a proxy url") is null, "a malformed URL falls back to direct");
        Assert(NetProxy.IsValid("http://proxy.example:3128"), "http proxies stay valid");
        Assert(!NetProxy.IsValid("ftp://proxy:21"), "an unsupported scheme is reported invalid, not thrown");
        Assert(NetProxy.Describe("http://user:pass@proxy.example:3128") == "http://proxy.example:3128",
            "credentials never reach logs or messages");
        Assert(NetProxy.Describe(null) == "напрямую", "the direct path is described for messages");
        return Task.CompletedTask;
    }
}
