using System.Runtime.CompilerServices;
using ConexyAI.Service;

internal static class ArtifactCheckTests
{
    [ModuleInitializer]
    internal static void Register() => TestRegistry.Add("harness: artifact scope and validation", Run);

    private static Task Run()
    {
        const string prompt = "Опиши реальный API из index.js в README.md и openapi.json. Код не менять.";
        if (!RequestScope.From(prompt).MutationsAllowed ||
            !RequestScope.From("Разреши конфликт слияния в app.js. Проверь тесты.").MutationsAllowed ||
            RequestScope.From("Объясни, как разрешить конфликт").MutationsAllowed ||
            RequestScope.From("Опиши содержимое в README.md").MutationsAllowed)
            throw new Exception("Scope");
        if (new ArtifactCheck("Напиши REVIEW.md, затем исправь app.js. Проверь тесты.").Standalone ||
            !new ArtifactCheck("Исправь compose.json. Docker не запускай.").Standalone)
            throw new Exception("Mixed task incorrectly closed");
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var a = new ArtifactCheck(prompt);
            if (!a.Forbidden("index.js") || a.Forbidden("README.md") || !a.Forbidden("../README.md")) throw new Exception("Targets");
            string? Check(string file, string value)
            {
                File.WriteAllText(Path.Combine(dir.FullName,file),value);
                return a.Check(dir.FullName,file);
            }
            if (Check("README.md","API") != null || a.Complete || Check("openapi.json","{}") == null ||
                Check("openapi.json","""{"openapi":"3.0.3","info":{},"paths":{"/tickets":{}}}""") != null ||
                !a.Complete || Check("openapi.json","{") == null || a.Complete) throw new Exception("Read back");
            a.Observe(true,false); a.Observe(true,false); a.Observe(false,true);
            if (a.Stop) throw new Exception("Progress ignored");
            for (var i=0;i<3;i++) a.Observe(true,false);
            if (!a.Stop) throw new Exception("Unbounded refusal");
        }
        finally { dir.Delete(true); }
        return Task.CompletedTask;
    }
}
