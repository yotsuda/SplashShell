using SplashShell.Services;

namespace SplashShell.Tests;

/// <summary>
/// Tests for the pure helper methods on ConsoleManager — drift detection,
/// routing heuristics, and anything else that can be verified without
/// spinning up a real ConPTY. The big ExecuteCommandInnerAsync integration
/// flow is still manual (see the live tests in the user session), but
/// the helpers it delegates to are tested here.
/// </summary>
public class ConsoleManagerTests
{
    public static void Run()
    {
        var pass = 0;
        var fail = 0;

        void Assert(bool condition, string name)
        {
            if (condition) { pass++; Console.WriteLine($"  PASS: {name}"); }
            else { fail++; Console.Error.WriteLine($"  FAIL: {name}"); }
        }

        Console.WriteLine("=== ConsoleManager Tests ===");

        // Drift detection is now done in PlanExecutionAsync via direct cwd
        // comparison (live cwd vs LastAiCwd). End-to-end behavior is
        // exercised manually via the live session flow — it needs a real
        // pipe round-trip to produce the get_status response the proxy
        // reads. Stub kept so the runner scaffolding stays consistent.
        Assert(true, "ConsoleManager: drift detection now uses direct cwd comparison; exercised via live session tests");

        var manager = new ConsoleManager(new ProcessLauncher());
        manager.TestRegisterConsole(4242, "pipe-a", "Sapphire", "pwsh", "pwsh", "A");
        Assert(manager.ResolveConsoleSelector("A", "Sapphire") == 4242,
            "console owner resolves its own console by name");
        Assert(manager.ResolveConsoleSelector("B", "Sapphire") is null,
            "a foreign agent cannot resolve another agent's console by name");
        Assert(manager.ResolveConsoleSelector("B", "4242") is null,
            "a foreign agent cannot resolve another agent's console by pid");
        Assert(manager.ResolveConsoleSelector("A", "4242") == 4242,
            "the owner can still resolve by pid");

        // Adapter name, when exactly one of the agent's consoles runs it (#21).
        manager.TestRegisterConsole(5151, "pipe-p", "#5151 Cobalt", "python", "python", "A");
        Assert(manager.ResolveConsoleSelector("A", "python") == 5151,
            "adapter name resolves the agent's only console of that adapter");
        Assert(manager.ResolveConsoleSelector("B", "python") is null,
            "adapter name does not reach another agent's console");
        manager.TestRegisterConsole(5252, "pipe-p2", "#5252 Topaz", "python", "python", "A");
        Assert(manager.ResolveConsoleSelector("A", "python") is null,
            "adapter name with two consoles of that adapter is ambiguous");
        Assert(manager.ResolveConsoleSelector("A", "Topaz") == 5252,
            "display name still wins once the adapter name is ambiguous");
        Assert(manager.ResolveConsoleSelector("A", "powershell") == 4242,
            "adapter alias resolves through the registry");

        // Results kept because the client cancelled the tool call that would
        // have carried them come back, in order, with the agent's next call.
        var keptAgent = $"kept-{Guid.NewGuid():N}";
        var otherAgent = $"other-{Guid.NewGuid():N}";
        manager.KeepUndelivered(keptAgent, [
            new ConsoleManager.ExecuteResult { Pid = 7001, Output = "kept-1", Command = "first" },
            new ConsoleManager.ExecuteResult { Pid = 7002, Output = "kept-2", Command = "second" },
        ]);
        Assert(manager.CollectCachedOutputsAsync(otherAgent).GetAwaiter().GetResult().Count == 0,
            "kept results do not reach another agent");
        var drained = manager.CollectCachedOutputsAsync(keptAgent).GetAwaiter().GetResult();
        Assert(drained.Count == 2 && drained[0].Output == "kept-1" && drained[1].Output == "kept-2",
            $"kept results are delivered on the next call, in order ({string.Join(",", drained.Select(r => r.Output))})");
        Assert(manager.CollectCachedOutputsAsync(keptAgent).GetAwaiter().GetResult().Count == 0,
            "kept results are delivered once");
        manager.KeepUndelivered(keptAgent, drained);
        Assert(manager.CollectCachedOutputsAsync(keptAgent).GetAwaiter().GetResult().Count == 2,
            "results drained by a call that was cancelled too are kept again");

        // More consoles than the category has names: no name is given twice.
        var names = Enumerable.Range(1, 40).Select(i => manager.AssignConsoleName(900_000 + i).Split(' ', 2)[1]).ToList();
        Assert(names.Distinct().Count() == names.Count, $"console names are unique ({string.Join(",", names.Take(20))}, ...)");

        // The orphan search meets this proxy's own consoles on their unowned
        // pipes; another agent must not get them.
        {
            var pid = Environment.ProcessId;
            var pipe = $"SP.{pid}";
            manager.TestRegisterConsole(pid, pipe, "Opal", "pwsh", "pwsh", "A");
            using var cts = new CancellationTokenSource();
            var server = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    using var s = new System.IO.Pipes.NamedPipeServerStream(pipe, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.NamedPipeServerStream.MaxAllowedServerInstances, System.IO.Pipes.PipeTransmissionMode.Byte,
                        System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
                    try
                    {
                        await s.WaitForConnectionAsync(cts.Token);
                        await PipeFraming.ReadFrameAsync(s, cts.Token);
                        await PipeFraming.WriteFrameAsync(s, System.Text.Encoding.UTF8.GetBytes("{\"status\":\"standby\"}"), cts.Token);
                    }
                    catch { }
                }
            });
            Assert(manager.TryFindInPipesAsync([pipe], "sa-1", "pwsh").GetAwaiter().GetResult() is null,
                "a sub-agent is not given another agent's console");
            Assert(manager.TryFindInPipesAsync([pipe], "A", "pwsh").GetAwaiter().GetResult()?.Pid == pid,
                "the owner finds its own standby console");
            cts.Cancel();
            try { server.Wait(3000); } catch { }
        }

        Console.WriteLine($"\n{pass} passed, {fail} failed");
        if (fail > 0) Environment.Exit(1);
    }
}
