using System.Runtime.CompilerServices;
using ConexyAI.Service;
using ConexyAI.Service.Device;
using ConexyAI.Service.Prompts;
using ConexyAI.Shared.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

// LOCAL_GIT: добавлено 2026-12-11 — на десктопе GitHub-операции, которые умеет git, выполняются
// локальным git на ПК (с доступами пользователя), без Personal Access Token. Клиент проверяет
// `git --version` и сообщает серверу; на вебе/телефоне без ПК всё остаётся через токен.
// Тесты фиксируют: промпт ведёт в локальный git, без git — в установку, и классификатор git-команд
// для TOOL_INTEGRITY не путает `git status` с реальной операцией.
internal static class LocalGitTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("local git: desktop prompt runs GitHub through the PC's own git", PromptWithGitAsync);
        TestRegistry.Add("local git: without git the prompt asks to install it first", PromptWithoutGitAsync);
        TestRegistry.Add("local git: an unknown capability keeps the old wording", PromptUnknownAsync);
        TestRegistry.Add("local git: git commands are recognised for tool integrity", ClassifierAsync);
        TestRegistry.Add("local git: the device reports whether git is installed", DeviceRegistrationAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static Task PromptWithGitAsync()
    {
        var text = PromptFragments.DesktopEnvironment("Windows", "C:\\work", "PC", hasGit: true, gitVersion: "2.45.1");
        Assert(text.Contains("### Git и GitHub без токена", StringComparison.Ordinal),
            "the prompt must have a dedicated local-git block");
        Assert(text.Contains("2.45.1", StringComparison.Ordinal),
            "the prompt must name the detected git version");
        Assert(text.Contains("Personal Access Token для них НЕ нужен", StringComparison.Ordinal),
            "git operations must not require a token");
        Assert(text.Contains("bash: git ...", StringComparison.Ordinal),
            "the model must be told how to run git locally");
        Assert(text.Contains("Токен нужен только для API GitHub", StringComparison.Ordinal),
            "the token must be scoped to the GitHub API");
        Assert(text.Contains("не относятся", StringComparison.Ordinal),
            "the charter lines about the sandbox must be explicitly overridden");
        Assert(!text.Contains("Git на ПК не найден", StringComparison.Ordinal),
            "the install block must be absent when git exists");
        return Task.CompletedTask;
    }

    private static Task PromptWithoutGitAsync()
    {
        var text = PromptFragments.DesktopEnvironment("Windows", "C:\\work", "PC", hasGit: false);
        Assert(text.Contains("### Git на ПК не найден", StringComparison.Ordinal),
            "the prompt must announce the missing git");
        Assert(text.Contains("`Git.Git`", StringComparison.Ordinal),
            "the model must know the winget id to install git");
        Assert(text.Contains("install_software", StringComparison.Ordinal),
            "the model must be told to install git itself");
        Assert(text.Contains("github_api", StringComparison.Ordinal),
            "the token path must stay available for the API");
        Assert(!text.Contains("### Git и GitHub без токена", StringComparison.Ordinal),
            "the tokenless block must not appear when git is missing");
        return Task.CompletedTask;
    }

    private static Task PromptUnknownAsync()
    {
        var text = PromptFragments.DesktopEnvironment("Windows", "C:\\work", "PC");
        Assert(text.Contains("у пользователя уже настроены его доступы", StringComparison.Ordinal),
            "a client that did not report the capability keeps the previous wording");
        Assert(!text.Contains("### Git на ПК не найден", StringComparison.Ordinal),
            "no install demand without a capability check");
        Assert(!text.Contains("### Git и GitHub без токена", StringComparison.Ordinal),
            "no tokenless promise without a capability check");
        return Task.CompletedTask;
    }

    private static Task ClassifierAsync()
    {
        foreach (var command in new[]
                 {
                     "git push origin main",
                     "git -C repo pull",
                     "git.exe fetch --all",
                     "cd repo && git clone https://github.com/owner/repo.git",
                     "sudo git merge origin/main",
                     "git commit -m \"x\"",
                     "git switch -c feature",
                     "gh pr create --fill",
                 })
        {
            Assert(AgentToolRedirect.IsGitOperation(command), $"'{command}' must count as a git operation");
        }

        foreach (var command in new[]
                 {
                     "git status",
                     "git log --oneline -5",
                     "git diff --stat",
                     "git remote -v",
                     "npm test",
                     "echo git push",
                     "bash -lc \"echo hi\"",
                     "",
                 })
        {
            Assert(!AgentToolRedirect.IsGitOperation(command), $"'{command}' must not count as a git operation");
        }

        Assert(!AgentToolRedirect.IsGitOperation(null), "a missing command is not a git operation");
        return Task.CompletedTask;
    }

    private static Task DeviceRegistrationAsync()
    {
        var bridge = new DeviceToolBridge(new RecordingHubContext(), NullLogger<DeviceToolBridge>.Instance);
        var userId = Guid.NewGuid();

        bridge.Register(userId, "conn-1", "PC", "Windows 11", "C:\\work");
        var before = bridge.GetInfo(userId);
        Assert(before is not null && before.HasGit is null,
            "an old client that never reported git keeps the unknown capability (previous prompt)");

        Assert(bridge.SetGit(userId, "conn-1", true, "2.45.1"), "the git capability must be accepted for a known connection");
        var after = bridge.GetInfo(userId);
        Assert(after is not null && after.HasGit == true, "GetInfo must expose the git capability for the prompt");
        Assert(after!.GitVersion == "2.45.1", $"the git version must be kept, got '{after.GitVersion}'");

        Assert(bridge.SetGit(userId, "conn-unknown", true, "2.45.1") == false,
            "an unknown connection must not change the device state");

        Assert(HubMethods.RegisterDeviceGit == "RegisterDeviceGit",
            "the hub method for the git capability must be part of the generated protocol");
        return Task.CompletedTask;
    }
}
