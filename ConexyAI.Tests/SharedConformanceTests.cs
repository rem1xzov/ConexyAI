using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

// SHARED_CODE: ConexyAI.Shared is the single implementation of the patch/timeout logic used by both the
// server and the desktop client. These are conformance tests for that one implementation: a patch produced
// by the generator side (Create, formerly desktop-only) must parse and apply through the parser side
// (Parse/Apply, formerly server-only), and malformed or drifted patches must fail loudly instead of
// silently changing a file.
internal static class SharedConformanceTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("shared UnifiedDiff: a generated patch round-trips through Parse and Apply", GeneratedPatchRoundTripsAsync);
        TestRegistry.Add("shared UnifiedDiff: malformed headers and drifted hunks are rejected, not silently applied", MalformedAndDriftedHunksAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static Task GeneratedPatchRoundTripsAsync()
    {
        // Modification: two changes far enough apart that Create emits two hunks.
        var oldText = string.Join("\n", Enumerable.Range(1, 20).Select(i => $"line{i}")) + "\n";
        var newText = oldText
            .Replace("line2\n", "LINE2\n", StringComparison.Ordinal)
            .Replace("line18\n", "LINE18\n", StringComparison.Ordinal);
        Assert(newText != oldText, "the fixture must actually change two lines");

        var patch = UnifiedDiff.Create(oldText, newText, "f.txt");
        Assert(patch.Contains("--- a/f.txt\n+++ b/f.txt\n", StringComparison.Ordinal),
            "the generator emits the file headers: " + patch);

        var files = UnifiedDiff.Parse(patch, null, out var error);
        Assert(error is null && files.Count == 1 && files[0].Path == "f.txt",
            "the generated patch parses back to the same path");
        Assert(files[0].Hunks.Count == 2, $"two distant changes must produce two hunks, got {files[0].Hunks.Count}");

        var applied = UnifiedDiff.Apply(oldText, files[0]);
        Assert(applied.Success && applied.Text == newText,
            "applying the generated patch reproduces the new text: " + applied.Text);
        Assert(applied.Applied == 2, $"both hunks must be applied, got {applied.Applied}");

        // A new file: the generator writes /dev/null as the old side, the parser marks the file as new.
        var created = UnifiedDiff.Parse(UnifiedDiff.Create(null, "hi\nthere\n", "new.txt"), null, out var createError);
        Assert(createError is null && created.Count == 1 && created[0].IsNew && created[0].Path == "new.txt",
            "a created file round-trips through /dev/null");
        var createdText = UnifiedDiff.Apply(string.Empty, created[0]);
        Assert(createdText.Success && createdText.Text == "hi\nthere\n",
            "the created file content is rebuilt: " + createdText.Text);

        // A deleted file: only the flag matters — the editor deletes the file instead of writing the text.
        var deleted = UnifiedDiff.Parse(UnifiedDiff.Create("bye\n", null, "gone.txt"), null, out var deleteError);
        Assert(deleteError is null && deleted.Count == 1 && deleted[0].IsDelete && deleted[0].Path == "gone.txt",
            "a deleted file is marked by /dev/null on the new side");

        // No changes: the generator returns an empty patch (the desktop turn_diff relies on that).
        Assert(UnifiedDiff.Create("same\n", "same\n", "x.txt") == string.Empty, "equal texts produce no patch");
        return Task.CompletedTask;
    }

    private static Task MalformedAndDriftedHunksAsync()
    {
        var malformed = UnifiedDiff.Parse("--- a/f\n+++ b/f\n@@ -1 +x @@\n-a\n+b\n", null, out var malformedError);
        Assert(malformedError is not null && malformedError.Contains("Invalid hunk header", StringComparison.Ordinal),
            "a malformed hunk header is reported: " + malformedError);

        var empty = UnifiedDiff.Parse(string.Empty, null, out var emptyError);
        Assert(empty.Count == 0 && emptyError is not null && emptyError.Contains("No file headers", StringComparison.Ordinal),
            "an empty patch is reported: " + emptyError);

        var headerOnly = UnifiedDiff.Parse("--- a/f\n+++ b/f\n", null, out var headerError);
        Assert(headerError is not null && headerError.Contains("no hunks", StringComparison.Ordinal),
            "file headers without hunks are reported: " + headerError);

        // A hunk that does not match the file must fail and must not return text to write.
        var patch = UnifiedDiff.Create("one\ntwo\nthree\n", "one\nTWO\nthree\n", "f.txt");
        var file = UnifiedDiff.Parse(patch, null, out _)[0];
        var drifted = UnifiedDiff.Apply("xxx\nyyy\nzzz\n", file);
        Assert(!drifted.Success && drifted.Text is null && drifted.Applied == 0, "a drifted hunk is rejected");
        Assert(drifted.Error is not null && drifted.Error.Contains("does not match 'f.txt'", StringComparison.Ordinal),
            "the mismatch error names the file: " + drifted.Error);

        // Two hunks, the second one drifted: apply reports progress and still returns no text.
        var oldText = string.Join("\n", Enumerable.Range(1, 20).Select(i => $"line{i}")) + "\n";
        var newText = oldText
            .Replace("line2\n", "LINE2\n", StringComparison.Ordinal)
            .Replace("line18\n", "LINE18\n", StringComparison.Ordinal);
        var twoHunks = UnifiedDiff.Parse(UnifiedDiff.Create(oldText, newText, "f.txt"), null, out _)[0];
        var damaged = oldText.Replace("line18", "LINE18", StringComparison.Ordinal);
        var partial = UnifiedDiff.Apply(damaged, twoHunks);
        Assert(!partial.Success && partial.Text is null && partial.Applied == 1,
            $"the first hunk applies, the drifted second one stops the patch (applied={partial.Applied})");
        return Task.CompletedTask;
    }
}
