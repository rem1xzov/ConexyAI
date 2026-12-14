using System.Runtime.CompilerServices;
using ConexyAI.Service;
using ConexyAI.Service.Prompts;

// PROMPT_FOLDER: добавлено 2026-12-14 — агент забывал папку/путь из задания и бросал задачу на
// половине пути. Проверяем, что явные пути вытаскиваются из просьбы и что промпт прямо требует
// держаться папки пользователя и не усложнять/не бросать работу.
internal static class PromptPathsTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("prompt paths: explicit folders and paths are extracted from the task", ExtractAsync);
        TestRegistry.Add("prompt paths: prompts keep the user folder and forbid overcomplication", PromptAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static Task ExtractAsync()
    {
        var windows = PromptPaths.Extract(@"Сохрани отчёт в D:\Projects\Site\report.md и проверь");
        Assert(windows.Contains(@"D:\Projects\Site\report.md"), "a Windows path is extracted: " + string.Join(" | ", windows));

        var quoted = PromptPaths.Extract(@"Сохрани в ""C:\Мои документы\промпт.md"" пожалуйста");
        Assert(quoted.Count == 1 && quoted[0] == @"C:\Мои документы\промпт.md",
            "a quoted path with spaces is extracted as a whole: " + string.Join(" | ", quoted));

        var unc = PromptPaths.Extract(@"файл лежит в \\server\share\folder");
        Assert(unc.Any(p => p.StartsWith(@"\\server\share", StringComparison.Ordinal)),
            "a UNC path is extracted: " + string.Join(" | ", unc));

        var home = PromptPaths.Extract("положи в ~/docs/report.md");
        Assert(home.Contains("~/docs/report.md"), "a home-relative path is extracted: " + string.Join(" | ", home));

        var posix = PromptPaths.Extract("save to /home/me/file.txt");
        Assert(posix.Contains("/home/me/file.txt"), "a POSIX path is extracted: " + string.Join(" | ", posix));

        var url = PromptPaths.Extract("открой https://example.com/home/page и скажи");
        Assert(url.Count == 0, "a URL is not a local folder: " + string.Join(" | ", url));

        var many = string.Join(" ", Enumerable.Range(1, 12).Select(i => $@"C:\Work\p{i}\file.txt"));
        Assert(PromptPaths.Extract(many).Count == 8, "at most 8 paths are pinned to keep the context small");
        return Task.CompletedTask;
    }

    private static Task PromptAsync()
    {
        var style = PromptFragments.AgentWorkStyle;
        Assert(style.Contains("Не усложняй", StringComparison.Ordinal), "the work style forbids overcomplicating the task");
        Assert(style.Contains("не бросай на половине", StringComparison.Ordinal), "the work style forbids abandoning halfway");
        Assert(style.Contains("папку или путь", StringComparison.Ordinal), "the work style tells the model to remember the user folder");

        var desktop = PromptFragments.DesktopEnvironment("Windows", @"C:\work", "PC");
        Assert(desktop.Contains("sandbox_permissions", StringComparison.Ordinal), "the desktop prompt teaches the write escalation");
        Assert(desktop.Contains("другую папку", StringComparison.Ordinal), "the desktop prompt honors a user-specified folder");

        var prompt = PromptPaths.Prompt([@"D:\Projects\Site"]);
        Assert(prompt.Contains(@"D:\Projects\Site", StringComparison.Ordinal), "the block carries the path");
        return Task.CompletedTask;
    }
}
