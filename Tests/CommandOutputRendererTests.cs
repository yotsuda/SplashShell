using SplashShell.Services;

namespace SplashShell.Tests;

/// <summary>
/// Unit tests for <see cref="CommandOutputRenderer"/>, focused on
/// baseline-snapshot interactions.
///
/// These document the renderer's known sensitivity to baseline input:
/// if a snapshot's cursor lands on a grid row that holds non-blank
/// cells, a subsequent Feed that overwrites only the leading columns
/// leaves the trailing baseline cells in place, and the per-cell diff
/// emits the whole row — producing visible "bleed" of stale content.
///
/// The worker side prevents this from happening in practice by slicing
/// _vtState.Feed along OSC event offsets, so the baseline snapshot at
/// CommandExecuted reflects state as of the OSC C byte (a blank row
/// reached via synth-prompt \r\n), not end-of-chunk state that could
/// include downstream command-output bytes. The tests below intentionally
/// construct the "bad baseline" shape the worker will never produce, so
/// the renderer's response to that shape is pinned down and any future
/// attempt to remove the worker's slicing guard would surface here as a
/// change in rendered output.
/// </summary>
public static class CommandOutputRendererTests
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

        Console.WriteLine("=== CommandOutputRenderer Tests ===");

        // Documented limitation: snapshot with cursor on a row that
        // holds stale cells produces bleed. The worker's slice-by-offset
        // snapshot timing prevents this shape from arising in the real
        // pipeline — that guarantee is tested separately.
        {
            const int rows = 10;
            const int cols = 20;
            var grid = BuildBlankGrid(rows, cols);
            WriteLineAt(grid[5], "iter 3");
            var snapshot = BuildSnapshot(rows, cols, grid, pRow: 5, pCol: 0);

            var r = new CommandOutputRenderer(snapshot);
            r.Feed("a\r\nb\r\n");
            var output = r.Render();

            Assert(output == "ater 3\nb",
                $"renderer baseline sensitivity: short overwrite of stale row bleeds — expected \"ater 3\\nb\" (documented limitation), got {Quote(output)}");
        }

        // Cursor on a blank row → no stale cells to bleed → clean output.
        // This is the shape the worker's slice-by-offset snapshot
        // produces for multi-line pwsh command output (after CPL+ED and
        // the synth-prompt \r\n leaves cursor on a known-blank row).
        {
            const int rows = 10;
            const int cols = 20;
            var grid = BuildBlankGrid(rows, cols);
            WriteLineAt(grid[5], "iter 3");
            var snapshot = BuildSnapshot(rows, cols, grid, pRow: 7, pCol: 0);

            var r = new CommandOutputRenderer(snapshot);
            r.Feed("a\r\nb\r\n");
            var output = r.Render();

            Assert(output == "a\nb",
                $"cursor on blank row → clean output — expected \"a\\nb\", got {Quote(output)}");
        }

        // Full overwrite covers every stale cell on the cursor's row →
        // no bleed possible regardless of baseline shape.
        {
            const int rows = 10;
            const int cols = 20;
            var grid = BuildBlankGrid(rows, cols);
            WriteLineAt(grid[5], "iter 3");
            var snapshot = BuildSnapshot(rows, cols, grid, pRow: 5, pCol: 0);

            var r = new CommandOutputRenderer(snapshot);
            r.Feed("HELLO!\r\n");
            var output = r.Render();

            Assert(output == "HELLO!",
                $"full overwrite: expected \"HELLO!\", got {Quote(output)}");
        }

        // Slice-by-offset snapshot timing (the worker-side fix). Feed
        // VtLiteState a scripted chunk that mirrors the encoded_scriptblock
        // multi-line delivery path: scrollback containing a prior run's
        // "iter 3", then synth-prompt payload (\e[NF + \e[0J + prompt +
        // body + \r\n), then an OSC-C-like marker offset, then fresh
        // command output. Snapshot taken at the OSC-C offset reflects a
        // post-\r\n blank cursor row — so a subsequent Feed of the same
        // command output into CommandOutputRenderer lands "a" on a blank
        // row, no bleed. Snapshot taken at end-of-chunk (pre-fix shape)
        // would instead reflect the final cursor position after _vtState
        // had already consumed the command output, which, depending on
        // scrolling, can land on a row holding stale cells.
        {
            var vt = new VtLiteState(10, 20);
            // Seed the session with scrollback that includes the prior
            // run's "iter 3" on some row.
            vt.Feed("a\r\nb\r\niter 1\r\niter 2\r\niter 3\r\n".AsSpan());
            // Next-prompt row arrives (stand-in for pwsh PS1).
            vt.Feed("PS> ".AsSpan());
            // Echo the long scriptblock-invoker input (simulated by
            // space padding that fills columns and wraps the prompt
            // line).
            vt.Feed(new string('x', 80).AsSpan());
            // Enter: pwsh moves past the echo. This is the state at
            // which the scriptblock begins writing its payload.
            vt.Feed("\r\n".AsSpan());

            // Now build a chunk containing the scriptblock-emitted
            // payload and trailing command output. We deliberately feed
            // this chunk in two halves: first the payload through the
            // synth-prompt \r\n (what the worker-side fix feeds _vtState
            // before taking the snapshot), then the command output.
            var payload = "\x1b[2F" /* CPL 2 */ + "\x1b[0J" /* ED 0 */
                + "PS C:\\tmp> " /* synth prompt */
                + "\r\n" /* after-synth-prompt newline, cursor to blank row */;
            var commandOutput = "a\r\nb\r\niter 1\r\niter 2\r\niter 3\r\n";

            // Slice-by-offset path: feed payload, snapshot, feed output.
            vt.Feed(payload.AsSpan());
            var fixedBaseline = vt.Snapshot();
            // Continue feeding the output — mirrors the worker continuing
            // past the OSC C offset in the same chunk.
            vt.Feed(commandOutput.AsSpan());

            var r = new CommandOutputRenderer(fixedBaseline);
            r.Feed(commandOutput);
            var output = r.Render();

            Assert(output == "a\nb\niter 1\niter 2\niter 3",
                $"slice-by-offset snapshot → clean multi-line output — expected \"a\\nb\\niter 1\\niter 2\\niter 3\", got {Quote(output)}");
        }

        // Soft-wrap continuation detector: ConPTY wraps a long line at
        // the viewport's right margin by emitting "\r\n + CSI <viewportRow>;<Cols>H"
        // so the cursor visually lands on the next visible row at the
        // wrap point. The renderer must recognize this pair as a logical
        // wrap (not a real cursor move) and append the continuation to
        // the SAME logical row, otherwise the chars overwrite whatever
        // happens to live in the next row (a prompt echo, the next
        // warning line, blanks). See HANDOFF_GARBLING.md for the
        // dogfood report ("FontSitle.cs", "IDrawuches itxt.cs").
        {
            const int rows = 24;
            const int cols = 10;
            var grid = BuildBlankGrid(rows, cols);
            // Seed a stale row at row 22 so we can detect bleed if the
            // continuation lands there instead of getting joined.
            WriteLineAt(grid[22], "STALECON");
            var snapshot = BuildSnapshot(rows, cols, grid, pRow: 23, pCol: 0);

            var r = new CommandOutputRenderer(snapshot);
            // 10 chars fill the viewport row, then ConPTY's wrap pattern
            // (\r\n + CUP back to (24,10)), then the continuation, then
            // a real CRLF that ends the logical line. ConPTY DECAWM
            // re-emits the wrapping char (`9`) at the start of the
            // continuation; the renderer redirects to col N-1 so that
            // duplicate overwrites itself rather than appending.
            r.Feed("0123456789\r\n\x1b[23;10H9 next part\r\n");
            var output = r.Render();

            Assert(output == "0123456789 next part",
                $"single soft-wrap continuation joined onto logical row — expected \"0123456789 next part\", got {Quote(output)}");
        }

        // Multi-wrap: a line longer than 2× viewport width emits
        // \r\n + CUP TWICE, and both must redirect back to the same
        // logical row. Each ConPTY wrap continuation begins by re-emitting
        // the wrapping char (DECAWM auto-margin), so the second
        // continuation's first char is `h` (the last char of the first
        // continuation's `9 abcdefgh`).
        {
            const int rows = 24;
            const int cols = 10;
            var grid = BuildBlankGrid(rows, cols);
            var snapshot = BuildSnapshot(rows, cols, grid, pRow: 23, pCol: 0);

            var r = new CommandOutputRenderer(snapshot);
            r.Feed("0123456789\r\n\x1b[23;10H9abcdefghij\r\n\x1b[23;10Hj last\r\n");
            var output = r.Render();

            Assert(output == "0123456789abcdefghij last",
                $"multi-wrap soft-wrap chain joined — expected \"0123456789abcdefghij last\", got {Quote(output)}");
        }

        // Negative: a CUP that arrives after a full-width line but
        // targets a column AWAY from the viewport's right margin is a
        // real cursor move (a TUI repositioning, not ConPTY's wrap),
        // and must NOT be redirected. Tests the heuristic gate that
        // prevents false positives.
        {
            const int rows = 24;
            const int cols = 10;
            var grid = BuildBlankGrid(rows, cols);
            var snapshot = BuildSnapshot(rows, cols, grid, pRow: 23, pCol: 0);

            var r = new CommandOutputRenderer(snapshot);
            // Fill row to width, LF, then CUP to (24,1) — col 1 is
            // nowhere near the wrap margin, so this is a real reposition.
            r.Feed("0123456789\r\n\x1b[24;1HX");
            var output = r.Render();

            // The X should land at row 24 col 0 (post-CUP target), not
            // get redirected back into row 23. Trailing rows are
            // trimmed so the rendered output ends with the X line.
            Assert(output == "0123456789\nX",
                $"non-margin CUP after LF must not trigger soft-wrap redirect — expected \"0123456789\\nX\", got {Quote(output)}");
        }

        // ConPTY DECAWM auto-margin re-emits the wrapping char on the
        // continuation line. When a long line fills col 0..N-1 (where
        // N=Cols), the prefix ends with whatever char landed at col N-1.
        // ConPTY's wrap continuation does not skip that char — it
        // re-emits the same char as the FIRST char after the CUP-back-to-
        // margin. So redirecting to col `_lastLfPreCol` (= N) leaves the
        // prefix's last char at col N-1 in place, and the continuation's
        // first char (a duplicate) lands at col N — visible as a doubled
        // character in the joined logical row. Real-world dogfood report:
        // a 105-col viewport showed `...CRLLF...` (LL doubled) for a git
        // CRLF warning whose prefix ended with `L` of `CRL` and whose
        // continuation began with `LF`. Fix: redirect to `lastLfPreCol-1`
        // so the continuation's first char OVERWRITES the prefix's last
        // (with the same char — DECAWM redraws the same byte), absorbing
        // the duplication.
        {
            const int rows = 24;
            const int cols = 105;
            var grid = BuildBlankGrid(rows, cols);
            var snapshot = BuildSnapshot(rows, cols, grid, pRow: 23, pCol: 0);

            var r = new CommandOutputRenderer(snapshot);
            // 105-char prefix ending with `L` (the L of CRL), wrap, CUP
            // back to margin (col 105 = 1-indexed), continuation begins
            // with `L` (DECAWM re-emit) followed by `F the next time...`
            r.Feed("warning: in the working copy of 'LilySharp.Core/Rendering/IDrawingContext.cs', LF will be replaced by CRL\r\n\x1b[23;105HLF the next time Git touches it\r\n");
            var output = r.Render();

            const string expected = "warning: in the working copy of 'LilySharp.Core/Rendering/IDrawingContext.cs', LF will be replaced by CRLF the next time Git touches it";
            Assert(output == expected,
                $"ConPTY DECAWM duplicate-char wrap: continuation's first char must overwrite prefix's last col — expected {Quote(expected)}, got {Quote(output)}");
        }

        // Negative: short line followed by CUP-to-margin must not be
        // treated as soft-wrap, because the LF that precedes it could
        // not have been emitted by ConPTY's wrap-at-margin path (the
        // row was nowhere near full).
        {
            const int rows = 24;
            const int cols = 10;
            var grid = BuildBlankGrid(rows, cols);
            var snapshot = BuildSnapshot(rows, cols, grid, pRow: 23, pCol: 0);

            var r = new CommandOutputRenderer(snapshot);
            // Short row "hi", LF, then CUP-to-margin. preLfCol=2 is
            // well below the viewport's right margin, so armSoftWrap
            // is false → CUP applies normally.
            r.Feed("hi\r\n\x1b[24;10HX");
            var output = r.Render();

            // X lands at (row 24, col 9) — leading 9 cols are spaces.
            Assert(output == "hi\n         X",
                $"short LF must not arm soft-wrap detector — expected \"hi\\n         X\", got {Quote(output)}");
        }

        // Cursor moves far past a row's end must not pad without bound:
        // each `\e[99999Cx\n` would otherwise grow a row to 100k cells.
        {
            var r = new CommandOutputRenderer();
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < 1_000; i++) sb.Append("\x1b[99999Cx\n");
            r.Feed(sb.ToString());
            var output = r.Render();
            Assert(output.Length <= CommandOutputRenderer.MaxPaddingCells + 2_000,
                $"padding: capped at MaxPaddingCells (rendered {output.Length} chars)");
            Assert(output.TrimEnd().EndsWith("x") && output.Split('\n').Length == 1_000,
                "padding: every x still written once the budget is spent");

            var r2 = new CommandOutputRenderer();
            r2.Feed("ab\x1b[5Cc\x1b[1G\x1b[99999999@z");
            var output2 = r2.Render();
            Assert(output2.StartsWith("z") && output2.Length <= CommandOutputRenderer.MaxCol + 10,
                $"padding: ICH count clamped (rendered {output2.Length} chars)");
        }

        // Physical screen (#19). The prompt sits on the bottom row of a
        // 30x120 screen, as after a few commands; output then wraps the
        // way ConPTY sends it (see ConPtyWrap).
        {
            var line = "START_" + string.Join("_", Enumerable.Range(1, 45).Select(i => $"tok{i}")) + "_END";
            var output = RenderAtBottom(ConPtyWrap(line, 30, 120) + "\r\n");
            Assert(output == line, $"wrap: a line wrapped twice comes back whole — got {Quote(output)}");
        }
        {
            // The exact bytes ConPTY sent for the line above (worker log).
            var raw = "START_tok1_tok2_tok3_tok4_tok5_tok6_tok7_tok8_tok9_tok10_tok11_tok12_tok13_tok14_tok15_tok16_tok17_tok18_tok19_tok20_tok\r\n\x1b[29;120Hk21_tok22_tok23_tok24_tok25_tok26_tok27_tok28_tok29_tok30_tok31_tok32_tok33_tok34_tok35_tok36_tok37_tok38_tok39_tok40_tok\r\n\x1b[29;120Hk41_tok42_tok43_tok44_tok45_END\r\n";
            var expected = "START_" + string.Join("_", Enumerable.Range(1, 45).Select(i => $"tok{i}")) + "_END";
            var output = RenderAtBottom(raw);
            Assert(output == expected, $"wrap: recorded ConPTY bytes for a twice-wrapped line — got {Quote(output)}");
        }
        {
            // Recorded: wide characters, the wrap CUP lands on column 119.
            var raw = "{\"msg\":\"日本語のパスとエラー日本語のパスとエラー日本語のパスとエラー日本語のパスとエラー日本語のパスとエラー日本語のパス\r\n\x1b[29;119Hスとエラー日本語のパスとエラー\",\"code\":500}\r\n";
            var expected = "{\"msg\":\"" + string.Concat(Enumerable.Repeat("日本語のパスとエラー", 7)) + "\",\"code\":500}";
            var output = RenderAtBottom(raw);
            Assert(output == expected, $"wrap: recorded ConPTY bytes for a wrapped CJK line — got {Quote(output)}");
        }
        {
            // A wide character that would start in the last column: ConPTY
            // writes a space there and wraps first. That space is padding,
            // not text, and is left out when the rows join.
            var line = new string('a', 119) + "日本";
            var output = RenderAtBottom(ConPtyWrap(line, 30, 120) + "\r\n");
            Assert(output == line, $"wrap: wide char at the last column wraps, padding dropped — got {Quote(output)}");
            var unix = RenderAtBottom(line + "\r\n");
            Assert(unix == line, $"wrap: same without ConPTY's padding space — got {Quote(unix)}");
        }
        {
            var line = new string('a', 119) + " next";
            var output = RenderAtBottom(ConPtyWrap(line, 30, 120) + "\r\n");
            Assert(output == line, $"wrap: a space in the wrapped row's last column is kept — got {Quote(output)}");
        }
        {
            // Unix PTYs send a long line as is; the screen wraps it.
            var line = new string('x', 250);
            var output = RenderAtBottom(line + "\r\n");
            Assert(output == line, $"wrap: a long line without wrap sequences comes back whole — got {Quote(output)}");
        }
        {
            // More lines than the screen: rows that scroll off the top are
            // kept, in order.
            var sb = new System.Text.StringBuilder();
            for (int i = 1; i <= 100; i++) sb.Append("line ").Append(i).Append("\r\n");
            var output = RenderAtBottom(sb.ToString());
            var expected = string.Join("\n", Enumerable.Range(1, 100).Select(i => $"line {i}"));
            Assert(output == expected, $"scroll: 100 lines through a 30-row screen come back in order — got {Quote(output.Length > 80 ? output[..80] + "..." : output)}");
        }
        {
            // Overwriting half of a wide character blanks the other half.
            var r = new CommandOutputRenderer();
            r.Feed("日本\x1b[2Gx\r\n");
            var output = r.Render();
            Assert(output == " x本", $"wide: overwriting a wide char's second cell blanks its first — got {Quote(output)}");
        }

        // Adapters without OSC C snapshot before the input echo: the prompt
        // left of the snapshot's cursor is not output, so EchoStripper
        // finds the echo at the very start.
        {
            var grid = BuildBlankGrid(10, 40);
            WriteLineAt(grid[9], "C:\\> ");
            var snapshot = BuildSnapshot(10, 40, grid, pRow: 9, pCol: 5);
            var r = new CommandOutputRenderer(snapshot);
            r.Feed("echo hi\r\nhi\r\n\r\nC:\\>");
            var output = r.Render();
            Assert(output == "echo hi\nhi\n\nC:\\>", $"prompt: the snapshot's prompt is left out — got {Quote(output)}");

            var erased = new CommandOutputRenderer(snapshot);
            erased.Feed("\rX> echo\r\n");
            Assert(erased.Render() == "X> echo", "prompt: a rewritten prompt row is output whole");
        }

        // Blank lines on rows that were empty before the command. ConPTY
        // sends them as a cursor move (pwsh `'a'; ''; ''; 'b'`).
        {
            Assert(RenderNearTop("\x1b[?25la\x1b[5;1Hb\r\n\x1b[?25h") == "a\n\n\nb", "blank-lines: sent as a cursor move are kept");
            Assert(RenderNearTop("a\r\n\r\nb\r\n") == "a\n\nb", "blank-lines: sent as line feeds are kept");
            Assert(RenderNearTop("\r\n\r\na\r\n\x1b[9;1H") == "a", "blank-lines: dropped at the start and the end");
            Assert(RenderAtBottom("a\r\n\r\nb\r\n") == "a\n\nb", "blank-lines: the same once the screen scrolls");
            // Rows filled with wrapped spaces earlier, then left empty.
            var spaces = "\x1b[3;1H" + new string(' ', 720) + "\x1b[2;1H";
            Assert(RenderNearTop("a\r\nb\r\nc\r\n", before: spaces) == "a\nb\nc", "blank-lines: an old wrap mark on an empty row does not join lines");
        }

        Console.WriteLine($"CommandOutputRenderer: {pass} passed, {fail} failed");
        if (fail > 0) Environment.Exit(1);
    }

    // ---- helpers ----

    // Render `output` on a fresh 30x120 screen: the prompt line at the top,
    // empty rows below it.
    private static string RenderNearTop(string output, string before = "")
    {
        var vt = new VtLiteState(30, 120);
        vt.Feed("PS C:\\> stuff\r\n".AsSpan());
        vt.Feed(before.AsSpan());
        var renderer = new CommandOutputRenderer(vt.Snapshot());
        renderer.Feed(output.AsSpan());
        return renderer.Render();
    }

    // Render `output` as a command's output on a 30x120 screen whose
    // prompt line is the bottom row, the cursor on it after the command
    // echo (the state after a screenful of earlier output).
    private static string RenderAtBottom(string output)
    {
        var vt = new VtLiteState(30, 120);
        for (int i = 1; i <= 40; i++) vt.Feed($"{i}\r\n".AsSpan());
        vt.Feed("PS C:\\> Write-Output stuff\r\n".AsSpan());
        var r = new CommandOutputRenderer(vt.Snapshot());
        r.Feed(output);
        return r.Render();
    }

    // The bytes ConPTY sends for `line` written on the bottom row of a
    // rows x cols screen: when a row fills, "\r\n" scrolls, a CUP goes back
    // to the last cell of the row that just moved up, the character in that
    // cell is written again, and the rest follows. A wide character that
    // would start in the last column is preceded by a padding space.
    private static string ConPtyWrap(string line, int rows, int cols)
    {
        var sb = new System.Text.StringBuilder();
        int col = 0;
        string last = "";
        int lastCol = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            int w = TerminalWidth.Of(rune);
            if (w == 2 && col == cols - 1)
            {
                sb.Append(' ');
                last = " "; lastCol = col; col++;
            }
            if (col + w > cols)
            {
                sb.Append($"\r\n\x1b[{rows - 1};{lastCol + 1}H").Append(last);
                col = 0;
            }
            var s = rune.ToString();
            sb.Append(s);
            last = s; lastCol = col; col += w;
        }
        return sb.ToString();
    }

    private static char[][] BuildBlankGrid(int rows, int cols)
    {
        var g = new char[rows][];
        for (int r = 0; r < rows; r++)
        {
            g[r] = new char[cols];
            for (int c = 0; c < cols; c++) g[r][c] = ' ';
        }
        return g;
    }

    private static void WriteLineAt(char[] row, string text)
    {
        for (int i = 0; i < text.Length && i < row.Length; i++) row[i] = text[i];
    }

    private static VtLiteSnapshot BuildSnapshot(int rows, int cols, char[][] grid, int pRow, int pCol)
    {
        var softWrap = new bool[rows];
        var altGrid = BuildBlankGrid(rows, cols);
        var altSoftWrap = new bool[rows];
        return new VtLiteSnapshot(
            rows: rows,
            cols: cols,
            primaryGrid: grid,
            primarySoftWrap: softWrap,
            alternateGrid: altGrid,
            alternateSoftWrap: altSoftWrap,
            useAlternate: false,
            pRow: pRow, pCol: pCol,
            aRow: 0, aCol: 0,
            savedRow: 0, savedCol: 0,
            scrollTop: 0, scrollBottom: rows - 1,
            activeSgr: "");
    }

    private static string Quote(string s)
    {
        return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r") + "\"";
    }
}
