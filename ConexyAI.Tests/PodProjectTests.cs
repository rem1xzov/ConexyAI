using ConexyAI.Controller;
using ConexyAI.Contract;
using ConexyAI.DbContext;
using ConexyAI.Service;
using ConexyAI.Service.Web;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

internal static partial class PodTests
{
    private sealed class ResearchFixture : IWebSearchService, IWebPageFetcher
    {
        public int Reads;
        public Task<WebSearchResult> SearchAsync(string query, CancellationToken ct = default) =>
            Task.FromResult(new WebSearchResult { Success = true, Output = "URL: https://example.org/" + query });
        public Task<WebPageFetchResult> FetchAsync(string url, int? maxChars, CancellationToken ct = default)
        {
            Reads++;
            return Task.FromResult(new WebPageFetchResult(WebPageFetchStatus.Success, new string('x', 500), null, url));
        }
    }

    private static async Task ProjectFlow(DbConexy db, PodsController api, PodsController foreign, Guid id)
    {
        static void Assert(bool ok, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) { if (!ok) throw new Exception("Project transition failed at " + line); }
        var llm = new ToolLlm();
        var agents = new AgentsFake();
        var web = new ResearchFixture();
        var cancel = new ConexyCancellationRegistry(NullLogger<ConexyCancellationRegistry>.Instance);
        var runner = new PodProjectRunner(db, llm, web, web, agents, cancel);
        async Task Tick()
        {
            db.ChangeTracker.Clear();
            Assert(await runner.Tick(default));
        }
        Assert(await api.StartProject(id, new("Compare products", true), default) is OkObjectResult);
        var project = await db.PodProjects.SingleAsync();
        llm.Replies.Enqueue(llm.Reply("""[{"tool":"coder","task":"parse"},{"tool":"cowork","task":"outline"},{"tool":"web","task":"a"},{"tool":"web","task":"b"},{"tool":"web","task":"c"}]"""));
        await Tick();
        Assert(!await runner.Tick(default) && agents.Requests.Count == 0 && web.Reads == 0);
        async Task<IActionResult> Act(PodsController controller, string action, int? version = null)
        {
            db.ChangeTracker.Clear();
            var current = await db.PodProjects.SingleAsync();
            return await controller.ChangeProject(id, project.Id,
                new(version ?? current.Version, action, null, ["parse","outline","a","b","c"]), cancel, default);
        }
        Assert(await Act(foreign, "approve") is NotFoundResult);
        Assert(await Act(api, "approve", 0) is ConflictResult);
        var profile = await db.Pods.AsNoTracking().SingleAsync(x => x.Id == id);
        Assert(await api.ChangeControls(id, new(profile.ControlVersion, "rule", "coder", "deny"), default) is NoContentResult);
        Assert(await Act(api, "approve") is ForbidResult);
        Assert(await api.ChangeControls(id, new(profile.ControlVersion + 1, "reset"), default) is NoContentResult);
        Assert(await Act(api, "approve") is NoContentResult);
        Assert(await Act(api, "pause") is NoContentResult);
        Assert(!await runner.Tick(default));
        Assert(await Act(api, "resume") is NoContentResult);
        Assert(await Act(api, "approve") is NoContentResult);
        await Tick();
        await Tick();
        Assert(agents.Requests.Count == 2 && agents.Requests[0].Prompt.Contains("Compare products"));
        for (int i = 1; i <= 3; i++)
        {
            llm.Replies.Enqueue(llm.Reply($"Evidence [S{i}]"));
            await Tick();
        }
        await Tick();
        await Tick();
        llm.Replies.Enqueue(llm.Reply("Results [S1] [S2] [S3]"));
        await Tick();
        llm.Replies.Enqueue(llm.Reply("False source [S1] [S2] [S99]"));
        await Tick();
        Assert((await db.PodProjects.SingleAsync()).State != "done");
        await db.PodProjects.ExecuteUpdateAsync(s => s.SetProperty(x => x.Due, DateTime.UtcNow.AddSeconds(-1)));
        llm.Replies.Enqueue(llm.Reply("New draft [S1] [S2] [S3]"));
        await Tick();
        llm.Replies.Enqueue(llm.Reply("Verified [S1] [S2] [S3]"));
        await Tick();
        var result = await db.PodProjects.SingleAsync();
        Assert(web.Reads == 3 && result.State == "done" && PodProjectPlan.Read(result).Steps.All(x => x.Result != null));
        Assert(await Act(api, "delete") is NoContentResult);
        Assert(await api.StartProject(id, new("Cancel before approval", false), default) is OkObjectResult);
        project = await db.PodProjects.SingleAsync();
        Assert(await Act(api, "stop") is NoContentResult);
        Assert(!await runner.Tick(default));
        Assert(await Act(api, "resume") is ConflictResult);
        Assert(await Act(api, "delete") is NoContentResult);
        db.ChangeTracker.Clear();
    }
}
