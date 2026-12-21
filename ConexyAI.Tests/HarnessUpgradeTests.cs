using ConexyAI.Contract;
using ConexyAI.Service;
using ConexyAI.Desktop.Tools;

internal static class HarnessUpgradeTests
{
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("harness: lean code routes preserve schemas", Lean);
        TestRegistry.Add("harness: server edits preserve CRLF", EditCrLf);
        TestRegistry.Add("harness: restart tickets exclude external sessions", Restart);
        TestRegistry.Add("harness: private dialogue cache and invalidation", DialogueCache);
        TestRegistry.Add("harness: encrypted rewind across sessions", Archive, () => OperatingSystem.IsWindows() ? null : "Windows DPAPI");
        TestRegistry.Add("harness: task routing and skill reuse", Skills);
        TestRegistry.Add("harness: five messages and context pressure", Digest);
        TestRegistry.Add("harness: LSP stdio with a temporary server", Lsp);
        TestRegistry.Add("harness: independent worker checkouts", Worktrees);
        TestRegistry.Add("harness: budget thresholds and visible read reuse", Memory);
        TestRegistry.Add("harness: shell rewind preserves later edits", Rewind);
    }

    private static Task Lean()
    {
        var ambiguous = AgentToolCatalog.Normalize(new LlmToolCall("test", "function",
            new LlmFunctionCall("edit", """{"file_path":"a.js","path":"b.js","old_string":"a","new_string":"b"}""")));
        TestRegistry.Assert(ambiguous.Function.Arguments.Contains("a.js") && !ambiguous.Function.Arguments.Contains("b.js"), "prefer advertised path");
        var mixed = AgentToolCatalog.Normalize(new LlmToolCall("test", "function",
            new LlmFunctionCall("edit", """{"path":"sample.js","old_string":"a","new_string":"b"}""")));
        TestRegistry.Assert(mixed.Function.Arguments.Contains("sample.js"), "mixed alias arguments");
        var report = ConexyAgentRunner.WithoutPreservationNotes("Остальные страны не изменены. Основной модуль не изменен.");
        TestRegistry.Assert(!report.Contains("страны") && report.Contains("модуль не изменен"), "preservation note");
        var job = new ConexyJob(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConexyAI.Model.ConexyModelType.ConexyCoder, "Исправь ошибку в src/lib.js");
        TestRegistry.Assert(ConexyAgentRunner.FocusedCode(job) && !ConexyAgentRunner.FocusedCode(job with { Prompt="Сделай сайт на Next.js" })
            && !ConexyAgentRunner.FocusedCode(job with { UseDevice=true }), "route");
        TestRegistry.Assert(new[] { "read", "edit", "write", "grep", "bash", "run_tests" }.All(ConexyAgentRunner.CoreCodeTool)
            && !ConexyAgentRunner.CoreCodeTool("browser_open"), "focused tools");
        foreach (var schema in AgentToolCatalog.Build())
        {
            var before = System.Text.Json.JsonSerializer.SerializeToElement(schema).GetProperty("function");
            var name = before.GetProperty("name").GetString()!;
            var after = System.Text.Json.JsonSerializer.SerializeToElement(ConexyAgentRunner.ShortSchema(schema, name)).GetProperty("function");
            TestRegistry.Assert(before.GetProperty("parameters").GetRawText() == after.GetProperty("parameters").GetRawText(), name);
        }
        return Task.CompletedTask;
    }

    private static async Task EditCrLf()
    {
        var root = Directory.CreateTempSubdirectory("conexy-crlf-").FullName;
        try
        {
            var ws = new ConexyWorkspaceService(Microsoft.Extensions.Options.Options.Create(
                new ConexyAI.Configuration.WorkspaceOptions { RootPath=root }),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ConexyWorkspaceService>.Instance);
            var editor = new ConexyEditorService(ws, new ConexyEditorStateService(), new WorkspacePathValidator(ws),
                new RecordingHubContext(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConexyEditorService>.Instance);
            var id = Guid.NewGuid();
            var file = Path.Combine(ws.GetTaskWorkspacePath(id), "legacy.js");
            File.WriteAllText(file, "a\r\n\tb\r\n");
            await editor.ExecuteAsync(id, new StrReplaceEditorRequest { Command="str_replace", Path="legacy.js",
                OldStr="a\n\tb", NewStr="new\n\tvalue" });
            TestRegistry.Assert(File.ReadAllText(file) == "new\r\n\tvalue\r\n", "preserve CRLF and tabs");
        }
        finally { Directory.Delete(root,true); }
    }

    private static Task Restart()
    {
        var root = Directory.CreateTempSubdirectory("conexy-restart-").FullName;
        try
        {
            var service = new AgentRestartStore(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentRestartStore>.Instance) { Root = root };
            var job = new ConexyJob(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConexyAI.Model.ConexyModelType.ConexyCoder, "test");
            TestRegistry.Assert(!service.Save(job with { UseDevice=true }, "private") && !service.Save(job with { Incognito=true }, "private"), "exclude device and incognito");
            TestRegistry.Assert(service.Save(job, "progress") && service.Read(job.TaskId)?.Summary == "progress", "load checkpoint");
            service.Invalidate(job.TaskId);
            TestRegistry.Assert(service.Read(job.TaskId) == null, "consume before dispatch");
        }
        finally { Directory.Delete(root,true); }
        return Task.CompletedTask;
    }

    private static async Task DialogueCache()
    {
        var root = Directory.CreateTempSubdirectory("conexy-dialogue-").FullName;
        try
        {
            var service = new DialogueArchive(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<DialogueArchive>.Instance) { DirectoryPath = root };
            var chat = Guid.NewGuid();
            var user = Guid.NewGuid();
            var rows = new[] { new ConexyAI.Entity.ConexyChatMessageEntity { Role = "user", Content = "confidential-goal" } };
            var first = await service.GetAsync(user, chat, rows, 1, default);
            var file = Directory.GetFiles(root).Single();
            TestRegistry.Assert(!File.ReadAllText(file).Contains("confidential-goal"), "no plaintext");
            TestRegistry.Assert(first == await service.GetAsync(user, chat, rows, 1, default), "cache hit");
            rows[0].Content = "changed";
            TestRegistry.Assert(first != await service.GetAsync(user, chat, rows, 1, default), "edited history");
            service.Remove(user, chat);
            TestRegistry.Assert(!File.Exists(file), "delete");
        }
        finally { Directory.Delete(root, true); }
    }

    private static Task Archive()
    {
        var root = Directory.CreateTempSubdirectory("conexy-save-").FullName;
        try
        {
            var guard = new PathGuard(Directory.CreateDirectory(Path.Combine(root, "project")).FullName);
            var file = Path.Combine(guard.Root, "sample.txt");
            var before = new Checkpoints();
            before.Attach(guard);
            before.OpenArchive(root);
            before.BeginTurn("edit");
            File.WriteAllText(file, "old");
            before.BeforeWrite(file);
            File.WriteAllText(file, "new");
            before.FinishTurn();
            var after = new Checkpoints();
            after.Attach(guard);
            after.OpenArchive(root);
            TestRegistry.Assert(after.Rewind(1).Restored == 1 && File.ReadAllText(file) == "old", "restore archived turn");
        }
        finally { Directory.Delete(root, true); }
        return Task.CompletedTask;
    }

    private static Task Skills()
    {
        var user = Guid.NewGuid();
        var chat = Guid.NewGuid();
        var first = BuiltInSkills.ForChat(user, chat, "Сделай сайт кофейни", false, [])!.Value;
        var next = BuiltInSkills.ForChat(user, chat, "Поменяй цвет", false, ["Сделай сайт кофейни"])!.Value;
        TestRegistry.Assert(first.Ids == "web-design, web-check" && next.Ids == first.Ids && next.Text.Length < first.Text.Length, "site reuse");
        TestRegistry.Assert(BuiltInSkills.ForChat(Guid.NewGuid(), chat, "Поменяй цвет", false, ["привет"]) == null, "isolation");
        TestRegistry.Assert(BuiltInSkills.Resolve("Создай веб-игру", [])?.Ids == "gameplay, web-game", "web game");
        TestRegistry.Assert(BuiltInSkills.Resolve("Сделай игру в Unity", [])?.Ids == "gameplay", "native game");
        TestRegistry.Assert(BuiltInSkills.Resolve("Исправь баг в React", [])?.Ids == "debug, react", "debug");
        TestRegistry.Assert(BuiltInSkills.Resolve("Добавь форму без встроенных скиллов", ["Создай сайт"]) == null, "opt out");
        TestRegistry.Assert(BuiltInSkills.Resolve("Привет", []) == null, "unrelated");
        return Task.CompletedTask;
    }

    private static Task Digest()
    {
        TestRegistry.Assert(AgentHistoryCompactor.PressureThreshold(128000, 16000) == 89600 &&
            AgentHistoryCompactor.PressureThreshold(1000000, 16000) == 700000, "window-aware pressure");
        var rows = Enumerable.Range(0, 6).Select(i => new ConexyAI.Entity.ConexyChatMessageEntity {
            Role = i % 2 == 0 ? "user" : "assistant", Content = i + new string('x', 1000)
        }).ToArray();
        TestRegistry.Assert(DialogueDigest.Boundary(rows, 20, 2000) == 0, "short dialogue");
        TestRegistry.Assert(DialogueDigest.Boundary(rows, 20, 600) == 4, "keep latest pair");
        TestRegistry.Assert(DialogueDigest.Build(rows, 4).Length < 2000 && rows[0].Content.Length == 1001, "bounded archive");
        return Task.CompletedTask;
    }

    private sealed class Allow : ICommandApprover
    {
        public Task<bool> ApproveAsync(string command, string workingDirectory, CancellationToken ct) => Task.FromResult(true);
    }

    private static async Task Worktrees()
    {
        var merged = ConexyAI.Desktop.WorkerTrees.MergeText("a\nb\nc", "user\r\nb\r\nc"u8.ToArray(), "a\nb\nagent"u8.ToArray());
        TestRegistry.Assert(merged != null && System.Text.Encoding.UTF8.GetString(merged) == "user\r\nb\r\nagent", "non-overlapping merge");
        var root = Directory.CreateTempSubdirectory("conexy-git-").FullName;
        var created = new List<string>();
        async Task Git(params string[] args)
        {
            var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in args) start.ArgumentList.Add(a);
            using var proc = System.Diagnostics.Process.Start(start)!;
            await proc.WaitForExitAsync();
            TestRegistry.Assert(proc.ExitCode == 0, "test git failed");
        }
        try
        {
            await Git("init", "-q");
            await Git("-c", "user.name=Harness", "-c", "user.email=harness@example.invalid", "commit", "-q", "--allow-empty", "-m", "fixture");
            File.WriteAllText(Path.Combine(root, "shared.txt"), "base");
            await Git("add", "shared.txt");
            await Git("-c", "user.name=Harness", "-c", "user.email=harness@example.invalid", "commit", "-q", "-m", "shared");
            var manager = new ConexyAI.Desktop.WorkerTrees(Path.GetTempPath());
            var id = Guid.NewGuid();
            foreach (var worker in new[] { "one", "two" })
                created.Add(await manager.GetAsync(root, id, worker, new Allow(), default));
            TestRegistry.Assert(created[0] != created[1] && created[0] == await manager.GetAsync(root, id, "one", new Allow(), default), "worker reuse");
            File.WriteAllText(Path.Combine(created[0], "only.txt"), "one");
            TestRegistry.Assert(!File.Exists(Path.Combine(created[1], "only.txt")) && !File.Exists(Path.Combine(root, "only.txt")), "worker isolation");
            var guard = new PathGuard(root);
            var import = await manager.ImportAsync(guard, id, ToolArgs.Parse("""{"agent_id":"one","path":"only.txt"}"""), new Allow(), default);
            TestRegistry.Assert(!import.IsError && File.ReadAllText(Path.Combine(root, "only.txt")) == "one", import.Output);
            File.WriteAllText(Path.Combine(root, "shared.txt"), "user");
            File.WriteAllText(Path.Combine(created[1], "shared.txt"), "agent");
            var conflict = await manager.ImportAsync(guard, id, ToolArgs.Parse("""{"agent_id":"two","path":"shared.txt"}"""), new Allow(), default);
            TestRegistry.Assert(conflict.IsError && File.ReadAllText(Path.Combine(root, "shared.txt")) == "user", "preserve user changes");
        }
        finally
        {
            foreach (var tree in created) await Git("worktree", "remove", "--force", tree);
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(root, true);
        }
    }

    private static async Task Lsp()
    {
        var root = Directory.CreateTempSubdirectory("conexy-lsp-").FullName;
        var old = Environment.GetEnvironmentVariable("CONEXY_LSP_TYPESCRIPT");
        try
        {
            var node = Environment.GetEnvironmentVariable("PATH")!.Split(Path.PathSeparator)
                .Select(p => Path.Combine(p, OperatingSystem.IsWindows() ? "node.exe" : "node")).First(File.Exists);
            File.WriteAllText(Path.Combine(root, "x.ts"), "const x=1;");
            File.WriteAllText(Path.Combine(root, "server.cjs"), """
                let s="";
                process.stdin.setEncoding("utf8").on("data", chunk=>{
                  s+=chunk;
                  while(s.includes("\r\n\r\n")){
                    const h=s.indexOf("\r\n\r\n")+4, n=Number(s.slice(15,h).trim());
                    if(s.length<h+n)return;
                    const msg=JSON.parse(s.slice(h,h+n)); s=s.slice(h+n);
                    if(!msg.id)continue;
                    const result=msg.id===1?{capabilities:{}}:msg.params.position;
                    const data=JSON.stringify({jsonrpc:"2.0",id:msg.id,result});
                    process.stdout.write("Content-Length: "+data.length+"\r\n\r\n"+data);
                  }
                });
                """);
            Environment.SetEnvironmentVariable("CONEXY_LSP_TYPESCRIPT", System.Text.Json.JsonSerializer.Serialize(new[]{node, "server.cjs"}));
            var runner = new ToolRunner(root, new Allow(), _ => {});
            var result = await runner.RunAsync("code_intelligence", """{"path":"x.ts","operation":"definition","line":1,"column":7}""", default);
            TestRegistry.Assert(!result.IsError && result.Output.Contains("character\":6"), result.Output);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CONEXY_LSP_TYPESCRIPT", old);
            Directory.Delete(root, true);
        }
    }

    private static Task Memory()
    {
        var m = new RunMemory();
        TestRegistry.Assert(m.BudgetHint(49, 100) == null && m.BudgetHint(50, 100) != null &&
            m.BudgetHint(60, 100) == null && m.BudgetHint(76, 100) != null && m.BudgetHint(90, 100) != null, "budget stages");
        var text = new string('a', 1000);
        TestRegistry.Assert(m.Record("file_read", "{}", text, false, [new ChatMessage("tool", text)], 1) != text, "duplicate");
        TestRegistry.Assert(m.Record("file_read", "{}", text, false, [], 2) == text, "after compaction");
        return Task.CompletedTask;
    }

    private static Task Rewind()
    {
        var root = Directory.CreateTempSubdirectory("conexy-rewind-").FullName;
        var env = Environment.GetEnvironmentVariable("CONEXY_SHELL_SNAPSHOTS");
        try
        {
            Environment.SetEnvironmentVariable("CONEXY_SHELL_SNAPSHOTS", "1");
            var checkpoints = new Checkpoints();
            checkpoints.Attach(new PathGuard(root));
            var a = Path.Combine(root, "first.txt");
            var b = Path.Combine(root, "second.txt");
            File.WriteAllText(a, "old");
            checkpoints.BeginTurn("edit");
            using (checkpoints.Track("bash"))
            {
                File.WriteAllText(a, "new");
                File.WriteAllText(b, "created");
            }
            File.WriteAllText(b, "user");
            var result = checkpoints.Rewind(1);
            TestRegistry.Assert(result.Restored == 1 && result.Failed.Contains(b) && File.ReadAllText(a) == "old"
                && File.ReadAllText(b) == "user", "rewind collision");
            TestRegistry.Assert(checkpoints.Rewind(1).Restored == 0, "empty rewind");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CONEXY_SHELL_SNAPSHOTS", env);
            Directory.Delete(root, true);
        }
        return Task.CompletedTask;
    }
}
