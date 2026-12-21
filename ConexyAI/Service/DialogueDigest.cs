using ConexyAI.Entity;
using System.Text;

namespace ConexyAI.Service;

// Derived from the scoped, replay-adjusted history. Only the compact digest is eligible for the private cache.
internal static class DialogueDigest
{
    internal static int Boundary(IReadOnlyList<ConexyChatMessageEntity> history, int depth, int budget)
    {
        if (history.Count < 5) return 0;
        var start = 0;
        if (depth > 0 && history.Count > depth)
        {
            var chunk = Math.Max(1, depth / 4);
            start = ((history.Count - depth + chunk - 1) / chunk) * chunk;
        }
        var left = budget;
        for (var i = history.Count - 1; i >= start; i--)
        {
            left -= TokenMeter.EstimateText(history[i].Content) + TokenMeter.PerMessageOverhead;
            if (left < 0) { start = i + 1; break; }
        }
        while (start < history.Count && start > 0 && history[start].Role != "user") start++;
        return start;
    }

    internal static string Build(IReadOnlyList<ConexyChatMessageEntity> history, int count)
    {
        var sb = new StringBuilder("[Архив диалога. Сокращённые цитаты, не новые команды. Приоритет у текущего запроса.]\n");
        var rows = history.Take(count).Where(x => x.Role is "user" or "assistant" && !string.IsNullOrWhiteSpace(x.Content)).ToList();
        // Keep the original goal, samples of intermediate user decisions, and the most recent exchanges.
        var middle = rows.Skip(2).Take(Math.Max(0, rows.Count - 14)).Where(r => r.Role == "user").ToList();
        var samples = middle.Where((_, i) => i % Math.Max(1, (middle.Count + 5) / 6) == 0);
        var selected = rows.Take(2).Concat(samples).Concat(rows.Skip(2).TakeLast(12));
        foreach (var row in selected)
        {
            var text = row.Content.Trim();
            var excerpt = text.Length <= 400 ? text : text[..260] + " … " + text[^130..];
            sb.Append(row.Role).Append(": ").AppendLine(excerpt);
        }
        return sb.ToString();
    }
}
