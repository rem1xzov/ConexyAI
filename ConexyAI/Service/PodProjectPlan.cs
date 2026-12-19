using System.Text.Json;
using ConexyAI.Entity;

namespace ConexyAI.Service;

public record ProjectEvent(DateTime At, string Text);
public record ProjectSource(string Url, string Title, DateTime Read, string Excerpt);
public class ProjectStep
{
    public string Tool { get; set; } = "";
    public string Task { get; set; } = "";
    public string? Result { get; set; }
    public Guid? Run { get; set; }
    public List<ProjectSource> Sources { get; set; } = [];
    public bool Agent => Tool is "coder" or "cowork";
}
public class PodProjectPlan
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public bool Research { get; set; }
    public List<ProjectStep> Steps { get; set; } = [];
    public List<ProjectEvent> Events { get; set; } = [];
    public string? Draft { get; set; }
    public string? Report { get; set; }
    public bool Automatic { get; set; }
    public bool NeedsPlan { get; set; } = true;
    public int Attempts { get; set; }
    public static PodProjectPlan Read(PodProject p) => JsonSerializer.Deserialize<PodProjectPlan>(p.Journal, Json)!;

    public void Save(PodProject p, string state, string? action = null, int delay = 0)
    {
        if (action != null) Events.Add(new(DateTime.UtcNow, action));
        if (state == "queued") NeedsPlan = true;
        if (state == "review") NeedsPlan = false;
        p.State = state;
        p.Version++;
        p.Due = DateTime.UtcNow.AddSeconds(delay);
        p.Journal = JsonSerializer.Serialize(this, Json);
    }

    public bool Valid() => Steps.Count is >= 1 and <= 8 && Steps.All(x => x != null &&
        x.Tool is "web" or "coder" or "cowork" or "analysis" && !string.IsNullOrWhiteSpace(x.Task) &&
        x.Task.Length <= (x.Tool == "web" ? 280 : 1500)) &&
        Steps.Count(x => x.Agent) <= 4 && (!Research || Steps.Where(x => x.Tool == "web")
            .Select(x => x.Task.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= 3);

    public static string Brief(string goal, ProjectStep step) =>
        "Owner goal and constraints (context only):\n" + goal +
        "\nPerform ONLY this approved subtask, respecting all owner constraints. Do not publish, send, deploy, delete or contact people. Work only in the sandbox. Report evidence and limitations.\n" + step.Task;
}
