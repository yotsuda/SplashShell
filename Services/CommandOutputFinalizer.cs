using System.Text;
using System.Text.RegularExpressions;

namespace SplashShell.Services;

/// <summary>
/// Slice-reader-driven cleaner that turns a raw
/// <see cref="CommandOutputCapture"/> window into the string the MCP
/// client sees. Moved out of the old <c>CommandTracker.CleanOutput</c>
/// to:
///   - operate on the capture's bounded slice reader instead of one
///     unbounded "_aiOutput" string, so arbitrarily large command
///     output never materializes as a single allocation here.
///   - run in the worker's finalize-once path, so inline
///     <c>execute_command</c> and deferred
///     <c>wait_for_completion</c> always go through the same code.
///
/// Not responsible for: truncation (that's
/// <see cref="OutputTruncationHelper"/>), echo stripping (that's
/// <see cref="EchoStripper"/>), or shell-specific post-prompt
/// settling (the worker handles that before calling
/// <see cref="Clean"/>).
/// </summary>
internal static class CommandOutputFinalizer
{
    /// <summary>
    /// Read the command window out of <paramref name="capture"/>, strip
    /// ANSI escapes (except SGR), normalize CRLF to LF, and drop pwsh
    /// continuation-prompt lines (">>", ">> ..."). The result is the
    /// cleaned finalized string that the worker hands to
    /// <see cref="OutputTruncationHelper"/> — at or under
    /// <see cref="CommandOutputCapture.MaxInlineSliceChars"/> the slice
    /// is read as one <c>string</c>, otherwise it streams through the
    /// capture's <see cref="System.IO.TextReader"/> so large captures
    /// never force a single big allocation here.
    /// </summary>
    public static string Clean(
        CommandOutputCapture capture,
        long commandStart,
        long commandEnd,
        VtLiteSnapshot? vtBaseline = null)
        => Clean(capture, commandStart, commandEnd, vtBaseline, out _);

    /// <summary>
    /// <see cref="Clean(CommandOutputCapture, long, long, VtLiteSnapshot?)"/>,
    /// also reporting whether the start of the command's output is missing:
    /// the capture dropped it (<see cref="CommandOutputCapture.DefaultMaxRetainedChars"/>)
    /// or the renderer did (<see cref="CommandOutputRenderer.MaxRows"/>).
    /// </summary>
    public static string Clean(
        CommandOutputCapture capture,
        long commandStart,
        long commandEnd,
        VtLiteSnapshot? vtBaseline,
        out bool earlierOutputDropped)
    {
        ArgumentNullException.ThrowIfNull(capture);
        earlierOutputDropped = false;

        if (commandEnd < commandStart) commandEnd = commandStart;
        long retainedStart = capture.RetainedStart;
        if (commandStart < retainedStart && retainedStart < commandEnd)
        {
            earlierOutputDropped = true;
            commandStart = retainedStart;
        }
        long length = commandEnd - commandStart;
        if (length <= 0) return "";

        string raw;
        if (length <= CommandOutputCapture.MaxInlineSliceChars)
        {
            raw = capture.ReadSlice(commandStart, length);
        }
        else
        {
            // Stream the slice in page-sized chunks. The StringBuilder
            // holds the whole window, which the capture bounds to
            // DefaultMaxRetainedChars plus its hot buffer; the
            // OutputTruncationHelper will immediately spill if the
            // cleaned stream is over threshold, so callers shouldn't
            // rely on us staying under MaxInlineSliceChars here.
            //
            // No initial capacity hint: `length` is the caller-provided
            // upper bound and only gets clamped inside OpenSliceReader,
            // so a mismatched commandEnd against a tiny capture would
            // otherwise pre-allocate up to int.MaxValue chars (~4 GB)
            // before the reader reports the real smaller size. Letting
            // the StringBuilder grow on demand costs a few reallocs on
            // the large-slice path and nothing at all when the slice is
            // bogus.
            using var reader = capture.OpenSliceReader(commandStart, length);
            var sb = new StringBuilder();
            var buf = new char[8 * 1024];
            int n;
            while ((n = reader.Read(buf, 0, buf.Length)) > 0)
                sb.Append(buf, 0, n);
            raw = sb.ToString();
        }

        // Output that kept arriving while the slice was read can have
        // pushed part of it out too.
        if (capture.RetainedStart > commandStart) earlierOutputDropped = true;

        var cleaned = CleanString(raw, vtBaseline, out bool rowsDropped);
        earlierOutputDropped |= rowsDropped;
        return cleaned;
    }

    /// <summary>
    /// Clean a finalized command-window string. Separated from
    /// <see cref="Clean"/> so callers (echo stripping) that already
    /// hold a string don't pay a capture round-trip.
    ///
    /// Drives <see cref="CommandOutputRenderer"/> — a cell-based
    /// terminal emulator that handles cursor positioning, line erase /
    /// display erase, ECH / DCH / ICH / IL / DL, and alt-screen entry
    /// (vim / less / htop) as a placeholder. Replaces the legacy
    /// inline grid-less collapser. The renderer's
    /// <see cref="CommandOutputRenderer.Render"/> already trims trailing
    /// blank rows, drops pwsh <c>&gt;&gt;</c> continuation lines, and
    /// emits SGR (color) bytes verbatim attached to the cells they
    /// applied to.
    /// </summary>
    public static string CleanString(string raw, VtLiteSnapshot? vtBaseline = null)
        => CleanString(raw, vtBaseline, out _);

    /// <summary>
    /// <see cref="CleanString(string, VtLiteSnapshot?)"/>, also reporting
    /// whether the renderer dropped the earliest rows
    /// (<see cref="CommandOutputRenderer.MaxRows"/>).
    /// </summary>
    public static string CleanString(string raw, VtLiteSnapshot? vtBaseline, out bool rowsDropped)
    {
        rowsDropped = false;
        if (string.IsNullOrEmpty(raw)) return "";
        var renderer = new CommandOutputRenderer(vtBaseline);
        renderer.Feed(raw.AsSpan());
        var rendered = renderer.Render();
        rowsDropped = renderer.DroppedOutputRows;
        return PostProcess(rendered);
    }

    /// <summary>
    /// The finishing touches on rendered output, as one string: tempfile
    /// paths replaced, leading SGR resets and surrounding whitespace
    /// removed, a reset appended if colors are left on.
    /// </summary>
    internal static string PostProcess(string rendered)
    {
        rendered = PostProcessHead(rendered).TrimEnd();
        // Append `\e[0m` if the cumulative SGR state at end-of-output is
        // non-default. Otherwise the consumer's next output (their next
        // prompt, the AI's next tool result, etc.) inherits whatever
        // colour / weight / reverse-video the last cell left active —
        // observed when a command ends with `Write-Error` (red) or a
        // colourised diagnostic that doesn't emit its own trailing reset.
        if (NeedsTrailingReset(rendered))
            rendered += "\x1b[0m";
        return rendered;
    }

    /// <summary>
    /// The part of <see cref="PostProcess"/> that concerns the start of the
    /// output, for the head of output too large to hold as one string.
    /// </summary>
    internal static string PostProcessHead(string rendered)
    {
        // Multi-line AI commands run from a generated script, so shells name
        // that script in their diagnostics (`bash: /tmp/splashshell-exec-…sh:
        // line 3: …`, pwsh ConciseView `Get-Item: C:\…\.splashshell-exec-…ps1:5`).
        // Replace only the path: the rest of the line is often the only
        // error message, and data that carries the path stays intact.
        rendered = ReplaceTempfilePaths(rendered);
        // Strip leading SGR resets — they're no-ops at the MCP boundary
        // (the consumer hasn't applied any SGR before this output, so
        // resetting to default state changes nothing). Common source:
        // PowerShell's Write-Progress cleanup writes a reset right where
        // the bar lived; that reset attaches as the SGR prefix of the
        // first non-bar character that ends up at that column, producing
        // visible noise like `[mafter` for a bare `"after"` write.
        rendered = LeadingResetSgr.Replace(rendered, "");
        return rendered.TrimStart();
    }

    internal const string TempfilePlaceholder = "<command>";

    // A path ending in a generated script name. The temp directory comes
    // first as a literal so a space in it (C:\Users\John Smith\…) stays
    // inside the match; the generic branch covers the forms other shells
    // print (/tmp/…, /mnt/c/…, /c/Users/…, 8.3 names, JSON-escaped `\\`).
    private static readonly Regex TempfilePath = new(
        "(?:" + Regex.Escape(Path.GetTempPath())
            + @"|(?:[A-Za-z]:[\\/]|/)[^\s:""'<>|]*?)\.?splashshell-exec-\d+-[0-9a-fA-F]+\.[a-z0-9]+",
        RegexOptions.Compiled);

    internal static string ReplaceTempfilePaths(string text)
        => text.Contains("splashshell-exec-", StringComparison.Ordinal)
            ? TempfilePath.Replace(text, TempfilePlaceholder)
            : text;

    // SGR reset variants: `\e[m` (omitted parameter), `\e[0m`,
    // `\e[0;0m`, `\e[00m`, `\e[0;0;0m` — anything whose parameters
    // are empty or all zeros means reset-all-attributes. The leading
    // strip matches one or more contiguous resets.
    private static readonly Regex LeadingResetSgr = new(
        @"^(?:\x1b\[(?:0?(?:;0?)*)m)+",
        RegexOptions.Compiled);

    // Match every `\e[<params>m` SGR sequence so NeedsTrailingReset can
    // inspect the LAST one. SGR is `CSI <params> m`; params are
    // semicolon-separated decimal numbers (or empty).
    private static readonly Regex AnySgr = new(
        @"\x1b\[([\d;]*)m",
        RegexOptions.Compiled);

    // True when the parameter blob represents a reset-all sequence —
    // empty, or all components are zero (or empty).
    private static bool IsResetSgrParam(string param)
    {
        if (string.IsNullOrEmpty(param)) return true;
        foreach (var part in param.Split(';'))
        {
            if (string.IsNullOrEmpty(part)) continue;
            if (!int.TryParse(part, out var n) || n != 0) return false;
        }
        return true;
    }

    // True when the rendered output's cumulative SGR state at end is
    // non-default — i.e. the LAST SGR sequence in the output is a setter
    // rather than a reset. Trim trailing whitespace first because
    // newlines don't change SGR state.
    internal static bool NeedsTrailingReset(string text)
    {
        var trimmed = text.TrimEnd();
        Match? last = null;
        foreach (Match m in AnySgr.Matches(trimmed))
            last = m;
        if (last is null) return false;
        return !IsResetSgrParam(last.Groups[1].Value);
    }
}

/// <summary>
/// Deterministic echo stripping for adapters that declare
/// <c>input_echo_strategy: deterministic_byte_match</c> (cmd, python,
/// any REPL without a stdlib pre-input hook that can emit OSC C). The
/// adapter's PTY stream interleaves the worker's PTY-write bytes with
/// the command's real output; there is no marker separating the two,
/// so the finalizer strips exactly the payload bytes the worker wrote
/// (minus the Enter keystroke) from the head of the cleaned window.
///
/// Moved out of <c>ConsoleWorker.StripCmdInputEcho</c> unchanged in
/// behaviour — the matching rules (skip CR/LF injected by ConPTY's
/// soft-wrap, fail closed when bytes diverge) are preserved verbatim.
/// </summary>
internal static class EchoStripper
{
    /// <summary>
    /// Strip the PTY payload (with line-ending removed) off the head
    /// of <paramref name="output"/>. Returns the original string
    /// unchanged when the head does not match the expected echo,
    /// matching the old tracker behaviour of failing open rather
    /// than silently mangling output.
    /// </summary>
    public static string Strip(string output, string ptyPayload, string lineEnding)
    {
        if (string.IsNullOrEmpty(output) || string.IsNullOrEmpty(ptyPayload))
            return output;

        var sentInput = ptyPayload;
        if (!string.IsNullOrEmpty(lineEnding) && sentInput.EndsWith(lineEnding))
            sentInput = sentInput[..^lineEnding.Length];

        if (sentInput.Length == 0) return output;

        if (TryStrip(output, sentInput) is { } stripped) return stripped;

        // Keys the user had typed were wiped right before the input: the
        // console then draws the whole row again, prompt included.
        var head = sentInput.AsSpan()[..Math.Min(sentInput.Length, 8)];
        int lineEnd = output.IndexOf('\n');
        int at = output.AsSpan(0, lineEnd < 0 ? output.Length : lineEnd).IndexOf(head, StringComparison.Ordinal);
        if (at <= 0 || TryStrip(output[at..], sentInput) is not { } rest) return output;
        // The echo is the end of its line; anything else is output.
        return rest.Length == 0 || output[^(rest.Length + 1)] == '\n' ? rest : output;
    }

    private static string? TryStrip(string output, string sentInput)
    {
        int oi = 0;
        int ci = 0;
        while (ci < sentInput.Length && oi < output.Length)
        {
            // Line breaks inside a multi-line payload are skipped on both
            // sides: the console may show them or not (sqlite3 does not).
            if (sentInput[ci] is '\r' or '\n')
            {
                ci++;
                continue;
            }

            var oc = output[oi];
            // ConPTY wraps long input echo at terminal width by injecting
            // CR/LF into the output stream — those bytes were never in the
            // typed command, so skip them while continuing to match.
            if (oc is '\r' or '\n')
            {
                oi++;
                continue;
            }

            // A wide character that would start in the last column wraps
            // to the next row, and ConPTY writes a space in that column
            // first. That space was never typed either.
            if (oc == ' ' && sentInput[ci] != ' ' && TerminalWidth.Of(sentInput[ci]) == 2)
            {
                int ni = oi + 1;
                while (ni < output.Length && output[ni] is '\r' or '\n') ni++;
                if (ni < output.Length && output[ni] == sentInput[ci])
                {
                    oi++;
                    continue;
                }
            }

            // A tab is shown as the spaces up to the next tab stop.
            if (sentInput[ci] == '\t' && oc == ' ')
            {
                while (oi < output.Length && output[oi] == ' ') oi++;
                ci++;
                while (ci < sentInput.Length && sentInput[ci] is ' ' or '\t') ci++;
                continue;
            }

            if (oc != sentInput[ci])
                return null;

            oi++;
            ci++;
        }

        if (ci < sentInput.Length)
            return null;

        while (oi < output.Length && output[oi] is '\r' or '\n')
            oi++;

        return output[oi..];
    }
}
