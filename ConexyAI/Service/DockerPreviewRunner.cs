using System.Diagnostics;
using System.Text;

namespace ConexyAI.Service;

/// <summary>Only the labelled preview subsystem uses these operations; background jobs and generic
/// sandboxes never get the marker and are never candidates for preview cleanup.</summary>
public interface IDockerPreviewRunner
{
    Task<(bool Ok, string Output)> StartPreviewAsync(
        string command, string workspaceHostPath, string? stateHostPath, string containerName,
        string network, string scope, CancellationToken ct);
    Task<string> TailLogsAsync(string containerName, int lines, CancellationToken ct);
    Task<bool> IsRunningAsync(string containerName, CancellationToken ct);
    Task<IReadOnlyList<string>> ListOwnedPreviewsAsync(string scope, CancellationToken ct);
    Task<bool> RemoveOwnedPreviewAsync(string scope, string containerName, CancellationToken ct);
}

public partial class DockerSandboxRunner
{
    private const string PreviewKindLabel = "io.conexyai.preview";
    private const string PreviewScopeLabel = "io.conexyai.preview.scope";
    private const string PreviewNamePrefix = "conexy-svc-";
    private const int ListOutputLimit = 1024 * 1024;

    private sealed record DockerPreview(string Id, string Name);

    internal static bool IsPreviewScope(string value) => IsLowerHex(value, 32);
    private static bool IsPreviewName(string value) =>
        value.StartsWith(PreviewNamePrefix, StringComparison.Ordinal) && IsLowerHex(value[PreviewNamePrefix.Length..], 32);
    private static bool IsLowerHex(string value, int length) =>
        value.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public async Task<(bool Ok, string Output)> StartPreviewAsync(
        string command, string workspaceHostPath, string? stateHostPath, string containerName,
        string network, string scope, CancellationToken ct)
    {
        if (!IsPreviewName(containerName) || !IsPreviewScope(scope))
            throw new ArgumentException("Invalid preview container identity or scope.");
        var psi = BuildDockerRunStartInfo(command, workspaceHostPath, containerName, stateHostPath, network, scope);
        var result = await RunDockerCommandAsync(psi, TimeSpan.FromSeconds(30), ct, 64 * 1024);
        return (result.ExitCode == 0 && !result.TimedOut, result.Output.Trim());
    }

    public async Task<IReadOnlyList<string>> ListOwnedPreviewsAsync(string scope, CancellationToken ct) =>
        (await FindOwnedPreviewsAsync(scope, name: null, ct)).Select(x => x.Name).ToArray();

    public async Task<bool> RemoveOwnedPreviewAsync(string scope, string containerName, CancellationToken ct)
    {
        if (!IsPreviewName(containerName))
            throw new ArgumentException("Invalid preview container identity.", nameof(containerName));

        var matched = await FindOwnedPreviewsAsync(scope, containerName, ct);
        if (matched.Count == 0) return true;
        if (matched.Count != 1) return false;

        // Never remove by name or by prefix: Docker may reuse a name after listing. The complete
        // immutable ID below came from an exact name match scoped by both ownership labels.
        var psi = PreviewDockerCommand("rm", "--force", matched[0].Id);
        var result = await RunDockerCommandAsync(psi, TimeSpan.FromSeconds(10), ct, 4096);
        if (result.ExitCode == 0 && !result.TimedOut) return true;

        // Docker can return an error if the same service already exited/was removed.
        return (await FindOwnedPreviewsAsync(scope, containerName, ct)).Count == 0;
    }

    private static async Task<List<DockerPreview>> FindOwnedPreviewsAsync(string scope, string? name, CancellationToken ct)
    {
        if (!IsPreviewScope(scope))
            throw new ArgumentException("Invalid preview ownership scope.", nameof(scope));
        var psi = PreviewDockerCommand("ps", "--all", "--no-trunc",
            "--filter", $"label={PreviewKindLabel}=true",
            "--filter", $"label={PreviewScopeLabel}={scope}",
            "--format", "{{.ID}} {{.Names}}");
        if (name is not null)
        {
            psi.ArgumentList.Add("--filter");
            psi.ArgumentList.Add($"name={name}");
        }
        var result = await RunDockerCommandAsync(psi, TimeSpan.FromSeconds(8), ct, ListOutputLimit);
        if (result.ExitCode != 0 || result.TimedOut)
            throw new IOException("Unable to list owned preview containers in Docker.");

        var output = result.Output;
        if (output.Length >= ListOutputLimit)
        {
            if (name is not null) throw new IOException("Unexpectedly large Docker preview lookup result.");
            // For a full sweep process only complete entries within the cap. A later pass picks
            // up remaining owned containers after this batch has been removed.
            var lastNewline = output.LastIndexOf('\n', ListOutputLimit - 1);
            output = lastNewline >= 0 ? output[..lastNewline] : "";
        }

        var matches = new List<DockerPreview>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (fields.Length != 2 || !IsLowerHex(fields[0], 64) || !IsPreviewName(fields[1]))
                continue;
            if (name is null || string.Equals(name, fields[1], StringComparison.Ordinal))
                matches.Add(new DockerPreview(fields[0], fields[1]));
        }
        return matches;
    }

    private static ProcessStartInfo PreviewDockerCommand(params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "docker",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        return psi;
    }
}
