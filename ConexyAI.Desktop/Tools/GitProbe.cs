using System.Diagnostics;

namespace ConexyAI.Desktop.Tools;

// LOCAL_GIT: добавлено 2026-12-11 — на десктопе GitHub-операции, которые умеет git, выполняются
// локальным git с доступами ПК (credential manager/SSH), без Personal Access Token. Сервер должен
// знать, установлен ли git: без него остаётся только путь через `github_api` и токен. Проверка
// идёт при каждом подключении (демон перерегистрируется раз в минуту), без кэша: git можно
// поставить по ходу сессии через `install_software`, и следующий ход обязан это увидеть.
public static class GitProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    /// <summary>Установлен ли git; версия — как её печатает `git --version` (null, если не распознана).</summary>
    public static (bool Available, string? Version) Detect()
    {
        try
        {
            var psi = new ProcessStartInfo("git", "--version")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi);
            if (process is null)
                return (false, null);

            // Читаем асинхронно: если git зависнет, ожидание таймаута не должно блокироваться на ReadToEnd.
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit((int)Timeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return (false, null);
            }

            if (process.ExitCode != 0)
                return (false, null);

            var text = output.GetAwaiter().GetResult().Trim();
            const string prefix = "git version ";
            var version = text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? text[prefix.Length..].Trim()
                : null;
            return (true, string.IsNullOrWhiteSpace(version) ? null : version);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            // git не установлен / не запускается — это нормальное «нет», а не сбой подключения.
            return (false, null);
        }
    }
}
