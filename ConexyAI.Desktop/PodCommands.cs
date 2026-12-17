using System.Net.Http.Json;

namespace ConexyAI.Desktop;

public sealed partial class ServerClient
{
    private sealed record PodEntry(Guid Id, string Name, int Avatar, string Repo, string Workflow,
        int Minutes, DateTime? Next, PodCheck[] Runs);
    private sealed record PodCheck(DateTime Created, string State, bool Manual, string[] Events, string? Delivery);

    private async Task<HttpResponseMessage> PodRequest(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, "api/pods" + path);
        if (body != null) request.Content = JsonContent.Create(body);
        request.Headers.Authorization = new("Bearer", await GetTokenAsync(ct));
        return await _http.SendAsync(request, ct);
    }

    private static string Status(string? state) => state switch
    {
        "baseline" => "Исходное состояние сохранено", "unchanged" => "Без изменений",
        "changed" => "Новые события", "queued" => "Проверка в очереди или выполняется",
        "access" => "Проверьте доступ GitHub, репозиторий и workflow",
        "error" => "GitHub недоступен. Повторите позже", _ => "Нет проверок"
    };

    private static string SafeName(string text) => new(text.Where(c => !char.IsControl(c)).ToArray());

    public async Task PodsAsync(string input)
    {
        const string help = PersonalHelp + "\n" + "/pods · /pods log ID · /pods run ID · /pods pause ID · /pods resume ID\n" +
            "  /pods create owner/repo build.yml 60 Имя · /pods interval ID минуты\n" +
            "  /pods profile ID образ(0–143) Имя · /pods delete ID confirm";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var ct = timeout.Token;
        try
        {
            var args = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var cmd = args.FirstOrDefault()?.ToLowerInvariant();
            if (cmd == "help") { Ui.Info(help); return; }
            if (cmd == "new")
            {
                using var personal = await PodRequest(HttpMethod.Post, "/personal", new { name=args.Length==1?"Pod":string.Join(" ",args.Skip(1)),avatar=0 },ct);
                personal.EnsureSuccessStatusCode();
                Ui.Info($"Pod создан · {await personal.Content.ReadFromJsonAsync<Guid>(ct)}");
                return;
            }
            if (cmd == "create" && args.Length >= 5 && int.TryParse(args[3], out var period))
            {
                using var created = await PodRequest(HttpMethod.Post, "", new {
                    repo = args[1], workflow = args[2], minutes = period, name = string.Join(" ", args.Skip(4))
                }, ct);
                created.EnsureSuccessStatusCode();
                Ui.Info($"Pod создан · {await created.Content.ReadFromJsonAsync<Guid>(ct)}");
                return;
            }

            using var response = await PodRequest(HttpMethod.Get, "", null, ct);
            response.EnsureSuccessStatusCode();
            var pods = await response.Content.ReadFromJsonAsync<PodEntry[]>(ct) ?? [];
            if (cmd == null)
            {
                Ui.Info("  Conexy Pods");
                if (pods.Length == 0) Ui.Info("  Создайте помощника · /pods new Имя");
                foreach (var p in pods)
                {
                    var face = p.Avatar / 48 == 0 ? "☁" : p.Avatar / 48 == 1 ? "(●‿●)" : "(◉‿◉)";
                    Ui.Info($"  {face} {SafeName(p.Name)} · {p.Id.ToString()[..8]} · образ {p.Avatar}");
                    if (p.Repo.Length==0) continue;
                    Ui.Info($"    {p.Repo} / {p.Workflow} · {p.Minutes} мин · {p.Next?.ToLocalTime().ToString("g") ?? "Пауза"}");
                    Ui.Info("    " + Status(p.Runs.FirstOrDefault()?.State));
                }
                Ui.Info(help);
                return;
            }
            if (args.Length < 2 || args[1].Length < 8) { Ui.Info(help); return; }
            var matches = pods.Where(p => p.Id.ToString().StartsWith(args[1], StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1) { Ui.Error("Проверьте ID в /pods."); return; }
            var pod = matches[0];
            if (cmd == "call") {
                Ui.Info(await VisualDesktop.OpenAsync(this, "pod="+pod.Id));
                Ui.Info("Нажмите трубку в чате Pod. Если окно уже открыто, выберите помощника в Pods.");
                return;
            }
            var url = "/" + pod.Id;
            if (cmd is not ("log" or "run" or "pause" or "resume" or "interval" or "profile" or "delete"))
            { await PersonalCommand(pod,args,ct); return; }
            if (cmd == "log")
            {
                Ui.Info(SafeName(pod.Name) + " · " + pod.Repo);
                if (pod.Runs.Length == 0) Ui.Info("Нет проверок");
                foreach (var r in pod.Runs)
                {
                    Ui.Info($"  {r.Created.ToLocalTime():g} · {(r.Manual ? "Вручную" : "Расписание")} · {Status(r.State)}" +
                        (r.Delivery == null ? "" : $" · FCM {r.Delivery}"));
                    foreach (var link in r.Events) Ui.Info("    " + link);
                }
                return;
            }
            using var result = cmd switch
            {
                "run" when args.Length == 2 => await PodRequest(HttpMethod.Post, $"{url}/run/{Guid.NewGuid()}", null, ct),
                "pause" or "resume" when args.Length == 2 => await PodRequest(HttpMethod.Put,
                    $"{url}?paused={cmd == "pause"}&minutes={pod.Minutes}", null, ct),
                "interval" when args.Length == 3 && int.TryParse(args[2], out var minutes) =>
                    await PodRequest(HttpMethod.Put, $"{url}?paused={pod.Next == null}&minutes={minutes}", null, ct),
                "profile" when args.Length >= 4 && int.TryParse(args[2], out var avatar) =>
                    await PodRequest(HttpMethod.Put, url + "/profile", new { avatar, name = string.Join(" ", args.Skip(3)) }, ct),
                "delete" when args.Length == 3 && args[2] == "confirm" => await PodRequest(HttpMethod.Delete, url, null, ct),
                _ => null
            };
            if (result == null) { Ui.Info(help); return; }
            result.EnsureSuccessStatusCode();
            Ui.Info(cmd == "run" ? $"В очереди · /pods log {args[1]}" : "Готово · /pods");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { Ui.Error("Проверьте путь. Существующие файлы не перезаписываются."); }
        catch (HttpRequestException e) { Ui.Error(e.StatusCode == System.Net.HttpStatusCode.Conflict
            ? "Проверка уже запущена или прошло меньше 10 секунд." : $"Pods · проверьте параметры и соединение ({e.StatusCode})."); }
        catch (OperationCanceledException) { Ui.Error("Время ожидания истекло. Проверьте /pods перед повтором."); }
        catch (System.Text.Json.JsonException) { Ui.Error("Обновите сервер для поддержки Pods."); }
    }
}
