using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.Hub;
using ConexyAI.Model;
using ConexyAI.Repository;
using ConexyAI.Service.Device;
using ConexyAI.Service.Office;
using ConexyAI.Service.Prompts;
using ConexyAI.Service.Web;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace ConexyAI.Service;

public partial class ConexyAgentRunner
{
    private async Task<ConexyToolResult> DispatchGithubApiAsync(LlmToolCall toolCall, JsonElement root, CancellationToken ct)
    {
        var operation = GetString(root, "operation");
        var token = ResolveGitHubToken();

        if (string.IsNullOrWhiteSpace(token))
        {
            // LOCAL_GIT: на ПК с git токен нужен только для API; git-операции уже доступны локальным git,
            // и просить PAT «вообще для GitHub» нельзя.
            var localGit = DeviceHasGit()
                ? " На этом ПК установлен git: операции clone/fetch/pull/push/ветки/коммит уже выполняются " +
                  "локальным git через `bash: git ...` БЕЗ токена — не проси PAT ради них."
                : string.Empty;
            return new ConexyToolResult(
                toolCall.Id,
                "GitHub token is not configured. Stop and tell the user: open Settings → GitHub in the app, " +
                "paste a Personal Access Token (classic with the 'repo' and 'workflow' scopes, or fine-grained with " +
                "Contents, Issues, Pull requests and Actions) and repeat the request." +
                localGit,
                true);
        }

        var context = new GitHubApiContext(
            _job.ChatId,
            token,
            Optional(root, "repo"),
            Optional(root, "repo_folder") ?? Optional(root, "target_folder"));

        var state = GetString(root, "state", "open");
        var limit = GetInt(root, "limit", 0);
        var number = GetInt(root, "number", 0);

        GitOperationResult res;
        switch (operation)
        {
            case "list_branches":
                res = await _githubService.ListBranchesAsync(context, ct);
                break;
            case "list_commits":
                res = await _githubService.ListCommitsAsync(context, Optional(root, "branch"), limit, ct);
                break;
            case "list_issues":
                res = await _githubService.ListIssuesAsync(context, state, limit, ct);
                break;
            case "create_issue":
                res = await _githubService.CreateIssueAsync(context, GetString(root, "title"), Optional(root, "body"), ct);
                break;
            case "comment_issue":
                res = await _githubService.CommentIssueAsync(context, number, GetString(root, "body"), ct);
                break;
            case "close_issue":
                res = await _githubService.CloseIssueAsync(context, number, ct);
                break;
            case "list_pull_requests":
                res = await _githubService.ListPullRequestsAsync(context, state, limit, ct);
                break;
            case "get_pull_request":
                res = await _githubService.GetPullRequestAsync(context, number, ct);
                break;
            case "get_pull_request_files":
                res = await _githubService.GetPullRequestFilesAsync(context, number, limit, ct);
                break;
            case "get_pull_request_comments":
                res = await _githubService.GetPullRequestCommentsAsync(context, number, limit, ct);
                break;
            case "get_issue":
                res = await _githubService.GetIssueAsync(context, number, ct);
                break;
            case "get_commit_status":
                res = await _githubService.GetCommitStatusAsync(context, GetString(root, "ref").Length > 0 ? GetString(root, "ref") : GetString(root, "branch"), ct);
                break;
            case "comment_pull_request":
                res = await _githubService.CommentPullRequestAsync(context, number, GetString(root, "body"), ct);
                break;
            case "review_pull_request":
                res = await _githubService.ReviewPullRequestAsync(context, number, GetString(root, "event"), Optional(root, "body"), ct);
                break;
            case "merge_pull_request":
                res = await _githubService.MergePullRequestAsync(context, number, GetString(root, "method", "merge"), ct);
                break;
            case "close_pull_request":
                res = await _githubService.ClosePullRequestAsync(context, number, ct);
                break;
            case "list_workflows":
                res = await _githubService.ListWorkflowsAsync(context, ct);
                break;
            case "run_workflow":
                res = await _githubService.RunWorkflowAsync(context, GetString(root, "workflow"), Optional(root, "ref"), ct);
                break;
            default:
                return new ConexyToolResult(toolCall.Id, $"Unknown github_api operation '{operation}'.", true);
        }

        await LogAsync(_job.TaskId, $"[GitHub API] {operation}", ct);
        var message = res.Success ? res.Message! : res.Error!;
        if (!string.IsNullOrWhiteSpace(res.PullRequestUrl))
            message += $"\n{res.PullRequestUrl}";
        return new ConexyToolResult(toolCall.Id, message, !res.Success);
    }

    private async Task<ConexyToolResult> DispatchGithubActionAsync(LlmToolCall toolCall, JsonElement root, CancellationToken ct)
    {
        var operation = GetString(root, "operation");
        var token = ResolveGitHubToken();

        if (string.IsNullOrWhiteSpace(token))
            return new ConexyToolResult(
                toolCall.Id,
                "GitHub token is not configured. Do not keep probing for it (there are no credentials in the " +
                "sandbox). Stop the GitHub part and tell the user: open Settings → GitHub in the app, paste " +
                "your Personal Access Token (classic with the 'repo' scope, or fine-grained with Contents " +
                "and Pull requests) and repeat the request — then clones, commits and pull requests will go " +
                "under your account. Without a token only public repositories can be read.",
                true);

        switch (operation)
        {
            case "clone_repo":
            {
                var repoUrl = GetString(root, "repo_url");
                if (string.IsNullOrWhiteSpace(repoUrl))
                    return new ConexyToolResult(toolCall.Id, "clone_repo requires 'repo_url'.", true);

                var targetFolder = Optional(root, "target_folder");
                var branch = Optional(root, "branch");
                var res = await _workspaceService.GitCloneAsync(_job.ChatId, repoUrl, token, targetFolder, branch, ct);
                await LogAsync(_job.TaskId, $"[Git Clone] {repoUrl}", ct);
                return new ConexyToolResult(toolCall.Id, res.Success ? res.Message! : res.Error!, !res.Success);
            }

            case "create_branch":
            {
                var branchName = GetBranchArg(root);
                if (string.IsNullOrWhiteSpace(branchName))
                    return new ConexyToolResult(toolCall.Id, "create_branch requires a branch name ('branch_name' or 'branch').", true);

                var branchRepoFolder = Optional(root, "repo_folder");
                var res = await _workspaceService.GitCreateBranchAsync(_job.ChatId, branchName, branchRepoFolder, ct);
                await LogAsync(_job.TaskId, $"[Git Branch] {branchName}", ct);
                return new ConexyToolResult(toolCall.Id, res.Success ? res.Message! : res.Error!, !res.Success);
            }

            case "switch_branch":
            {
                var branchName = GetBranchArg(root);
                if (string.IsNullOrWhiteSpace(branchName))
                    return new ConexyToolResult(toolCall.Id, "switch_branch requires a branch name ('branch_name' or 'branch').", true);

                var switchRepoFolder = Optional(root, "repo_folder");
                var res = await _workspaceService.GitSwitchBranchAsync(_job.ChatId, branchName, switchRepoFolder, ct);
                await LogAsync(_job.TaskId, $"[Git Switch] {branchName}", ct);
                return new ConexyToolResult(toolCall.Id, res.Success ? res.Message! : res.Error!, !res.Success);
            }

            case "fetch":
            {
                var res = await _workspaceService.GitFetchAsync(_job.ChatId, token, Optional(root, "repo_folder"), ct);
                await LogAsync(_job.TaskId, "[Git Fetch]", ct);
                return new ConexyToolResult(toolCall.Id, res.Success ? res.Message! : res.Error!, !res.Success);
            }

            case "pull":
            {
                var res = await _workspaceService.GitPullAsync(_job.ChatId, token, Optional(root, "repo_folder"), ct);
                await LogAsync(_job.TaskId, "[Git Pull]", ct);
                return new ConexyToolResult(toolCall.Id, res.Success ? res.Message! : res.Error!, !res.Success);
            }

            case "merge_branch":
            {
                var branchName = GetBranchArg(root);
                if (string.IsNullOrWhiteSpace(branchName))
                    return new ConexyToolResult(toolCall.Id, "merge_branch requires a branch name ('branch_name' or 'branch').", true);

                var res = await _workspaceService.GitMergeBranchAsync(_job.ChatId, branchName, Optional(root, "repo_folder"), ct);
                await LogAsync(_job.TaskId, $"[Git Merge] {branchName}", ct);
                return new ConexyToolResult(toolCall.Id, res.Success ? res.Message! : res.Error!, !res.Success);
            }

            case "commit_and_push":
            {
                var commitMessage = GetString(root, "commit_message");
                var branch = GetBranchArg(root);
                if (string.IsNullOrWhiteSpace(commitMessage) || string.IsNullOrWhiteSpace(branch))
                    return new ConexyToolResult(toolCall.Id, "commit_and_push requires 'commit_message' and a branch name ('branch' or 'branch_name').", true);

                var repo = Optional(root, "repo") ?? Optional(root, "repo_url");
                var changedFiles = GetStringArray(root, "changed_files");
                var commitRepoFolder = Optional(root, "repo_folder");

                // GITHUB_PAT_PER_USER: коммит подписываем аккаунтом пользователя, чей токен пушит.
                var identity = await _githubService.GetIdentityAsync(token, ct);
                var authorName = identity?.Login;
                var authorEmail = identity is null
                    ? null
                    : $"{identity.Id}+{identity.Login}@users.noreply.github.com";

                var res = await _workspaceService.GitCommitPushAsync(
                    _job.ChatId, commitMessage, branch, token,
                    repoUrl: repo, changedFiles: changedFiles,
                    authorName: authorName, authorEmail: authorEmail, repoFolder: commitRepoFolder, ct: ct);
                await LogAsync(_job.TaskId, $"[Git Commit & Push] branch={branch}", ct);
                return new ConexyToolResult(toolCall.Id, res.Success ? res.Message! : res.Error!, !res.Success);
            }

            case "delete_branch":
            {
                var branchName = GetBranchArg(root);
                if (string.IsNullOrWhiteSpace(branchName))
                    return new ConexyToolResult(toolCall.Id, "delete_branch requires a branch name ('branch_name' or 'branch').", true);

                var deleteRepoFolder = Optional(root, "repo_folder");
                var deleteRemote = OptionalBool(root, "delete_remote") ?? true;

                var res = await _workspaceService.GitDeleteBranchAsync(_job.ChatId, branchName, deleteRepoFolder, deleteRemote, token, ct);
                await LogAsync(_job.TaskId, $"[Git Delete Branch] {branchName} (remote={deleteRemote})", ct);
                return new ConexyToolResult(toolCall.Id, res.Success ? res.Message! : res.Error!, !res.Success);
            }

            case "create_pull_request":
            {
                var title = GetString(root, "title");
                if (string.IsNullOrWhiteSpace(title))
                    return new ConexyToolResult(toolCall.Id, "create_pull_request requires 'title'.", true);

                var body = Optional(root, "body");
                var headBranch = Optional(root, "head_branch") ?? Optional(root, "branch");
                var baseBranch = GetString(root, "base_branch", "main");
                var repo = Optional(root, "repo") ?? Optional(root, "repo_url");
                var prRepoFolder = Optional(root, "repo_folder");

                if (string.IsNullOrWhiteSpace(headBranch))
                    return new ConexyToolResult(toolCall.Id, "create_pull_request requires 'head_branch'.", true);

                var res = await _githubService.CreatePullRequestAsync(_job.ChatId, token, title, body, headBranch, baseBranch, repo, prRepoFolder, ct);
                await LogAsync(_job.TaskId, $"[Git PR] {headBranch} -> {baseBranch}", ct);

                var message = res.Success ? res.Message! : res.Error!;
                if (!string.IsNullOrWhiteSpace(res.PullRequestUrl))
                    message += $" URL: {res.PullRequestUrl}";

                return new ConexyToolResult(toolCall.Id, message, !res.Success);
            }

            default:
                return new ConexyToolResult(toolCall.Id, $"Unknown github_action operation '{operation}'.", true);
        }
    }
}
