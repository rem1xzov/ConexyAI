using System.Runtime.CompilerServices;
using ConexyAI.Service;

internal static class RepairRecoveryTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("harness: repair recovery protects external edits and bounds retries", Run);
    }

    private static Task Run()
    {
        foreach (var external in new[] { false, true })
        {
            var dir = Directory.CreateTempSubdirectory();
            try
            {
                var root = dir.FullName;
                var path = Path.Combine(root, "main.js");
                var recovery = new RepairRecovery();
                void Edit(string text)
                {
                    recovery.BeforeEdit(root, "main.js");
                    File.WriteAllText(path, text);
                    recovery.Edited();
                }
                string? Fail(int n) => recovery.Check(root, "test", false, $"fail {n} duration {Guid.NewGuid()}");
                Edit("first");
                Fail(3);
                Edit("best");
                Fail(1);
                Fail(1);
                Edit("bad");
                Fail(2);
                if (recovery.Diagnose) throw new Exception("Premature recovery");
                Edit("worse");
                if (external) File.WriteAllText(path, "user");
                Fail(3);
                if (!recovery.Diagnose || File.ReadAllText(path) != (external ? "user" : "best"))
                    throw new Exception("Wrong checkpoint");
                recovery.Inspected();
                Edit("retry");
                Fail(1);
                Edit("retry2");
                Fail(1);
                if (!recovery.Exhausted) throw new Exception("Unbounded retries");
                recovery.Check(root, "test", true, "");
                if (recovery.Exhausted || recovery.Diagnose) throw new Exception("Green did not reset");
                if (!external)
                {
                    Edit("broken");
                    Fail(1);
                    for (int i = 0; i < 2; i++)
                    {
                        Edit("A"); Edit("B"); Edit("A");
                        if (recovery.Diagnose || recovery.Exhausted) throw new Exception("Premature cycle");
                        Edit("B");
                        if (i == 0 && !recovery.Diagnose) throw new Exception("Cycle missed");
                        recovery.Inspected();
                    }
                    if (!recovery.Exhausted) throw new Exception("Cycle unbounded");
                }
            }
            finally { dir.Delete(true); }
        }
        return Task.CompletedTask;
    }
}
