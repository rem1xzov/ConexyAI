using System.Text;
using System.Text.Json;
using ConexyAI.Contract;
using ConexyAI.Hub;
using Microsoft.AspNetCore.SignalR;

namespace ConexyAI.Service.Device;

// WEB_DEVICE: добавлено 2026-10-18 — итоговый diff хода, выполненного на ПК по запросу из веба.
// PRESENTATION_SPLIT: полный diff — это ЖИВОЕ событие (OnDeviceDiff → сворачиваемая карточка в ленте),
// а не часть ответа. Сервер молча (не как инструмент модели) вызывает на устройстве turn_diff, рассылает
// результат событием и возвращает для сохранённого ответа только КОРОТКУЮ человеческую сводку. Ответ
// модели при этом не обрезается и не заменяется: сводка лишь ДОПИСЫВАЕТСЯ к нему. После перезагрузки в
// истории остаётся эта короткая сводка (карточка event-based и в историю не пишется); полного патча в
// сохранённом ответе нет намеренно — раньше он занимал до 100 000 символов и прятал текст модели.
public static class DeviceTurnDiff
{
    /// <summary>Служебный инструмент устройства; модели не предлагается.</summary>
    public const string Tool = "turn_diff";

    /// <summary>
    /// SHORT_DIFF_SUMMARY: заголовок системной сводки — единственное, что попадает в сохранённый ответ.
    /// Тела diff'ов в ответ не пишутся никогда: их показывает живая карточка по событию OnDeviceDiff.
    /// </summary>
    public const string Heading = "**Изменения на ПК:**";

    /// <summary>DESKTOP_TASK_CHANGES: подпись, которой десктоп помечает бинарный файл вместо diff'а.</summary>
    public const string BinaryPlaceholder = "Бинарный файл";

    /// <summary>SHORT_DIFF_SUMMARY: сколько файлов перечисляем в короткой сводке; остальные — «… и ещё N.».</summary>
    public const int MaxSummaryFiles = 10;

    /// <summary>Путь в сводке — одна строка ограниченной длины, чтобы системный блок не разрастался.</summary>
    private const int MaxPathChars = 160;

    private const int MaxFiles = 500;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public sealed record FileDiff(string Path, string Status, string Diff);

    /// <summary>
    /// Для хода в десктопном режиме из веба (RemoteApprovals) с подключённым ПК: рассылает OnDeviceDiff
    /// (полный diff для живой карточки) и возвращает КОРОТКУЮ сводку для сохранённого ответа — пустую
    /// строку, если изменений нет или diff недоступен.
    /// </summary>
    public static async Task<string> CollectAsync(
        IServiceProvider services, IHubContext<ConexyHub> hub, ConexyJob job, ILogger logger, CancellationToken ct)
    {
        if (!job.UseDevice || !job.RemoteApprovals)
            return string.Empty;
        var bridge = services.GetService<IDeviceToolBridge>();
        if (bridge is null || !bridge.IsOnline(job.UserId))
            return string.Empty;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            // SERVICE_CALL_REMOTE: turn_diff — служебный вызов с сервера, а не локальный ход консоли. Явно
            // помечаем его ToolRemote, иначе клиент считает результат локальным и печатает сырой JSON в TUI.
            var outcome = await bridge.ExecuteAsync(job.UserId, job.TaskId, Tool, "{}", timeout.Token, job.DeviceProjectId, remoteApprovals: true);
            if (outcome.IsError)
                return string.Empty;

            var (files, truncated) = Parse(outcome.Output);
            await hub.Clients.Group($"task_{job.TaskId}").SendAsync(HubEvents.OnDeviceDiff, new
            {
                taskId = job.TaskId,
                files = files.Select(f => new { path = f.Path, status = f.Status, diff = f.Diff }),
                truncated,
            }, ct);
            return BuildStoredSummary(files);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Device turn diff unavailable for task {TaskId}: {Error}", job.TaskId, ex.GetType().Name);
            return string.Empty;
        }
    }

    public static (List<FileDiff> Files, bool Truncated) Parse(string json)
    {
        var files = new List<FileDiff>();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var truncated = root.TryGetProperty("truncated", out var t) && t.ValueKind == JsonValueKind.True;
        if (root.TryGetProperty("files", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (files.Count >= MaxFiles)
                {
                    truncated = true;
                    break;
                }
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var path = Str(item, "path");
                if (string.IsNullOrWhiteSpace(path))
                    continue;
                var status = Str(item, "status") switch
                {
                    "added" => "added",
                    "deleted" => "deleted",
                    _ => "modified",
                };
                files.Add(new FileDiff(path, status, Str(item, "diff") ?? string.Empty));
            }
        }
        return (files, truncated);

        static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    /// <summary>
    /// SHORT_DIFF_SUMMARY: короткая системная сводка для сохранённого ответа — заголовок, количество
    /// файлов и до <see cref="MaxSummaryFiles"/> строк «путь — статус» (для бинарников — понятное
    /// пояснение вместо diff'а). Никаких тел diff'ов и код-фенсов: полный патч остаётся только в живом
    /// событии. Пустой список — пустая строка, то есть к ответу ничего не дописывается.
    /// </summary>
    public static string BuildStoredSummary(IReadOnlyList<FileDiff> files)
    {
        if (files.Count == 0)
            return string.Empty;

        var summary = new StringBuilder();
        // Отделяем системную сводку от текста модели пустой строкой — в markdown это самостоятельный блок.
        summary.Append("\n\n").Append(Heading).Append(' ').Append(FileCount(files.Count)).Append('.');
        foreach (var file in files.Take(MaxSummaryFiles))
        {
            summary.Append('\n')
                .Append("- `").Append(ShortPath(file.Path)).Append("` — ")
                .Append(StatusWord(file.Status));
            if (!IsBinary(file))
                continue;

            var kind = DocumentKind(file.Path);
            summary.Append(kind is null
                ? ", бинарный файл (текстовый diff недоступен)"
                : $", документ {kind} (бинарный формат, текстовый diff недоступен)");
        }
        if (files.Count > MaxSummaryFiles)
            summary.Append('\n').Append("… и ещё ").Append(files.Count - MaxSummaryFiles).Append('.');

        return summary.ToString();
    }

    /// <summary>DESKTOP_TASK_CHANGES: десктоп помечает бинарник плейсхолдером вместо diff'а.</summary>
    private static bool IsBinary(FileDiff file) =>
        !string.IsNullOrEmpty(file.Diff)
        && string.Equals(file.Diff.Trim(), BinaryPlaceholder, StringComparison.Ordinal);

    private static string StatusWord(string status) => status switch
    {
        "added" => "добавлен",
        "deleted" => "удалён",
        _ => "изменён",
    };

    private static string FileCount(int count)
    {
        var mod100 = count % 100;
        var mod10 = count % 10;
        var word = mod10 == 1 && mod100 != 11
            ? "файл"
            : mod10 >= 2 && mod10 <= 4 && (mod100 < 12 || mod100 > 14)
                ? "файла"
                : "файлов";
        return $"{count} {word}";
    }

    /// <summary>
    /// Путь в сводке — одна строка без markdown-разметки: переводы строк и бэктики из имени файла не
    /// должны ломать список, а очень длинный путь не должен раздувать системный блок.
    /// </summary>
    private static string ShortPath(string path)
    {
        var flat = path.Trim()
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\t', ' ')
            .Replace('`', '\'');
        return flat.Length > MaxPathChars ? flat[..MaxPathChars] + "…" : flat;
    }

    /// <summary>
    /// BINARY_DOCUMENT_REPORT: у .docx/.xlsx/.pptx/.pdf нет текстового diff'а, и одна строка статуса
    /// не сообщала бы пользователю, что именно за файл изменён. Для документа пишем понятное пояснение
    /// (какой файл и в каком формате), для прочих бинарников — что diff недоступен.
    /// </summary>
    private static string? DocumentKind(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".docx" => "Word",
            ".xlsx" => "Excel",
            ".pptx" => "PowerPoint",
            ".pdf" => "PDF",
            ".doc" or ".xls" or ".ppt" => "Office",
            _ => null,
        };
}
