using System.Text.Json;
using ConexyAI.Contract;
using ConexyAI.Model;

namespace ConexyAI.Contract
{
    // ISLAND: добавлено 2026-12-10 — тело запроса генерации виджета островка.
    public record IslandWidgetRequest(string Prompt, JsonElement? Current = null, string? Model = null);
}

namespace ConexyAI.Service
{
    // ISLAND: добавлено 2026-12-10 — генерация JSON-спеки виджета островка через flash-модель.
    public interface IIslandWidgetService
    {
        Task<string> GenerateAsync(string prompt, string? currentJson, CancellationToken ct);
    }

    public class IslandWidgetService : IIslandWidgetService
    {
        private readonly IConexyLlmClient _llmClient;

        public IslandWidgetService(IConexyLlmClient llmClient)
        {
            _llmClient = llmClient;
        }

        public async Task<string> GenerateAsync(string prompt, string? currentJson, CancellationToken ct)
        {
            // ISLAND: строгий JSON-режим — только спеку виджета, без Markdown, ``` и HTML.
            var system = Prompts.PromptFragments.IslandWidgets + "\n\n" +
                "Ты генерируешь ТОЛЬКО валидный JSON виджета островка по схеме. " +
                "Верни ровно один JSON-объект, без пояснений, без Markdown-обёртки, без ```. " +
                "Поля: id (уникальный), name (1–2 слова), icon (из списка), tiles/rows/… по смыслу просьбы, source — исходный промпт. " +
                "Если просьба про музыку/плеер/переключение треков — обязательно tiles с media-кнопками prev/playpause/next/volup/voldown и url на сервис. " +
                "Никаких HTML.";

            var user = "Промпт пользователя: " + prompt;
            if (!string.IsNullOrWhiteSpace(currentJson))
                user += "\nТекущий виджет (обнови его, сохрани id): " + currentJson;

            var messages = new List<ChatMessage>
            {
                new("system", system),
                new("user", user),
            };

            var result = await _llmClient.SendChatAsync(
                ConexyModelType.ConexyV1Flash, messages, new List<object>(), reasoningEffort: null, taskId: null, ct);

            var json = ExtractJson(result.Message.Text);
            if (json is null)
                throw new InvalidOperationException("не удалось распарсить JSON виджета");

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("name", out var name)
                || name.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException("не удалось распарсить JSON виджета");

            return root.GetRawText();
        }

        // ISLAND: срезаем обёртку ```json … ``` (если есть) и берём от первой '{' до последней '}'.
        private static string? ExtractJson(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var trimmed = text.Trim();
            var start = trimmed.IndexOf('{');
            var end = trimmed.LastIndexOf('}');
            if (start < 0 || end < 0 || end <= start) return null;
            return trimmed.Substring(start, end - start + 1);
        }
    }
}
