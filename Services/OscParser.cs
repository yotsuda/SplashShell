namespace SplashShell.Services;

/// <summary>
/// OSC 633 parser — extracts shell integration sequences from PTY output stream.
/// Runs in the console worker process.
///
/// Sequences: \x1b]633;{code}[;{data}]\x07  (or \x1b\\ as alternate terminator)
///   A = PromptStart
///   B = CommandInputStart
///   C = CommandExecuted
///   D;{exitCode} = CommandFinished
///   E;{errorCount} = ErrorsThisPipeline (PowerShell $Error.Count delta;
///                    surfaced as "Errors: N" in the proxy status line
///                    when N &gt; 0; splashshell-specific extension).
///   L;{lastExitCode} = LastExitCode — raw $LASTEXITCODE at command end.
///                    Emitted ONLY when a native exe returned non-zero
///                    inside this pipeline AND the pipeline overall
///                    succeeded (so D is already 0). Surfaced as
///                    "LastExit: N" on the proxy status line;
///                    PowerShell-only, splashshell-specific extension.
///   R;{base64_utf8} = ErrorMessage — one per new $Error entry this
///                    pipeline added (up to an adapter-side cap).
///                    Payload is base64(UTF-8) so messages with newlines
///                    / non-ASCII survive the OSC wire without needing
///                    special escaping. Surfaced as the structured
///                    `--- errors ---` list in the proxy response;
///                    PowerShell-only, splashshell-specific extension.
///   T;{N}        = TruncatedErrorCount — number of $Error records the
///                    integration script dropped from the OSC R stream
///                    because the per-command cap was hit. Distinct
///                    from R so the proxy renders truncation as list
///                    metadata (`(20 of 25)` header + trailing note)
///                    instead of stuffing the marker into the entry
///                    list. PowerShell-only, splashshell-specific extension.
///   P;Cwd={path} = Property (cwd)
/// </summary>
public class OscParser
{
    private const string OscStart = "\x1b]633;";
    private const char OscEndBel = '\x07';
    private const string OscEndSt = "\x1b\\";

    // Hard cap on the inter-chunk carry buffer for an in-flight OSC
    // sequence that hasn't seen its terminator yet. Legitimate OSC 633
    // payloads emitted by splashshell integration scripts cap well under 4 KB
    // (worst case: OSC R = 1000-char error message base64-encoded
    // → ~1.4 KB); 256 KB leaves a ~60× margin over normal traffic so a
    // multi-chunk straddle of even a verbose payload still parses, while
    // stopping a torn frame (OSC start with no terminator ever arriving)
    // from growing `_buffer` unboundedly across chunks.
    private const int MaxBufferLength = 256 * 1024;

    private string _buffer = "";

    /// <summary>
    /// Exit code of a command whose shell reported none it could give
    /// (OSC D with text that is not a number). Shown as "exit code
    /// unavailable" in the status line.
    /// </summary>
    public const int UnknownExitCode = int.MinValue;

    /// <summary>
    /// A parsed OSC event. <see cref="TextOffset"/> is the index into
    /// <see cref="ParseResult.Cleaned"/> where this event fired — i.e. the
    /// number of cleaned bytes that came before it in the byte stream. It
    /// lets consumers interleave FeedOutput and HandleEvent calls in the
    /// exact order the shell wrote them, instead of feeding everything then
    /// flushing events (which loses positional information).
    /// </summary>
    public record OscEvent(OscEventType Type, int ExitCode = 0, string? Cwd = null, int TextOffset = 0, int ErrorCount = 0, int LastExitCode = 0, string? ErrorMessage = null, int TruncatedErrorCount = 0);

    public enum OscEventType
    {
        PromptStart,
        CommandInputStart,
        CommandExecuted,
        CommandFinished,
        Cwd,
        // SplashShell-specific extension: PowerShell's prompt fn emits this with
        // the $Error.Count delta over the just-finished pipeline. Worker
        // captures the latest value into the snapshot so the proxy can
        // render `Errors: N` in the status line.
        ErrorCount,
        // SplashShell-specific extension: raw $LASTEXITCODE at command end,
        // emitted ONLY when a native exe returned non-zero mid-pipeline
        // AND the overall pipeline succeeded (D == 0). Worker captures
        // the value into the snapshot so the proxy can render
        // `LastExit: N` in the status line alongside the ✓ / ⚠ badge.
        LastExitCode,
        // SplashShell-specific extension: one event per new $Error entry the
        // pipeline added, payload is base64(UTF-8) of the error record's
        // ToString(). Worker accumulates decoded strings into a list the
        // proxy renders as a structured `--- errors ---` section.
        ErrorMessage,
        // SplashShell-specific extension: how many $Error records were
        // dropped from the OSC R stream by the integration-side cap.
        // Distinct from ErrorMessage so the proxy can render truncation
        // as list metadata (header `(N of total)` + trailing line)
        // rather than as a phantom error entry.
        TruncatedErrorCount,
    }

    public record ParseResult(string Cleaned, List<OscEvent> Events);

    /// <summary>
    /// Parse a chunk of PTY output.
    /// Returns cleaned output (OSC 633 stripped) and extracted events.
    /// Handles incomplete sequences at chunk boundaries by buffering.
    /// </summary>
    public ParseResult Parse(string chunk)
    {
        var events = new List<OscEvent>();
        var cleaned = new System.Text.StringBuilder();
        var input = _buffer + chunk;
        _buffer = "";

        int i = 0;
        while (i < input.Length)
        {
            var oscIdx = input.IndexOf(OscStart, i, StringComparison.Ordinal);

            if (oscIdx == -1)
            {
                // No more OSC sequences — check for incomplete OSC start at end.
                // Only buffer if the trailing bytes could plausibly be the start of
                // an OSC sequence (`\x1b` alone, or `\x1b]`). CSI sequences like
                // `\x1b[K` must be passed through unbuffered, otherwise they get
                // chopped across chunks and the visible console misrenders.
                var escIdx = input.IndexOf('\x1b', i);
                if (escIdx != -1 && escIdx >= input.Length - OscStart.Length)
                {
                    var remaining = input.Length - escIdx;
                    bool couldBeOscStart = remaining == 1 || input[escIdx + 1] == ']';
                    if (couldBeOscStart)
                    {
                        cleaned.Append(input, i, escIdx - i);
                        _buffer = input[escIdx..];
                        return new ParseResult(cleaned.ToString(), events);
                    }
                }
                cleaned.Append(input, i, input.Length - i);
                break;
            }

            // Text before the OSC sequence
            cleaned.Append(input, i, oscIdx - i);

            // Find end of OSC sequence
            int searchFrom = oscIdx + OscStart.Length;

            int belIdx = input.IndexOf(OscEndBel, searchFrom);
            int stIdx = input.IndexOf(OscEndSt, searchFrom, StringComparison.Ordinal);

            int endIdx;
            int endLen;

            if (belIdx != -1 && (stIdx == -1 || belIdx <= stIdx))
            {
                endIdx = belIdx;
                endLen = 1; // BEL is 1 char
            }
            else if (stIdx != -1)
            {
                endIdx = stIdx;
                endLen = OscEndSt.Length;
            }
            else
            {
                // Incomplete sequence — buffer from OSC start. If the
                // pending fragment is larger than `MaxBufferLength`, the
                // terminator is almost certainly never coming (a torn
                // frame, a malformed PTY emitter, etc.); give up parsing
                // it and flush the bytes as cleaned text rather than
                // letting the carry grow without bound across chunks.
                // The visible console may show a brief `\x1b]633;...`
                // smear, but the parser stays healthy for the next OSC.
                var pendingLen = input.Length - oscIdx;
                if (pendingLen > MaxBufferLength)
                {
                    cleaned.Append(input, oscIdx, pendingLen);
                    _buffer = "";
                }
                else
                {
                    _buffer = input[oscIdx..];
                }
                return new ParseResult(cleaned.ToString(), events);
            }

            // Extract payload
            var payload = input[searchFrom..endIdx];
            var evt = ParsePayload(payload);
            if (evt != null)
                events.Add(evt with { TextOffset = cleaned.Length });

            i = endIdx + endLen;
        }

        return new ParseResult(cleaned.ToString(), events);
    }

    private static OscEvent? ParsePayload(string payload)
    {
        if (payload.Length == 0) return null;

        char code = payload[0];
        string? data = payload.Length > 2 && payload[1] == ';' ? payload[2..] : null;

        return code switch
        {
            'A' => new OscEvent(OscEventType.PromptStart),
            'B' => new OscEvent(OscEventType.CommandInputStart),
            'C' => new OscEvent(OscEventType.CommandExecuted),
            // D alone is 0; D with text that is not a number (cmd's literal
            // %ERRORLEVEL%) is a code the shell could not give.
            'D' => new OscEvent(OscEventType.CommandFinished,
                string.IsNullOrEmpty(data) ? 0 : int.TryParse(data, out var ec) ? ec : UnknownExitCode),
            'E' => new OscEvent(OscEventType.ErrorCount, ErrorCount: data != null && int.TryParse(data, out var n) ? n : 0),
            'L' => new OscEvent(OscEventType.LastExitCode, LastExitCode: data != null && int.TryParse(data, out var lec) ? lec : 0),
            'R' => new OscEvent(OscEventType.ErrorMessage, ErrorMessage: DecodeBase64Utf8(data)),
            'T' => new OscEvent(OscEventType.TruncatedErrorCount, TruncatedErrorCount: data != null && int.TryParse(data, out var trunc) ? trunc : 0),
            'P' when data != null && data.StartsWith("Cwd=") => new OscEvent(OscEventType.Cwd, Cwd: data[4..]),
            _ => null,
        };
    }

    /// <summary>
    /// Decode an OSC R payload (base64 UTF-8) back to a string. Returns
    /// null for null / empty / malformed input rather than throwing —
    /// tracker filters nulls before appending to its list so a single
    /// corrupted payload can't derail the entire error-list capture.
    /// </summary>
    private static string? DecodeBase64Utf8(string? data)
    {
        if (string.IsNullOrEmpty(data)) return null;
        try
        {
            var bytes = Convert.FromBase64String(data);
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return null;
        }
    }
}
