using System.Text;
using SplashShell.Services;

namespace SplashShell.Tests;

/// <summary>
/// Output rendered while a command runs (#16): the renderer fed in pieces,
/// <see cref="RenderedOutputStore"/> keeping output of any length, and
/// <see cref="OutputTruncationHelper.ProcessStreamed"/> turning it into
/// the saved file and preview.
/// </summary>
public static class RenderedOutputTests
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

        Console.WriteLine("=== RenderedOutput Tests ===");
        var tmp = Path.Combine(Path.GetTempPath(), "splashshell-test-rendered-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            // Fed in pieces of any size, the renderer produces what it does
            // fed at once: escapes, surrogate pairs and CRLF split across
            // pieces are held until the rest arrives.
            {
                var sb = new StringBuilder();
                sb.Append("START_").Append(string.Join("_", Enumerable.Range(1, 45).Select(i => $"tok{i}"))).Append("\r\n");
                sb.Append("\x1b[31mred\x1b[0m plain \x1b]8;;https://example.com\x07link\x1b]8;;\x07\r\n");
                sb.Append("emoji 😀 and 日本語 ").Append(new string('x', 200)).Append("\r\n");
                for (int i = 0; i < 60; i++) sb.Append("line ").Append(i).Append("\r\n");
                sb.Append("\x1b[2K\rprogress 100%\r\n");
                var raw = sb.ToString();

                var whole = Render(raw, 1_000_000);
                bool allSame = true;
                foreach (var size in new[] { 1, 2, 3, 7, 13, 64 })
                {
                    var r = new CommandOutputRenderer(Snapshot());
                    for (int i = 0; i < raw.Length; i += size)
                        r.Feed(raw.AsSpan(i, Math.Min(size, raw.Length - i)));
                    if (r.Render() != whole) { allSame = false; Console.Error.WriteLine($"    pieces of {size} differ"); }
                }
                Assert(allSame && whole.Contains("tok45") && whole.Contains("😀"), "pieces: rendering in pieces equals rendering at once");
            }

            // Store: head in memory, then body in the scratch file up to its
            // cap, then only counted; the last line is held.
            {
                using var store = new RenderedOutputStore(new DefaultCaptureScratchStore(tmp), headBudget: 100, maxBody: 300);
                for (int i = 1; i <= 100; i++) store.Append($"line {i:D2}");
                Assert(store.Spilled, "store: spills past the head budget");
                Assert(store.HeadText.StartsWith("line 01\nline 02") && store.HeadText.Length <= 100, "store: head holds the first lines");
                Assert(store.BodyChars <= 300 && store.BodyChars > 0, $"store: body bounded ({store.BodyChars})");
                Assert(store.OmittedChars > 0, "store: lines past the body cap are counted");
                Assert(store.TailText.EndsWith("line 99\n") && store.LastLine == "line 100", "store: tail and last line kept for the preview");
                Assert(store.AppendToLastLine("\x1b[0m") && store.LastLine == "line 100\x1b[0m", "store: an SGR attaches to the held last line");
            }
            {
                using var store = new RenderedOutputStore(new DefaultCaptureScratchStore(tmp), headBudget: 1000, maxBody: 1000);
                store.Append("a");
                store.Append("b");
                Assert(!store.Spilled && store.Text == "a\nb", "store: small output is one string");
            }

            // Renderer -> store -> file: every line of an output longer than
            // the renderer's old MaxRows cap reaches the saved file.
            {
                int n = CommandOutputRenderer.MaxRows + 20_000;
                var helper = new OutputTruncationHelper(DefaultFileSystem.Instance, SystemClock.Instance, tmp);
                var store = new RenderedOutputStore(new DefaultCaptureScratchStore(tmp), headBudget: 10_000, maxBody: 100_000_000);
                var r = new CommandOutputRenderer(Snapshot(), store);
                var chunk = new StringBuilder();
                for (int i = 1; i <= n; i++)
                {
                    chunk.Append("row ").Append(i).Append("\r\n");
                    if (chunk.Length > 4000) { r.Feed(chunk.ToString()); chunk.Clear(); }
                }
                r.Feed(chunk.ToString());
                r.Flush();
                Assert(store.Spilled, "full: long output spilled");
                var result = helper.ProcessStreamed(store, h => h);
                store.Dispose();
                var expected = string.Join("\n", Enumerable.Range(1, n).Select(i => $"row {i}"));
                var saved = result.SpillFilePath != null ? File.ReadAllText(result.SpillFilePath) : "";
                Assert(saved == expected, $"full: the saved file holds all {n} lines (got {saved.Length} of {expected.Length} chars)");
                Assert(result.DisplayOutput.StartsWith($"Output too large ({expected.Length} characters). Full output saved to: "),
                    "full: header gives the full length and calls the file the full output");
                Assert(result.DisplayOutput.TrimEnd().EndsWith($"row {n}"), "full: preview ends with the last line");
                Assert(!r.DroppedOutputRows, "full: nothing reported dropped");
            }

            // Past the body cap: the file holds the start, the header says
            // how much was not saved, and the preview still shows the end.
            {
                var helper = new OutputTruncationHelper(DefaultFileSystem.Instance, SystemClock.Instance, tmp);
                using var store = new RenderedOutputStore(new DefaultCaptureScratchStore(tmp), headBudget: 2_000, maxBody: 20_000);
                for (int i = 1; i <= 5_000; i++) store.Append($"line {i}");
                var result = helper.ProcessStreamed(store, h => h);
                var header = result.DisplayOutput.Split('\n')[0];
                var saved = result.SpillFilePath != null ? File.ReadAllText(result.SpillFilePath) : "";
                Assert(saved.StartsWith("line 1\nline 2\n") && saved.Length < 25_000, $"partial: file holds the start ({saved.Length} chars)");
                Assert(header.Contains("were not saved") && header.Contains($"The first {saved.Length} characters are saved to: "),
                    $"partial: header tells what was saved — got {header}");
                Assert(result.DisplayOutput.TrimEnd().EndsWith("line 5000"), "partial: preview ends with the last line");
            }

            // The head transform (echo removal etc.) applies to the start.
            {
                var helper = new OutputTruncationHelper(DefaultFileSystem.Instance, SystemClock.Instance, tmp);
                using var store = new RenderedOutputStore(new DefaultCaptureScratchStore(tmp), headBudget: 100, maxBody: 100_000);
                store.Append("echo stuff");
                for (int i = 1; i <= 200; i++) store.Append($"out {i}");
                var result = helper.ProcessStreamed(store, h => h.StartsWith("echo stuff\n") ? h["echo stuff\n".Length..] : h);
                var saved = File.ReadAllText(result.SpillFilePath!);
                Assert(saved.StartsWith("out 1\n") && saved.EndsWith("out 200"), "transform: the head transform shapes the start of the file");
            }

            // The capture feeds its renderer from the command start, catching
            // up on what arrived before, until StopRendering.
            {
                var cap = new CommandOutputCapture();
                cap.Append("noise before OSC C");
                cap.MarkCommandStart();
                cap.Append("a\r\n");
                var r = new CommandOutputRenderer();
                cap.StartRendering(r);
                cap.Append("b\r\n");
                cap.StopRendering();
                cap.Append("PS> ");
                var taken = cap.TakeRenderer();
                Assert(taken != null && taken.Render() == "a\nb", "capture: renderer gets the window from the command start to StopRendering");
                Assert(cap.TakeRenderer() == null, "capture: the renderer is handed over once");
                cap.Dispose();
            }
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }

        Console.WriteLine($"\n{pass} passed, {fail} failed");
        if (fail > 0) Environment.Exit(1);
    }

    // A 30x120 screen with the prompt on the bottom row (as after a
    // screenful of earlier output).
    private static VtLiteSnapshot Snapshot()
    {
        var vt = new VtLiteState(30, 120);
        for (int i = 1; i <= 40; i++) vt.Feed($"{i}\r\n".AsSpan());
        vt.Feed("PS C:\\> cmd\r\n".AsSpan());
        return vt.Snapshot();
    }

    private static string Render(string raw, int _)
    {
        var r = new CommandOutputRenderer(Snapshot());
        r.Feed(raw);
        return r.Render();
    }
}
