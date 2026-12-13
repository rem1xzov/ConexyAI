namespace ConexyAI.Desktop.Tools;

// APP_CONSENT: добавлено 2026-12-13 (идея DeepSeek Harness, dsh-cua ApplicationAccess). Согласие на
// запуск приложения запоминается на сессию по идентичности приложения (полный путь к exe или имя
// программы), поэтому повторный запуск того же приложения не спрашивает подтверждение снова.
// «Всегда разрешать» (persistent) здесь нет — это отдельная настройка доверия, чтобы одна случайная
// галочка не дала приложению постоянный доступ без пересмотра.
public sealed class AppConsentStore
{
    private readonly HashSet<string> _session = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Стабильный ключ приложения: полный путь к exe или «name:…» для имени программы.</summary>
    public static string Identity(string launch)
    {
        var value = (launch ?? string.Empty).Trim().Trim('"');
        return Path.IsPathFullyQualified(value) ? Path.GetFullPath(value) : "name:" + value.ToLowerInvariant();
    }

    public bool IsConsented(string launch) => _session.Contains(Identity(launch));

    public void Grant(string launch) => _session.Add(Identity(launch));
}
