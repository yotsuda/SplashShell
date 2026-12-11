using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using SplashShell.Services;

namespace SplashShell.Tests;

/// <summary>
/// #14: the pipe protocol's frame cap, the readiness probe, the bounded
/// cache drain, and what the unowned pipe serves (including claim).
/// </summary>
public static class PipeHardeningTests
{
    public static async Task Run()
    {
        var pass = 0;
        var fail = 0;
        void Assert(bool condition, string name)
        {
            if (condition) { pass++; Console.WriteLine($"  PASS: {name}"); }
            else { fail++; Console.Error.WriteLine($"  FAIL: {name}"); }
        }
        static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

        Console.WriteLine("=== PipeHardening Tests ===");

        // ---- Framing ----
        {
            var ms = new MemoryStream();
            await PipeFraming.WriteFrameAsync(ms, "{\"a\":1}"u8.ToArray(), CancellationToken.None);
            ms.Position = 0;
            var body = await PipeFraming.ReadFrameAsync(ms, CancellationToken.None);
            Assert(System.Text.Encoding.UTF8.GetString(body) == "{\"a\":1}", "frame: round trip");

            foreach (var len in new[] { 0, -1, int.MaxValue, PipeFraming.MaxFrameBytes + 1 })
            {
                var bad = new MemoryStream(BitConverter.GetBytes(len));
                bool refused = false;
                try { await PipeFraming.ReadFrameAsync(bad, CancellationToken.None); }
                catch (IOException) { refused = true; }
                Assert(refused && bad.Position == 4, $"frame: length {len} refused before reading a body");
            }

            var truncated = new MemoryStream();
            truncated.Write(BitConverter.GetBytes(100));
            truncated.Write(new byte[10]);
            truncated.Position = 0;
            bool threw = false;
            try { await PipeFraming.ReadFrameAsync(truncated, CancellationToken.None); }
            catch (IOException) { threw = true; }
            Assert(threw, "frame: a truncated body raises IOException");

            bool emptyRefused = false;
            try { await PipeFraming.WriteFrameAsync(new MemoryStream(), Array.Empty<byte>(), CancellationToken.None); }
            catch (InvalidOperationException) { emptyRefused = true; }
            Assert(emptyRefused, "frame: an empty frame is not sent");
        }

        // ---- Readiness probe ----
        async Task<(bool Ready, double Seconds)> Probe(Func<Stream, Task> serve, double timeoutSeconds)
        {
            // Short: on macOS the pipe is a socket under the long $TMPDIR, and
            // socket paths stop at 104 bytes.
            var name = "SP.pt." + Guid.NewGuid().ToString("N")[..8];
            using var cts = new CancellationTokenSource();
            var server = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    using var s = new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    try
                    {
                        await s.WaitForConnectionAsync(cts.Token);
                        await serve(s).WaitAsync(cts.Token);
                    }
                    catch { }
                }
            });
            var sw = Stopwatch.StartNew();
            bool ready;
            try { await ConsoleManager.WaitForPipeReadyAsync(name, TimeSpan.FromSeconds(timeoutSeconds)); ready = true; }
            catch (TimeoutException) { ready = false; }
            sw.Stop();
            cts.Cancel();
            try { await server.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            return (ready, sw.Elapsed.TotalSeconds);
        }
        async Task Reply(Stream s, string json)
        {
            await PipeFraming.ReadFrameAsync(s, CancellationToken.None);
            await PipeFraming.WriteFrameAsync(s, System.Text.Encoding.UTF8.GetBytes(json), CancellationToken.None);
        }
        {
            var silent = await Probe(s => Task.Delay(Timeout.Infinite), 1.0);
            Assert(!silent.Ready && silent.Seconds < 1.6, $"probe: a silent peer times out on time ({silent.Seconds:F2}s)");

            var garbage = await Probe(async s =>
            {
                await PipeFraming.ReadFrameAsync(s, CancellationToken.None);
                await s.WriteAsync(BitConverter.GetBytes(1000));
                await s.FlushAsync();
                await Task.Delay(Timeout.Infinite);
            }, 1.0);
            Assert(!garbage.Ready && garbage.Seconds < 1.6, $"probe: a bare length prefix is not ready ({garbage.Seconds:F2}s)");

            var wrong = await Probe(s => Reply(s, "{\"status\":\"busy\"}"), 1.0);
            Assert(!wrong.Ready && wrong.Seconds < 1.6, $"probe: status other than ok is not ready ({wrong.Seconds:F2}s)");

            var ok = await Probe(s => Reply(s, "{\"status\":\"ok\"}"), 3.0);
            Assert(ok.Ready && ok.Seconds < 2.0, $"probe: status ok is ready ({ok.Seconds:F2}s)");

            var tiny = await Probe(s => Task.Delay(Timeout.Infinite), 0.1);
            Assert(!tiny.Ready && tiny.Seconds < 0.4, $"probe: the retry pause respects a short deadline ({tiny.Seconds:F2}s)");
        }

        // ---- Cache drain within one frame ----
        {
            var worker = ConsoleWorkerTests.BuildDetachedWorker();
            for (int i = 0; i < 5; i++)
                worker.TestSeedCachedResult(new ConsoleWorker.CommandResult(
                    Output: $"entry {i} " + new string('x', 1000), ExitCode: 0, Cwd: null, Command: $"cmd{i}",
                    Duration: "0.1", StatusLine: $"status {i}", SpillFilePath: null));
            worker.CacheDrainBudgetBytes = 10_000;   // one entry per response

            var got = new List<string>();
            int responses = 0;
            bool sawMore = false;
            while (true)
            {
                var resp = worker.TestDrainCachedOutput();
                if (resp.GetProperty("status").GetString() != "ok") break;
                responses++;
                foreach (var e in resp.GetProperty("results").EnumerateArray())
                    got.Add(e.GetProperty("command").GetString()!);
                bool more = resp.TryGetProperty("more", out var m) && m.GetBoolean();
                sawMore |= more;
                if (!more) break;
                if (responses > 10) break;
            }
            Assert(sawMore && responses == 5, $"drain: over the budget the drain is split ({responses} responses)");
            Assert(string.Join(",", got) == "cmd0,cmd1,cmd2,cmd3,cmd4", $"drain: every entry comes back once, in order ({string.Join(",", got)})");
            Assert(worker.TestGetCachedResultCount() == 0, "drain: nothing left behind");

            var worker2 = ConsoleWorkerTests.BuildDetachedWorker();
            for (int i = 0; i < 3; i++)
                worker2.TestSeedCachedResult(new ConsoleWorker.CommandResult(
                    Output: "small", ExitCode: 0, Cwd: null, Command: $"c{i}", Duration: "0", StatusLine: "s", SpillFilePath: null));
            var all = worker2.TestDrainCachedOutput();
            Assert(all.GetProperty("results").GetArrayLength() == 3 && !all.GetProperty("more").GetBoolean(),
                "drain: within the budget everything comes in one response");
        }

        // ---- Unowned pipe and claim ----
        {
            var worker = ConsoleWorkerTests.BuildDetachedWorker();
            foreach (var type in new[] { "execute", "peek", "send_input", "get_cached_output", "set_title", "flip_to_cache" })
            {
                var resp = await worker.TestHandleRequestAsync(Json($"{{\"type\":\"{type}\"}}"), unowned: true);
                Assert(resp.TryGetProperty("error", out var err) && err.GetString()!.Contains("unowned pipe"),
                    $"unowned: '{type}' is refused");
            }
            var ping = await worker.TestHandleRequestAsync(Json("{\"type\":\"ping\"}"), unowned: true);
            Assert(ping.GetProperty("status").GetString() == "ok", "unowned: ping is served");
            var status = await worker.TestHandleRequestAsync(Json("{\"type\":\"get_status\"}"), unowned: true);
            Assert(status.TryGetProperty("status", out _) && !status.TryGetProperty("error", out _), "unowned: get_status is served");

            var claim = Json("{\"type\":\"claim\",\"proxy_pid\":4242,\"agent_id\":\"a1\"}");
            var whileOwned = await worker.TestHandleRequestAsync(claim, unowned: true);
            Assert(whileOwned.GetProperty("status").GetString() == "owned", "claim: a console held by a live proxy refuses");

            var awaited = worker.TestBeginAwaitingClaim();
            var onOwnedPipe = await worker.TestHandleRequestAsync(claim, unowned: false);
            Assert(onOwnedPipe.GetProperty("status").GetString() == "owned" && !awaited.IsCompleted,
                "claim: not accepted on an owned pipe");

            var first = await worker.TestHandleRequestAsync(claim, unowned: true);
            Assert(first.GetProperty("status").GetString() == "ok"
                && awaited.IsCompleted && awaited.Result == $"{ConsoleManager.PipePrefix}.4242.a1.{Environment.ProcessId}",
                "claim: accepted while waiting, ownership committed");
            var second = await worker.TestHandleRequestAsync(Json("{\"type\":\"claim\",\"proxy_pid\":777,\"agent_id\":\"b\"}"), unowned: true);
            Assert(second.GetProperty("status").GetString() == "owned", "claim: a second claimant loses");
        }

        // ---- Claim right after the proxy died ----
        {
            // A pid that is never alive: the old proxy is gone, but the
            // worker's monitor has not switched it to waiting yet.
            var worker = new ConsoleWorker("SP.unit-test", int.MaxValue - 3, "pwsh.exe",
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            var claim = Json("{\"type\":\"claim\",\"proxy_pid\":4242,\"agent_id\":\"a1\"}");
            var early = await worker.TestHandleRequestAsync(claim, unowned: true);
            Assert(early.GetProperty("status").GetString() == "retry", "claim: before the worker notices its proxy died, the claimant is asked to retry");
            var onOwnedPipe = await worker.TestHandleRequestAsync(claim, unowned: false);
            Assert(onOwnedPipe.GetProperty("status").GetString() == "owned", "claim: no retry on an owned pipe");

            var awaited = worker.TestBeginAwaitingClaim();
            var later = await worker.TestHandleRequestAsync(claim, unowned: true);
            Assert(later.GetProperty("status").GetString() == "ok" && awaited.IsCompleted, "claim: the retry is accepted once the worker waits");
        }

        Console.WriteLine($"\n{pass} passed, {fail} failed");
        if (fail > 0) Environment.Exit(1);
    }
}
