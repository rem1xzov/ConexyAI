using System.Runtime.CompilerServices;
using ConexyAI.Service;

internal static class BoundaryCheckTests
{
    [ModuleInitializer]
    internal static void Register() =>
        TestRegistry.Add("harness: boundary checks need execution and expire on edits", Run);

    private static Task Run()
    {
        var prompt = "Implement f in mod.js for 1000 inputs " + new string('a', 240);
        if (!BoundaryCheck.Applies(prompt) || BoundaryCheck.Applies(prompt + " do not run commands"))
            throw new Exception("Scope");
        if (BoundaryCheck.Review("voxel mesh") == null || BoundaryCheck.Review("perimeter") == null ||
            BoundaryCheck.Review("format an email") != null) throw new Exception("Review routing");
        var silent = new BoundaryCheck();
        silent.Observe("node -e 'assert(x)'", true, "no assertions ran");
        if (silent.Note == null) throw new Exception("Silent probe counted");
        var budget = new BoundaryCheck();
        if (budget.FinishBatch() || budget.Offer(1000) == null || budget.FinishBatch() ||
            !budget.FinishBatch() || budget.FinishBatch() || budget.Active || budget.Offer(1000) != null) throw new Exception("Batch cap");
        var malformed = new BoundaryCheck();
        malformed.Offer(10);
        malformed.RejectOversize();
        if (!malformed.FinishBatch() || malformed.Active || !malformed.Refuse("node -e 'assert(0)'") ||
            malformed.Refuse("node --test")) throw new Exception("Repeated malformed check");
        if (malformed.StopRepeating || !malformed.Refuse("node -e 'assert(1)'") || !malformed.StopRepeating)
            throw new Exception("Repeated rejection did not stop");
        var gate = new BoundaryCheck();
        gate.Observe("node --test", true, "");
        if (gate.Offer(1000) == null || gate.Offer(1100) != null) throw new Exception("Offer budget");
        gate.Observe("node -e 'assert(x)'", false, "error");
        if (gate.Offer(1500) == null || gate.Offer(1600) != null || gate.Note == null)
            throw new Exception("Repair budget");
        if (!gate.Refuse("node -e 'assert(x)'")) throw new Exception("Repeated probe");
        gate.Edited();
        if (gate.Refuse("node -e 'assert(x)'")) throw new Exception("Repair blocked");
        gate.Observe("node --test && node -e 'assert(x)'", true, "EDGE_OK");
        if (!gate.Refuse("node -e 'console.log(0)'") || gate.Refuse("node --test")) throw new Exception("Execution limit");
        if (gate.Note != null) throw new Exception("Successful check");
        gate.Edited();
        if (gate.Note == null || new BoundaryCheck().Offer(70000) != null) throw new Exception("Stale check or budget");
        return Task.CompletedTask;
    }
}
