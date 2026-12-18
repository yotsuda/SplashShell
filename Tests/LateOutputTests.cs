using System.Text.RegularExpressions;
using SplashShell.Services;

namespace SplashShell.Tests;

/// <summary>
/// Windows 10's ConPTY passes OSC 633 on at once but paints text on its
/// next frame, so a command's output can come after OSC D and OSC A
/// (#20, #21). These replay the byte orders from those reports through
/// the read loop's order of calls and the worker's finalize steps.
/// </summary>
public static class LateOutputTests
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

        Console.WriteLine("=== Late output (Windows 10 ConPTY) Tests ===");

        const string Pwsh = "\x1b]633;A\x07PS C:\\TMP> ";
        const string Echo = "\x1b[97m1\x1b[m \x1b[90m+\x1b[m \x1b[97m1";

        // #20, the order of a good run: C, output, D, A, prompt.
        var r = Replay("1 + 1", "osc_boundaries", Pwsh,
            "\x1b]633;B\x07" + Echo + "\r\n\x1b[?25h",
            "\x1b]633;C\x07\x1b[m2\r\n",
            "\x1b]633;D;0\x07\x1b]633;A\x07PS C:\\TMP> ");
        Assert(r == "2", $"pwsh in order: output, prompt cut (got '{r}')");

        // #20 failure 1: the echo and the output come after C; the output after A.
        r = Replay("1 + 1", "osc_boundaries", Pwsh,
            "\x1b]633;B\x07\x1b]633;C\x07" + Echo + "\r\n\x1b[?25h",
            "\x1b]633;D;0\x07\x1b]633;A\x07\x1b[m2\x1b[10X\r\nPS C:\\TMP> ");
        Assert(r == "2", $"pwsh: output after A is kept, echo after C dropped (got '{r}')");

        // #20 failure 2: C, D and A together, then the whole line repainted.
        r = Replay("1 + 1", "osc_boundaries", Pwsh,
            "\x1b]633;B\x07\x1b]633;C\x07\x1b]633;D;0\x07\x1b]633;A\x07\rPS C:\\TMP> " + Echo + "\x1b[m\r\n2\x1b[15X\r\nPS C:\\TMP> ");
        Assert(r == "2", $"pwsh: repainted prompt and echo dropped (got '{r}')");

        // A bare value that equals its command: the echo came before C, so
        // the output line is not taken for an echo.
        r = Replay("42", "osc_boundaries", Pwsh,
            "\x1b]633;B\x07\x1b[97m42\r\n",
            "\x1b]633;C\x07",
            "\x1b]633;D;0\x07\x1b]633;A\x07\x1b[m42\r\nPS C:\\TMP> ");
        Assert(r == "42", $"pwsh: output equal to the command survives (got '{r}')");

        // #21 python: no C; D and A before the output.
        r = Replay("print(\"MARKER42\")", "deterministic_byte_match", "\x1b]633;A\x07>>> ",
            "print(\"MARKER42\")\r\n",
            "\x1b[25l\x1b]633;D;0\x07\x1b]633;A\x07MARKER42\r\n>>> \x1b[?25h");
        Assert(r == "MARKER42", $"python: output after A (got '{r}')");

        // #21 cmd: D and A before the output.
        r = Replay("echo PROBE-CMD", "deterministic_byte_match", "\x1b]633;A\aC:\\TMP>",
            "echo PROBE-CMD\r\n",
            "\x1b]633;D;0\x1b\\\x1b]633;A\x1b\\PROBE-CMD\r\n\x1b[9X\r\nC:\\TMP>");
        Assert(r == "PROBE-CMD", $"cmd: output after A (got '{r}')");

        // cmd since v0.16.1: the command goes inside the exit-code line
        // (CmdExitCodeLine), and the console echoes that line, not the command.
        const string CmdMarks = "\x1b]633;P;Cwd=C:\\TMP\x1b\\\x1b]633;D;0\x1b\\\x1b]633;A\x1b\\";
        var cmdLine = ConsoleWorker.CmdExitCodeLine("echo PROBE-CMD");
        r = ReplaySent("echo PROBE-CMD", cmdLine + "\r", "deterministic_byte_match", "\x1b]633;A\x1b\\C:\\TMP>",
            cmdLine + "\r\n",
            CmdMarks + "PROBE-CMD\r\n\x1b[9X\r\nC:\\TMP>");
        Assert(r == "PROBE-CMD", $"cmd exit-code line: output after A, the line's echo dropped (got '{r}')");

        // The same, with the echoed line painted late too, after A.
        r = ReplaySent("echo PROBE-CMD", cmdLine + "\r", "deterministic_byte_match", "\x1b]633;A\x1b\\C:\\TMP>",
            CmdMarks + cmdLine + "\r\nPROBE-CMD\r\n\x1b[9X\r\nC:\\TMP>");
        Assert(r == "PROBE-CMD", $"cmd exit-code line: echo and output both after A (got '{r}')");

        // A command with no output: nothing but the prompt came after A.
        var exitLine = ConsoleWorker.CmdExitCodeLine("cmd /c exit 3");
        r = ReplaySent("cmd /c exit 3", exitLine + "\r", "deterministic_byte_match", "\x1b]633;A\x1b\\C:\\TMP>",
            exitLine + "\r\n",
            "\x1b]633;P;Cwd=C:\\TMP\x1b\\\x1b]633;D;3\x1b\\\x1b]633;A\x1b\\\r\nC:\\TMP>");
        Assert(r == "", $"cmd exit-code line: no output stays empty (got '{r}')");

        // Helper pieces on their own.
        Assert(ConsoleWorker.LastLinePlain("2\n\x1b[32mPS C:\\>\x1b[0m \n\n") == "PS C:\\>", "LastLinePlain: last non-blank line, no colors");
        Assert(ConsoleWorker.TrimLateOutput("a\nb", "PS C:\\>", null) == "a\nb", "TrimLateOutput: no prompt at the end, nothing cut");

        Console.WriteLine($"  {pass} passed, {fail} failed");
        if (fail > 0) Environment.ExitCode = 1;
    }

    /// <summary>
    /// Feed <paramref name="chunks"/> the way the worker's read loop does
    /// (OSC events interleaved with text, a baseline at OSC C), with
    /// <see cref="CommandTracker.OutputMayFollowPrompt"/> on, then finish
    /// as FinalizeSnapshotAsync does. Returns the output without colors.
    /// </summary>
    private static string Replay(string command, string echoStrategy, string firstPrompt, params string[] chunks)
        => ReplaySent(command, command + "\r", echoStrategy, firstPrompt, chunks);

    /// <summary>
    /// <see cref="Replay"/> for a command sent as other bytes than its text,
    /// such as cmd's line in <see cref="ConsoleWorker.CmdExitCodeLine"/>.
    /// </summary>
    private static string ReplaySent(string command, string ptyPayload, string echoStrategy, string firstPrompt, params string[] chunks)
    {
        var tracker = new CommandTracker { OutputMayFollowPrompt = true };
        var vt = new VtLiteState(30, 120);
        var parser = new OscParser();

        void Feed(string chunk)
        {
            var result = parser.Parse(chunk);
            int last = 0;
            void Text(string s)
            {
                if (tracker.WantsFallbackBaseline) tracker.SetCapturedBaseline(vt.Snapshot());
                vt.Feed(s.AsSpan());
                tracker.FeedOutput(s);
            }
            foreach (var evt in result.Events)
            {
                if (evt.TextOffset > last) Text(result.Cleaned[last..evt.TextOffset]);
                last = evt.TextOffset;
                if (evt.Type == OscParser.OscEventType.CommandExecuted)
                    tracker.SetCapturedBaseline(vt.Snapshot());
                tracker.HandleEvent(evt);
            }
            if (last < result.Cleaned.Length) Text(result.Cleaned[last..]);
        }

        Feed(firstPrompt);
        var task = tracker.RegisterCommand(new CommandTracker.CommandRegistration(
            CommandText: command,
            PtyPayload: ptyPayload,
            InputEchoLineEnding: "\r",
            InputEchoStrategy: echoStrategy,
            ShellFamily: null,
            DisplayName: null,
            PostPromptSettleMs: 0,
            TimeoutMs: 30_000));
        if (echoStrategy != "osc_boundaries") tracker.SkipCommandStartMarker();
        foreach (var c in chunks) Feed(c);

        if (!task.IsCompletedSuccessfully) return "<no snapshot>";
        var s = task.Result;
        tracker.DetachSettlingCapture(s.Capture);

        string text;
        var renderer = s.Capture.TakeRenderer();
        if (renderer?.Sink is RenderedOutputStore store)
        {
            renderer.Flush();
            text = CommandOutputFinalizer.PostProcess(store.Text);
            store.Dispose();
        }
        else
            text = CommandOutputFinalizer.Clean(s.Capture, s.CommandStart, s.Capture.Length, s.VtBaseline);

        var prompt = ConsoleWorker.LastLinePlain(
            CommandOutputFinalizer.Clean(s.Capture, s.PromptStartOffset!.Value, s.Capture.Length));
        bool dropEcho = s.InputEchoStrategy is null or "osc_boundaries" or "none"
            && !ConsoleWorker.EchoedBefore(s.Capture, s.CommandStart, s.Command);
        text = ConsoleWorker.TrimLateOutput(text, prompt, dropEcho ? s.Command : null);
        if (s.InputEchoStrategy == "deterministic_byte_match")
            text = EchoStripper.Strip(text, CommandOutputFinalizer.ReplaceTempfilePaths(s.PtyPayloadBaseline), s.InputEchoLineEnding);
        s.Capture.Dispose();
        return Regex.Replace(text, @"\x1b\[[\d;]*m", "").Trim();
    }
}
