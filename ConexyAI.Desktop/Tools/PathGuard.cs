namespace ConexyAI.Desktop.Tools;

/// <summary>Ошибка инструмента: текст уходит модели как есть.</summary>
public sealed class ToolException(string message) : Exception(message);

/// <summary>
/// Граница рабочей папки. Любой путь от модели разрешается только внутри корня: «..», абсолютные
/// пути наружу и символические ссылки/junction, ведущие за пределы папки, отклоняются.
/// Сервер не считается доверенным — эту проверку клиент делает сам.
/// </summary>
public sealed class PathGuard
{
    private static readonly StringComparison Cmp =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public string Root { get; }

    /// <summary>Снимок файла перед записью (для /rewind). Вызывается для каждого пути записи.</summary>
    public Action<string>? BeforeWrite { get; set; }

    public PathGuard(string root)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        // WORKSPACE_GUARD: даже если корень пришёл из старого projects.json или cwd процесса — системная
        // папка не становится рабочей. Иначе «осмотр» даёт дамп system32, а модель считает это работой.
        UnsafeReason = Workspace.WhyUnsafe(Root)
                       // SECRET_PATHS: папка с ключами (~/.ssh, настройки ConexyAI, профиль браузера) не становится рабочей.
                       ?? (CommandPolicy.SecretPathReason(Root + Path.DirectorySeparatorChar) is not null
                           ? "это папка с ключами/учётными данными"
                           : null);
    }

    /// <summary>Почему корень не годится как рабочая папка (null — годится).</summary>
    public string? UnsafeReason { get; }

    /// <summary>Разрешает путь для чтения.</summary>
    public string Resolve(string? path)
    {
        if (UnsafeReason is not null)
            throw new ToolException(
                $"Рабочая папка '{Root}' не используется: {UnsafeReason}. " +
                "Выберите проект командой /cd или добавьте его: conexy projects add <папка>.");

        if (string.IsNullOrWhiteSpace(path))
            throw new ToolException("Путь не указан.");

        var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(Root, path));
        if (!IsInside(full))
            throw new ToolException($"Путь '{path}' вне рабочей папки ({Root}). Доступ запрещён.");

        RejectEscapingLinks(full);
        // SECRET_PATHS: политика применяется к конечному файлу, а не только к корню проекта.
        if (CommandPolicy.SecretPathReason(full) is { } secret)
            throw new ToolException(secret);
        return full;
    }

    /// <summary>Разрешает путь для записи: дополнительно запрещает трогать служебную папку .git.</summary>
    public string ResolveForWrite(string? path) => ResolveForWrite(path, snapshot: true);

    internal string ResolveForWrite(string? path, bool snapshot)
    {
        if (UnsafeReason is not null)
            throw new ToolException(
                $"Рабочая папка '{Root}' не используется: {UnsafeReason}. " +
                "Выберите проект командой /cd или добавьте его: conexy projects add <папка>.");
        var full = Resolve(path);
        var relative = Path.GetRelativePath(Root, full);
        if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => part.Equals(".git", Cmp)))
            throw new ToolException("Запись внутрь .git запрещена.");

        if (snapshot)
            BeforeWrite?.Invoke(full);
        return full;
    }

    // DOWNLOAD_TARGET: добавлено 2026-12-07 — агенту нельзя было скачать файл за пределы проекта: путь
    // резался тем же ResolveForWrite, что и правки кода. Для скачивания (модели, архивы, установщики)
    // абсолютный путь на ПК разрешён, кроме мест с ключами/учётными данными; подтверждение пользователя —
    // единственный гейт снаружи, снимок /rewind для чужих файлов не делается (они не часть проекта).
    /// <summary>
    /// Путь для <c>download_file</c>. Пусто — папка «Загрузки» (как раньше); относительный — обычная запись
    /// в проект (<see cref="ResolveForWrite"/>: внутри рабочей папки, .git защищён); абсолютный — в любом
    /// месте ПК, кроме секретных путей, которые запрещает <see cref="CommandPolicy.SecretPathReason"/>.
    /// Возвращает каталог для пустого пути и полный путь к файлу в остальных случаях.
    /// </summary>
    public string ResolveDownloadTarget(string? path)
    {
        var raw = path?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(raw))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

        var expanded = Environment.ExpandEnvironmentVariables(raw);
        if (expanded.StartsWith('~'))
            expanded = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                expanded[1..].TrimStart('\\', '/'));

        if (!Path.IsPathRooted(expanded))
            return ResolveForWrite(expanded);

        var full = Path.GetFullPath(expanded);
        // Внутри проекта — это обычная запись: снимок /rewind и запрет .git остаются.
        if (IsInside(full))
            return ResolveForWrite(full);
        // SECRET_PATHS: политика клиента запрещает класть что-либо в места с ключами и учётными данными.
        if (CommandPolicy.SecretPathReason(full) is { } secret)
            throw new ToolException(secret);
        return full;
    }

    public string Relative(string fullPath) =>
        Path.GetRelativePath(Root, fullPath).Replace('\\', '/');

    /// <summary>Полный путь из произвольного (относительного/абсолютного, с ~ и переменными окружения) — без проверки границ.</summary>
    public string ResolveAbsolute(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ToolException("Путь не указан.");
        var expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        if (expanded.StartsWith('~'))
            expanded = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), expanded[1..].TrimStart('\\', '/'));
        return Path.GetFullPath(Path.IsPathRooted(expanded) ? expanded : Path.Combine(Root, expanded));
    }

    /// <summary>Путь находится внутри рабочей папки.</summary>
    public bool IsInsideRoot(string full) => IsInside(Path.GetFullPath(full));

    /// <summary>Запрещает запись в места с ключами/учётными данными (для записи вне проекта).</summary>
    public void RejectSecretWrite(string full)
    {
        if (CommandPolicy.SecretPathReason(full) is { } secret)
            throw new ToolException(secret);
    }

    private bool IsInside(string full) =>
        full.Equals(Root, Cmp) || full.StartsWith(Root + Path.DirectorySeparatorChar, Cmp);

    private void RejectEscapingLinks(string full)
    {
        var current = Root;
        var relative = Path.GetRelativePath(Root, full);
        if (relative == ".")
            return;

        foreach (var part in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (!info.Exists)
                return; // дальше ничего нет — ссылок тоже

            if (info.LinkTarget is null)
                continue;

            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is null || !IsInside(Path.GetFullPath(target.FullName)))
                throw new ToolException($"'{Relative(current)}' — ссылка за пределы рабочей папки. Доступ запрещён.");
        }
    }
}
