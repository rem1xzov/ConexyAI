namespace ConexyAI.Desktop;

/// <summary>
/// ARG_DISPATCH: разбор аргументов командной строки клиента.
/// Раньше подкомандой считался первый токен, не начинающийся с "--". Из-за этого `conexy --dir logout`
/// выполнял logout (и удалял сохранённый ключ!), `conexy --dir projects` печатал проекты, а папка с
/// именем login/doctor/... вообще не могла открыться в чате. Теперь сначала разбираются опции:
/// значение опции (--dir &lt;папка&gt;) командой быть не может, а подкомандой становится только первый
/// позиционный токен, совпадающий с известной командой. Любой другой первый позиционный токен
/// (файл, папка) — это обычный запуск чата.
/// </summary>
internal static class CommandLine
{
    /// <summary>Имена подкоманд, которые понимает <c>Program.cs</c>; список должен совпадать с case-ветками.</summary>
    internal static readonly HashSet<string> Commands = new(StringComparer.Ordinal)
    {
        "help", "login", "logout", "selftest", "doctor", "proxy", "hooks", "updatesign", "updateverify",
        "daemon", "projects", "remote", "update", "mcp",
        // Служебные команды разработчика (в справке не перечислены, но должны так же находиться).
        "updatetest", "helptest", "cliptest", "mdtest", "mailtest", "capturetest", "mcptest",
        "downloadtest", "timertest", "teamtest", "tuidemo",
    };

    /// <summary>
    /// Опции, у которых следующий токен — значение. Без этого списка `--dir logout` «съедал» бы logout
    /// как команду (а `--key` мог бы принять за команду сам ключ).
    /// </summary>
    private static readonly HashSet<string> OptionsWithValue = new(StringComparer.Ordinal)
    {
        "--dir", "--url", "--key", "--proxy", "--name", "--effort", "--connect",
        "--output-format", "--permission-mode", "--max-turns", "--agent", "--model", "--chat", "--timeout",
        "--url-base", "--header", "--env",
    };

    /// <summary>
    /// Опции со списком значений: `--attach file1 file2 ...` — ChatAsync читает после неё все токены до
    /// следующей опции. Поэтому «файл login» не должен превратиться в команду logout/login.
    /// </summary>
    private static readonly HashSet<string> OptionsWithValueList = new(StringComparer.Ordinal)
    {
        "--attach",
    };

    private static bool IsOption(string token) => token.Length > 1 && token[0] == '-';

    /// <summary>
    /// Индекс первого позиционного токена (все значения опций пропущены) или -1, если позиционных нет.
    /// Один проход — чтобы поиск подкоманды и её аргументов не расходились в трактовке опций.
    /// </summary>
    private static int PositionalIndex(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (IsOption(token))
            {
                if (OptionsWithValueList.Contains(token))
                {
                    while (i + 1 < args.Length && !IsOption(args[i + 1]))
                        i++; // список вложений: --attach a.png b.png
                }
                else if (OptionsWithValue.Contains(token) && i + 1 < args.Length && !IsOption(args[i + 1]))
                {
                    i++; // значение опции: --dir logout — это папка logout, а не команда logout
                }

                continue;
            }

            return i;
        }

        return -1;
    }

    /// <summary>
    /// Подкоманда для запуска или null, если запускать нужно чат. Значение опции подкомандой не
    /// считается; первый позиционный токен, которого нет среди известных команд, тоже даёт чат — даже
    /// если дальше случайно стоит слово, похожее на команду (это уже аргумент запуска, а не команда).
    /// </summary>
    internal static string? FindCommand(string[] args)
    {
        var index = PositionalIndex(args);
        return index >= 0 && Commands.Contains(args[index]) ? args[index] : null;
    }

    /// <summary>
    /// Токены после подкоманды. Служебные команды берут позиционные аргументы от неё, а не от args[1]:
    /// перед подкомандой могут стоять опции (`conexy --dir x capturetest ...`), и args[1] был бы
    /// значением опции, а не аргументом команды.
    /// </summary>
    internal static string[] ArgsAfter(string[] args, string command)
    {
        var index = PositionalIndex(args);
        if (index < 0 || !args[index].Equals(command, StringComparison.Ordinal))
            return [];
        return args[(index + 1)..];
    }
}
