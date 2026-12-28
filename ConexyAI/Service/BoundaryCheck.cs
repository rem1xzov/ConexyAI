using System.Text.RegularExpressions;

namespace ConexyAI.Service;

// One extra diagnostic batch for constrained implementation tasks, plus one repair check.
internal sealed class BoundaryCheck
{
    // Domain-level invariants, independent of file names, APIs and concrete inputs.
    internal static string? Review(string prompt)
    {
        const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        if (Regex.IsMatch(prompt, @"воксел|voxel|полост|cavit|оболочк|exterior mesh", flags))
            return "Exterior voxel meshing requires a flood fill BEFORE triangulation. For bounded grids, BFS from a padded bounding box corner across empty neighbors using the specified connectivity. For each solid face emit only if its neighbor belongs to the visited exterior set. An occupancy check alone exposes enclosed voids. Verify winding by cross product.";
        if (Regex.IsMatch(prompt, @"периметр|perimeter|площадь|polygon|sweep.line|контур", flags))
            return "Geometry review: track covered sets, not just totals. For axis-aligned unions use ONE sweep. Between events accumulate area=length*dx and lateral perimeter=2*componentCount*dx. Sort starts before ends at ties. INSIDE the individual event loop do old=coveredLength; update(event); perimeter+=abs(coveredLength-old). Never collapse tied events: shifted coverage can have unchanged length. No second sweep.";
        return null;
    }

    internal const string Instructions =
        "Tests passed. Run ONE inline assertion via node -e or python -c, under 450 characters. " +
        "Use a tiny valid input and assert a simple invariant, never guess expected values. Print only EDGE_OK after the assertion. " +
        "No random loops, no files. Respect user restrictions. On mismatch verify the expectation before editing.";
    private bool closed;
    private bool passed, failed, editedSinceProbe;
    private int offers, attempts, batches;
    private int refusals;
    public bool StopRepeating => refusals >= 2;
    public bool Closed => closed;
    public bool Active => offers != 0 && !closed;
    public bool FinishBatch()
    {
        if (!Active) return false;
        batches++;
        if (!passed && !Exhausted && batches < 3 &&
            (failed && (batches == 1 || editedSinceProbe) || attempts == 0 && batches < 2)) return false;
        closed = true;
        return true;
    }

    public void RejectOversize()
    {
        if (Active) attempts++;
    }
    public bool Exhausted => attempts >= 2;

    private static bool Inline(string command) =>
        Regex.IsMatch(command, @"(?:^|&&|\|\||[;\n])\s*(?:node(?:\.exe)?\s+(?:-e|--eval)|python3?\s+-c)\s", RegexOptions.IgnoreCase);

    public bool Refuse(string command)
    {
        if (!Inline(command) || !(closed || Exhausted || attempts > 0 && !editedSinceProbe)) return false;
        refusals++;
        return true;
    }
    public static bool Applies(string prompt) => prompt.Length >= 220 &&
        Regex.IsMatch(prompt, @"\.(?:[cm]?js|py)\b", RegexOptions.IgnoreCase) &&
        Regex.IsMatch(prompt, @"\b(?:O\(|\d{3,}|1e\d|алгоритм\w*|сложност\w*|complexity|constraints|границ\w*)", RegexOptions.IgnoreCase) &&
        !Regex.IsMatch(prompt, @"(?:не запускай|не используй (?:shell|bash)|только (?:команду|node --test)|без (?:запуска|дополнительных проверок)|do not run|only run|no shell)", RegexOptions.IgnoreCase);

    public void Edited()
    {
        passed = false;
        editedSinceProbe = true;
        if (!closed) refusals = 0;
    }

    public void Observe(string command, bool success, string output)
    {
        if (closed || !Inline(command)) return;
        editedSinceProbe = false;
        attempts++;
        if (!Regex.IsMatch(command, @"\b(?:assert\w*|throw|deepStrictEqual|strictEqual|process\.exit)\b")) return;
        passed = success && Regex.IsMatch(output, @"(?m)^EDGE_OK(?:\s|$)");
        failed = !success;
    }

    public string? Offer(long tokens)
    {
        if (closed || Exhausted || passed || offers >= 2 || (offers > 0 && !failed) || tokens >= 48000) return null;
        offers++;
        return failed ? "Check the witness against the contract. If invalid, explain why and finish. Otherwise edit the implementation first, then rerun the corrected check once. Do not retry unchanged code."
            : Instructions;
    }

    public string? Note => failed ? "Дополнительная проверка завершилась ошибкой. Причина может быть и в самом тесте." :
        !passed && (offers > 0 || attempts > 0) ? "Отдельная проверка граничных случаев не подтверждена." : null;
}
