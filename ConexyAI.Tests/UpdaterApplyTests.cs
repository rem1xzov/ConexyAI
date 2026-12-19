using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using ConexyAI.Desktop;

// INTERNAL_UPDATE_HANDOFF: контракт скрытой команды замены exe (--apply-update) и сам атомарный перенос файла.
// Процессы не запускаются: проверяются чистый разбор аргументов и файловые операции на временной папке.
internal static class UpdaterApplyTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("updater: mirror and binary follow the configured proxy only", () =>
        {
            var proxy = new System.Net.WebProxy("http://127.0.0.1:8888");
            foreach (var redirects in new[] { true, false })
            {
                using var direct = Updater.UpdateHandler(null, redirects);
                using var explicitProxy = Updater.UpdateHandler(proxy, redirects);
                Assert(!direct.UseProxy && direct.Proxy == null, "must not inherit a system proxy");
                Assert(explicitProxy.UseProxy && ReferenceEquals(explicitProxy.Proxy, proxy), "respect explicit proxy");
                Assert(direct.AllowAutoRedirect == redirects && explicitProxy.AllowAutoRedirect == redirects, "redirect policy");
            }
            return Task.CompletedTask;
        });
        TestRegistry.Add("updater: apply-update is a hidden flag, not a public subcommand",
            HiddenCommandAsync);
        TestRegistry.Add("updater: apply-update validates pid and absolute same-directory paths",
            ArgumentsValidatedAsync);
        TestRegistry.Add("updater: apply-update takes relaunch arguments verbatim after --relaunch",
            RelaunchArgumentsAsync);
        TestRegistry.Add("updater: the parent's argument list round-trips through the child's parser",
            ParentAndChildContractAsync);
        TestRegistry.Add("updater: the hidden child rejects a malformed command line with exit code 2",
            ChildRejectsBadArgumentsAsync);
        TestRegistry.Add("updater: the replacement is atomic, keeps the old exe as .old and consumes the staged file",
            ReplaceKeepsBackupAsync);
        TestRegistry.Add("updater: a missing staged file leaves the target untouched",
            MissingSourceLeavesTargetAsync);
        TestRegistry.Add("updater: a failed second step puts the old exe back",
            FailedReplaceRestoresTargetAsync,
            () => OperatingSystem.IsWindows() ? null : "нужна Windows-блокировка файла (FileShare.None)");
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static string TempDir() => Directory.CreateTempSubdirectory("conexy-updater-test-").FullName;

    private static Task HiddenCommandAsync()
    {
        var source = Path.Combine(Path.GetTempPath(), "conexy.exe.new");
        var target = Path.Combine(Path.GetTempPath(), "conexy.exe");
        Assert(Updater.IsApplyUpdateCommand([Updater.ApplyUpdateFlag, "42", source, target]),
            "the internal flag is recognised");
        Assert(!Updater.IsApplyUpdateCommand(["update"]), "a public command is not the hidden one");
        Assert(!Updater.IsApplyUpdateCommand([]), "no arguments is not the hidden command");
        Assert(CommandLine.FindCommand([Updater.ApplyUpdateFlag, "42", source, target]) is null,
            "the hidden flag never becomes a public subcommand");
        Assert(!CommandLine.Commands.Contains(Updater.ApplyUpdateFlag),
            "the command table (and with it --help) does not list the hidden command");
        return Task.CompletedTask;
    }

    private static Task ArgumentsValidatedAsync()
    {
        var dir = TempDir();
        try
        {
            var source = Path.Combine(dir, "conexy.exe.new");
            var target = Path.Combine(dir, "conexy.exe");

            var parsed = Updater.ParseApplyUpdateArgs([Updater.ApplyUpdateFlag, "4242", source, target], out var error);
            Assert(parsed is not null, "valid arguments are accepted: " + error);
            Assert(parsed!.ParentPid == 4242, "parent pid is parsed");
            Assert(parsed.SourcePath == Path.GetFullPath(source), "source path is absolute");
            Assert(parsed.TargetPath == Path.GetFullPath(target), "target path is absolute");
            Assert(parsed.ExpectedSha256 is null, "the hash is optional");
            Assert(parsed.RelaunchArgs.Length == 0, "no relaunch arguments by default");

            Assert(Updater.ParseApplyUpdateArgs(["apply-update", "4242", source, target], out _) is null,
                "the public name without dashes is not accepted");
            Assert(Updater.ParseApplyUpdateArgs([Updater.ApplyUpdateFlag, "4242", source], out _) is null,
                "the target path is required");
            Assert(Updater.ParseApplyUpdateArgs([Updater.ApplyUpdateFlag, "0", source, target], out _) is null,
                "pid 0 is not a running process");
            Assert(Updater.ParseApplyUpdateArgs([Updater.ApplyUpdateFlag, "-7", source, target], out _) is null,
                "a negative pid is rejected");
            Assert(Updater.ParseApplyUpdateArgs([Updater.ApplyUpdateFlag, "not-a-pid", source, target], out _) is null,
                "a non-numeric pid is rejected");
            Assert(Updater.ParseApplyUpdateArgs([Updater.ApplyUpdateFlag, "4242", "conexy.exe.new", target], out _) is null,
                "a relative source path is rejected");
            Assert(Updater.ParseApplyUpdateArgs([Updater.ApplyUpdateFlag, "4242", source, "conexy.exe"], out _) is null,
                "a relative target path is rejected");
            Assert(Updater.ParseApplyUpdateArgs([Updater.ApplyUpdateFlag, "4242", target, target], out _) is null,
                "source and target must differ");
            Assert(Updater.ParseApplyUpdateArgs([Updater.ApplyUpdateFlag, "4242", source,
                Path.Combine(dir, "other", "conexy.exe")], out _) is null,
                "the staged file must be in the target directory for an atomic rename");
            Assert(Updater.ParseApplyUpdateArgs([Updater.ApplyUpdateFlag, "4242", source, target, "--sha256", "abc"], out _) is null,
                "a short SHA-256 is rejected");
            Assert(Updater.ParseApplyUpdateArgs([Updater.ApplyUpdateFlag, "4242", source, target, "--sha256"], out _) is null,
                "a dangling --sha256 is rejected");
            Assert(Updater.ParseApplyUpdateArgs([Updater.ApplyUpdateFlag, "4242", source, target, "--force"], out _) is null,
                "unknown updater options are rejected");

            var hash = new string('A', 64);
            var withHash = Updater.ParseApplyUpdateArgs(
                [Updater.ApplyUpdateFlag, "4242", source, target, "--sha256", hash], out var hashError);
            Assert(withHash is not null, "a full SHA-256 is accepted: " + hashError);
            Assert(withHash!.ExpectedSha256 == new string('a', 64), "the hash is normalised to lower case");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
        return Task.CompletedTask;
    }

    private static Task RelaunchArgumentsAsync()
    {
        var dir = TempDir();
        try
        {
            var source = Path.Combine(dir, "conexy.exe.new");
            var target = Path.Combine(dir, "conexy.exe");
            var parsed = Updater.ParseApplyUpdateArgs(
                [Updater.ApplyUpdateFlag, "77", source, target, "--relaunch", "--visual", "--dir", @"C:\work dir"],
                out var error);
            Assert(parsed is not null, "relaunch arguments are accepted: " + error);
            Assert(parsed!.RelaunchArgs.SequenceEqual(new[] { "--visual", "--dir", @"C:\work dir" }),
                "relaunch arguments are kept verbatim, including spaces");

            var bare = Updater.ParseApplyUpdateArgs(
                [Updater.ApplyUpdateFlag, "77", source, target, "--relaunch"], out var bareError);
            Assert(bare is not null, "an empty relaunch list is allowed (updatetest): " + bareError);
            Assert(bare!.RelaunchArgs.Length == 0, "no relaunch arguments means no relaunch");

            var hash = new string('b', 64);
            var withAppOptions = Updater.ParseApplyUpdateArgs(
                [Updater.ApplyUpdateFlag, "77", source, target, "--sha256", hash, "--relaunch", "--sha256", "not-a-hash"],
                out var optionError);
            Assert(withAppOptions is not null,
                "tokens after --relaunch are app arguments, not updater options: " + optionError);
            Assert(withAppOptions!.RelaunchArgs.SequenceEqual(new[] { "--sha256", "not-a-hash" }),
                "the app's own --sha256 is not validated by the updater");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
        return Task.CompletedTask;
    }

    private static Task ParentAndChildContractAsync()
    {
        var dir = TempDir();
        try
        {
            var source = Path.Combine(dir, "conexy.exe.new");
            var target = Path.Combine(dir, "conexy.exe");
            var hash = new string('c', 64);
            var built = Updater.BuildApplyUpdateArguments(
                1234, source, target, hash, new[] { "--visual", "--no-update" });

            var parsed = Updater.ParseApplyUpdateArgs(built, out var error);
            Assert(parsed is not null, "the parent's argument list is accepted by the child's parser: " + error);
            Assert(parsed!.ParentPid == 1234, "parent pid survives the round-trip");
            Assert(parsed.SourcePath == Path.GetFullPath(source) && parsed.TargetPath == Path.GetFullPath(target),
                "source and target survive the round-trip");
            Assert(parsed.ExpectedSha256 == hash, "SHA-256 survives the round-trip");
            Assert(parsed.RelaunchArgs.SequenceEqual(new[] { "--visual", "--no-update" }),
                "relaunch arguments survive the round-trip");

            var withoutHash = Updater.ParseApplyUpdateArgs(
                Updater.BuildApplyUpdateArguments(1234, source, target, null, Array.Empty<string>()), out var bareError);
            Assert(withoutHash is not null, "the builder omits an absent hash: " + bareError);
            Assert(withoutHash!.ExpectedSha256 is null && withoutHash.RelaunchArgs.Length == 0,
                "an absent hash and an empty relaunch list stay absent");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
        return Task.CompletedTask;
    }

    private static async Task ChildRejectsBadArgumentsAsync()
    {
        // До валидации ребёнок ничего не трогает на диске и не запускает процессы — только код выхода.
        var code = await Updater.RunApplyUpdateAsync([Updater.ApplyUpdateFlag, "not-a-pid"]);
        Assert(code == Updater.ApplyExitInvalidArguments,
            "a malformed parent pid is rejected with exit code 2, got " + code);
        code = await Updater.RunApplyUpdateAsync([]);
        Assert(code == Updater.ApplyExitInvalidArguments,
            "the hidden child only runs for its own flag, got " + code);
    }

    private static async Task ReplaceKeepsBackupAsync()
    {
        var dir = TempDir();
        try
        {
            var target = Path.Combine(dir, "conexy.exe");
            var source = target + ".new";
            await File.WriteAllTextAsync(target, "old");
            await File.WriteAllTextAsync(source, "new");

            Assert(Updater.TryReplaceOnce(source, target, out var error), "the replacement succeeds: " + error);
            Assert(await File.ReadAllTextAsync(target) == "new", "the target holds the new file");
            Assert(await File.ReadAllTextAsync(target + ".old") == "old",
                "the old exe is kept as .old for Updater.CleanupOld");
            Assert(!File.Exists(source), "the staged file is consumed by the move");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task MissingSourceLeavesTargetAsync()
    {
        var dir = TempDir();
        try
        {
            var target = Path.Combine(dir, "conexy.exe");
            var missing = target + ".new";
            await File.WriteAllTextAsync(target, "old");

            Assert(!Updater.TryReplaceOnce(missing, target, out var error), "a missing staged file fails the replace");
            Assert(error.Length > 0, "the failure is reported");
            Assert(await File.ReadAllTextAsync(target) == "old", "the target is untouched");
            Assert(!File.Exists(target + ".old"), "nothing is renamed when there is nothing to move in");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task FailedReplaceRestoresTargetAsync()
    {
        var dir = TempDir();
        try
        {
            var target = Path.Combine(dir, "conexy.exe");
            var source = target + ".new";
            await File.WriteAllTextAsync(target, "old");
            await File.WriteAllTextAsync(source, "new");

            // FileShare.None запрещает переименовать source: второй шаг падает уже после того, как target ушёл в .old.
            using (var locked = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert(!Updater.TryReplaceOnce(source, target, out var error),
                    "the replacement fails while the staged file is locked");
                Assert(error.Length > 0, "the failure is reported");
            }

            Assert(await File.ReadAllTextAsync(target) == "old", "the old exe is put back, the user keeps a working target");
            Assert(await File.ReadAllTextAsync(source) == "new", "the staged file survives for the next attempt");
            Assert(!File.Exists(target + ".old"), "the backup was consumed by the rollback");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
