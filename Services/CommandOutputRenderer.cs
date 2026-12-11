using System.Text;

namespace SplashShell.Services;

/// <summary>
/// Terminal renderer specialized for AI-facing command output capture.
///
/// A per-command terminal screen: at OSC C the worker snapshots the live
/// <see cref="VtLiteState"/>, hands the snapshot to a fresh renderer, and
/// feeds the renderer the output of THIS command. <see cref="Render"/>
/// returns the lines the command wrote, as logical lines.
///
/// Physical screen model (the snapshot's Cols x Rows):
///   The renderer is a real VT screen of the PTY's size, with the
///   terminal's auto-wrap (DECAWM) rule: a character written in the last
///   column leaves the cursor there with a pending wrap, and the next
///   printable character wraps to the next row, which is marked as a
///   continuation. ConPTY wraps a long line at the bottom of the screen
///   as <c>&lt;full row&gt; \r\n \e[&lt;row above bottom&gt;;&lt;Cols&gt;H &lt;last char again&gt; &lt;rest&gt;</c>:
///   the CUP goes back to the last cell of the row that just scrolled up,
///   rewrites the same character there, and the next character wraps.
///   Modelling the screen exactly makes that come out right however many
///   times a line wraps, with no ConPTY-specific guessing. Characters are
///   laid out by display width (<see cref="TerminalWidth"/>): a wide
///   character takes two cells, as it does on ConPTY's screen, so its
///   absolute cursor moves land on the right cell.
///
/// Rows that scroll off the top:
///   When a line feed scrolls the screen, the top row can never be
///   addressed again (cursor moves only reach the screen), so it is final.
///   Its text moves to a compact scrollback list right away. Only the
///   screen's rows stay as cells, so a long command costs one string per
///   line, not a cell grid per line.
///
/// Snapshot baseline (ConPTY repaint bursts):
///   On Windows, ConPTY emits screen-redraw bursts after alt-screen exit
///   (and around prompts) that re-position the cursor into pre-command
///   rows and re-emit their existing content. Each screen row starts with
///   the snapshot's content as its baseline; a row whose visible content
///   still equals its baseline at render time is not output, so repaints
///   stay invisible while command output is kept.
///
/// Logical lines:
///   Rows marked as continuations join the row above, so a line the PTY
///   wrapped at its right margin reaches the AI as one line. Trailing
///   spaces are trimmed per logical line, not per row: a space in a
///   wrapped row's last column is real content.
///
/// Without a snapshot (string-only <see cref="CommandOutputFinalizer.CleanString"/>
/// callers and tests) the screen size is unknown: rows grow without
/// scrolling, lines never wrap (up to <see cref="MaxCol"/>), and an absolute
/// CUP row never moves the cursor above the current row, since nothing
/// ties CUP coordinates to the row list.
///
/// Escape-sequence handling:
///   - <c>\r</c> moves to col 0; <c>\n</c> moves to the next row AND col 0
///     (bare LF behaves like CRLF, so inputs without CR don't drift).
///   - <c>\b</c>, <c>\t</c>; CUU/CUD/CUF/CUB/CNL/CPL/CHA/VPA, CUP/HVP,
///     EL/ED, ECH/DCH/ICH, IL/DL, DECSTBM, IND/NEL/RI, save/restore cursor.
///   - SGR (m) is buffered and attached as a prefix to the next written
///     cell, so colors survive in the output.
///   - OSC 8 hyperlinks are written as <c>&lt;URI&gt;</c> after the link
///     text; other OSC sequences are dropped.
///   - <c>?1049h/l</c>, <c>?1047h/l</c>, <c>?47h/l</c> switch to a
///     separate alternate screen; its content never reaches the output,
///     which gets one <c>[interactive screen session]</c> line instead.
/// </summary>
internal sealed class CommandOutputRenderer
{
    /// <summary>
    /// Most logical rows kept: scrollback lines plus screen rows. Past it
    /// the oldest are dropped and <see cref="DroppedOutputRows"/> is set.
    /// </summary>
    public const int MaxRows = 100_000;

    /// <summary>
    /// Hard cap on the column the cursor can reach without a snapshot
    /// (lines don't wrap there). With a snapshot the screen width bounds it.
    /// </summary>
    public const int MaxCol = 100_000;

    /// <summary>
    /// Most blank cells one render may create to fill gaps that cursor
    /// moves open (CSI C / G / H past a row's end, ICH). Without a snapshot
    /// MaxRows and MaxCol alone allow 10^10 cells: a few bytes of
    /// <c>\e[99999C x\n</c> per row pad each row out to 100k cells. Real
    /// output pads a few columns at a time (ConPTY writes runs of spaces
    /// as CSI C), so 4M cells (about 64 MB) is far above it. Once spent, a
    /// write lands at the row's end instead of past a gap.
    /// </summary>
    public const int MaxPaddingCells = 4_000_000;

    /// <summary>
    /// Placeholder line emitted in place of an alt-screen session
    /// (vim, less, htop, etc.).
    /// </summary>
    public const string AltScreenPlaceholder = "[interactive screen session]";

    private readonly bool _bounded;      // true when a snapshot gave the screen size
    private readonly int _cols;
    private readonly int _height;        // screen rows (bounded mode only)
    private int _scrollTop;
    private int _scrollBottom;

    // Main screen rows. Bounded: exactly _height rows. Unbounded: grows.
    private readonly List<Row> _screen = new();
    private int _row;
    private int _col;
    private bool _wrapPending;
    private int _savedRow;
    private int _savedCol;

    // Where finished logical lines go: rows that scroll off the top as
    // they leave, the screen's rows at Flush.
    private readonly IRenderedLineSink _sink;
    private long _droppedUnboundedRows;
    private bool _flushed;

    // Logical-line assembly. A row's line ends only once the row after it
    // is known not to continue it, so the last row seen waits in _pendRow.
    private RowText? _pendRow;
    private readonly StringBuilder _lineBuf = new();
    private bool _lineBlank = true;
    private bool _sawLine;          // a non-blank line went to the sink
    private readonly List<string> _heldBlankLines = new(); // blank lines waiting for a non-blank one

    // Input split mid-sequence (an escape, a surrogate pair) at the end of
    // one Feed, completed by the next.
    private const int PendingMaxChars = 16 * 1024;
    private string? _pendingInput;

    private int _paddingBudget = MaxPaddingCells;

    // Pending SGR bytes that attach to the next written cell. Consecutive
    // SGRs with no visible write between them coalesce into one prefix.
    private string? _pendingSgr;

    // Active OSC 8 hyperlink URI, written as `<URI>` when the link closes.
    private string? _pendingHyperlinkUrl;

    // Rows the snapshot provided; the first that many rows dropped in
    // unbounded mode are the screen before the command.
    private readonly int _baselineRowCount;

    // The row the cursor was on in the snapshot, and its column. Cells
    // left of it that still hold the snapshot's content are the prompt the
    // command was typed after, not output: adapters without OSC C take the
    // snapshot before the input echo, which EchoStripper then removes from
    // the start of the output.
    private readonly Row? _promptRow;
    private readonly int _promptCols;

    // Alternate screen. Writes go to its own rows; Render ignores them
    // and emits the placeholder instead.
    private bool _altActive;
    private List<Row>? _altRows;
    private int _altRow, _altCol;
    private bool _altWrapPending;
    private string? _altPendingSgr;
    private int _altReturnRow, _altReturnCol;
    private bool _altEverEntered;

    /// <summary>True if at least one alt-screen session was observed.</summary>
    public bool VisitedAltScreen => _altEverEntered;

    /// <summary>
    /// True if the command printed more than <see cref="MaxRows"/> rows,
    /// so its earliest rows were dropped and <see cref="Render"/> holds
    /// only the last part.
    /// </summary>
    public bool DroppedOutputRows => _sink.DroppedLines || _droppedUnboundedRows > _baselineRowCount;

    /// <summary>The sink this renderer writes finished lines to.</summary>
    public IRenderedLineSink Sink => _sink;

    /// <summary>
    /// Construct an empty renderer (no snapshot): unknown screen size.
    /// Used by the string-only <see cref="CommandOutputFinalizer.CleanString"/>
    /// entry point and by tests.
    /// </summary>
    public CommandOutputRenderer() : this(null) { }

    /// <summary>
    /// Renderer that collects its lines in memory; <see cref="Render"/>
    /// returns them.
    /// </summary>
    public CommandOutputRenderer(VtLiteSnapshot? baseline) : this(baseline, new StringLineSink()) { }

    /// <summary>
    /// Construct a renderer initialised from a <see cref="VtLiteState"/>
    /// snapshot: the screen's size, content, cursor, scroll region and SGR
    /// state, so the first byte fed to <see cref="Feed"/> sees exactly the
    /// screen ConPTY had when the command started.
    /// </summary>
    public CommandOutputRenderer(VtLiteSnapshot? baseline, IRenderedLineSink sink)
    {
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        if (baseline is null || baseline.Rows <= 0 || baseline.Cols <= 0)
        {
            _bounded = false;
            _cols = MaxCol;
            _screen.Add(new Row());
            return;
        }

        _bounded = true;
        _cols = baseline.Cols;
        _height = baseline.Rows;
        var grid = baseline.ActiveGrid;
        var sw = baseline.ActiveSoftWrap;
        for (int r = 0; r < _height; r++)
        {
            var row = new Row();
            if (r < grid.Length)
            {
                LoadSnapshotRow(row.Cells, grid[r]);
                row.ContinuedFromAbove = r < sw.Length && sw[r];
                row.BaselineCells = row.Cells.ToArray();
                row.OpenBlank = !baseline.UseAlternate && r > baseline.Row && LastNonBlankIndex(row.BaselineCells) < 0;
                // Its wrap mark is left over from something erased since
                // (the echo of a multi-line pwsh command fills rows with
                // spaces), and would join this command's lines together.
                if (row.OpenBlank) row.ContinuedFromAbove = false;
            }
            _screen.Add(row);
        }
        _baselineRowCount = _height;
        _row = Math.Clamp(baseline.Row, 0, _height - 1);
        _col = Math.Clamp(baseline.Col, 0, _cols - 1);
        _savedRow = Math.Clamp(baseline.SavedRow, 0, _height - 1);
        _savedCol = Math.Clamp(baseline.SavedCol, 0, _cols - 1);
        _scrollTop = Math.Clamp(baseline.ScrollTop, 0, _height - 1);
        _scrollBottom = Math.Clamp(baseline.ScrollBottom, _scrollTop, _height - 1);
        _pendingSgr = string.IsNullOrEmpty(baseline.ActiveSgr) ? null : baseline.ActiveSgr;
        if (!baseline.UseAlternate && _col > 0)
        {
            _promptRow = _screen[_row];
            _promptCols = _col;
        }

        // A snapshot taken inside alt-screen (OSC C from inside vim/less —
        // our adapters don't) starts the renderer in alt-screen mode.
        if (baseline.UseAlternate)
        {
            _altActive = true;
            _altEverEntered = true;
            _altRows = NewScreenRows();
            _altRow = Math.Clamp(baseline.ARow, 0, _height - 1);
            _altCol = Math.Clamp(baseline.ACol, 0, _cols - 1);
            _altReturnRow = Math.Clamp(baseline.PRow, 0, _height - 1);
            _altReturnCol = Math.Clamp(baseline.PCol, 0, _cols - 1);
        }
    }

    // Snapshot grid rows hold one char per cell: a wide character's second
    // cell is VtLiteState.WideFiller, and a character outside the BMP is
    // its surrogate pair across its two cells.
    private static void LoadSnapshotRow(List<Cell> cells, char[] src)
    {
        for (int i = 0; i < src.Length; i++)
        {
            char ch = src[i];
            if (ch == VtLiteState.WideFiller)
            {
                cells.Add(Cell.Continuation);
            }
            else if (char.IsHighSurrogate(ch) && i + 1 < src.Length && char.IsLowSurrogate(src[i + 1]))
            {
                cells.Add(new Cell { Ch = ch, Ext = new string(new[] { ch, src[i + 1] }) });
                cells.Add(Cell.Continuation);
                i++;
            }
            else
            {
                cells.Add(new Cell { Ch = ch });
            }
        }
    }

    // Hook for callers that need to know if the renderer was
    // initialised with non-trivial baseline state (e.g. tests).
    internal bool HasBaseline() => _baselineRowCount > 0;

    /// <summary>
    /// Feed a chunk of cleaned output (OSC 633 already extracted upstream).
    /// </summary>
    public void Feed(ReadOnlySpan<char> text)
    {
        if (_flushed) return;
        if (_pendingInput != null)
        {
            var combined = string.Concat(_pendingInput.AsSpan(), text);
            _pendingInput = null;
            FeedCore(combined.AsSpan());
        }
        else
        {
            FeedCore(text);
        }
    }

    // Keep an incomplete sequence at the end of the input for the next Feed.
    private void HoldIncomplete(ReadOnlySpan<char> tail)
    {
        // A runaway unterminated sequence is dropped rather than held.
        if (tail.Length <= PendingMaxChars) _pendingInput = tail.ToString();
    }

    private void FeedCore(ReadOnlySpan<char> text)
    {
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '\n') { LineFeed(carriageReturn: true); i++; }
            else if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') { LineFeed(carriageReturn: true); i += 2; }
                else
                {
                    // Bare CR: col 0, row content kept. ConPTY's redraw
                    // bursts include bare CR around lines not re-emitted
                    // yet, so clearing here would corrupt the baseline.
                    WrapPending = false;
                    CurCol = 0;
                    i++;
                }
            }
            else if (c == '\b') { WrapPending = false; if (CurCol > 0) CurCol--; i++; }
            else if (c == '\t')
            {
                WrapPending = false;
                CurCol = Math.Min(((CurCol / 8) + 1) * 8, _cols - 1);
                i++;
            }
            else if (c == '\x1b')
            {
                int next = ParseEscape(text, i);
                if (next < 0) { HoldIncomplete(text[i..]); return; }
                i = next;
            }
            else if (c < ' ' || c == '\x7f') { i++; /* drop other C0 / DEL */ }
            else if (char.IsHighSurrogate(c) && i + 1 == text.Length) { HoldIncomplete(text[i..]); return; }
            else if (char.IsHighSurrogate(c) && char.IsLowSurrogate(text[i + 1]))
            {
                int cp = char.ConvertToUtf32(c, text[i + 1]);
                Print(c, new string(text.Slice(i, 2)), TerminalWidth.Of(cp));
                i += 2;
            }
            else if (char.IsSurrogate(c)) { i++; /* lone surrogate */ }
            else { Print(c, null, TerminalWidth.Of(c)); i++; }
        }
    }

    public void Feed(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        Feed(text.AsSpan());
    }

    /// <summary>
    /// Finish the output and return it: scrolled-off rows and screen rows
    /// the command changed, as logical lines (continuation rows joined).
    /// Pre-command baseline rows the command did not change are skipped.
    /// pwsh continuation-prompt lines ("&gt;&gt;", "&gt;&gt; ...") are dropped
    /// as line-editor noise. Returns "" when the lines went to a sink other
    /// than the in-memory one; read them from that sink instead.
    /// </summary>
    public string Render()
    {
        Flush();
        return _sink is StringLineSink s ? s.Text : "";
    }

    /// <summary>
    /// Finish the output: send the screen's changed rows (and the line still
    /// being assembled) to the sink. Further input is ignored. Idempotent.
    /// </summary>
    public void Flush()
    {
        if (_flushed) return;
        _flushed = true;
        _pendingInput = null;   // an escape cut off at the very end is dropped

        // An SGR still pending at end of input (`'HELLO'\r\n\e[m`) must
        // not be lost.
        FlushPendingSgrAsTrailing();

        if (_altEverEntered && !_sawLine)
        {
            // The alt-entry point isn't tracked; with nothing output yet
            // the placeholder goes first, otherwise before the screen.
            EmitLine(AltScreenPlaceholder, blank: false);
        }
        else if (_altEverEntered)
        {
            FinishPendingLine();
            EmitLine(AltScreenPlaceholder, blank: false);
        }

        foreach (var row in _screen) ProcessRow(MakeRowText(row));
        FinishPendingLine();
        // Blank lines still held are trailing: dropped.
        _heldBlankLines.Clear();
    }

    // Text of one row, for logical-line assembly. Full is null for a
    // baseline row the command did not change (not output).
    private RowText MakeRowText(Row row)
    {
        if (!RowDiffersFromBaseline(row))
            return row.OpenBlank
                ? new RowText("", "", false, true, false, false)
                : new RowText(null, null, row.ContinuedFromAbove, true, false, false);
        var full = RenderRow(row, trim: false);
        var trimmed = RenderRow(row, trim: true);
        return new RowText(full, trimmed == full ? full : trimmed, row.ContinuedFromAbove,
            trimmed.Length == 0 || IsBlank(row), EndsWithPad(row), StartsWide(row));
    }

    // Next row in output order. Decides how the pending row ends: joined
    // to this one (it continues the pending row) or as the end of a line.
    private void ProcessRow(RowText row)
    {
        if (row.Full == null)
        {
            FinishPendingLine();
            return;
        }
        if (_pendRow is { } pend)
        {
            if (row.ContinuedFromAbove)
            {
                // A wide character that couldn't start in the pending row's
                // last column left a padding blank there.
                if (pend.EndsWithPad && row.StartsWide) _lineBuf.Append(pend.Full.AsSpan(0, pend.Full!.Length - 1));
                else _lineBuf.Append(pend.Full);
                _lineBlank &= pend.Blank;
            }
            else
            {
                FinishPendingLine();
            }
        }
        _pendRow = row;
    }

    // End the logical line in progress with the pending row (trimmed).
    private void FinishPendingLine()
    {
        if (_pendRow is not { } pend) return;
        _pendRow = null;
        _lineBuf.Append(pend.Trimmed);
        _lineBlank &= pend.Blank;
        var line = _lineBuf.ToString();
        bool blank = _lineBlank;
        _lineBuf.Clear();
        _lineBlank = true;
        if (line == ">>" || line.StartsWith(">> ", StringComparison.Ordinal)) return;
        EmitLine(line, blank);
    }

    // Blank lines at the start are dropped (bash's enter-key leaves one);
    // blank lines are held until a non-blank one follows, so the ones at
    // the end are dropped by Flush.
    private void EmitLine(string line, bool blank)
    {
        if (blank)
        {
            if (!_sawLine) return;
            _heldBlankLines.Add(line);
            // A huge run of blank lines isn't kept in memory to see whether
            // it trails: past this many, they go out.
            if (_heldBlankLines.Count >= 10_000)
            {
                foreach (var held in _heldBlankLines) _sink.Append(held);
                _heldBlankLines.Clear();
            }
            return;
        }
        foreach (var held in _heldBlankLines) _sink.Append(held);
        _heldBlankLines.Clear();
        _sink.Append(line);
        _sawLine = true;
    }


    // ---- internals ----

    private struct Cell
    {
        public char Ch;           // the character (a high surrogate when Ext is set)
        public string? Ext;       // full text when not one BMP char (surrogate pair, combining marks)
        public bool Cont;         // second cell of a wide character
        public string? SgrPrefix;

        public static Cell Blank => new() { Ch = ' ' };
        public static Cell Continuation => new() { Ch = ' ', Cont = true };
    }

    private sealed class Row
    {
        public List<Cell> Cells { get; } = new();
        public string? TrailingSgr;
        public bool ContinuedFromAbove;

        // Snapshot of cells when this row was loaded from the baseline.
        // Null for rows the command's output created (always output).
        public Cell[]? BaselineCells;

        // An empty baseline row below the command's starting row. Left
        // untouched between two output rows, it is a blank line of the
        // output: ConPTY sends blank lines as a cursor move over the rows,
        // not as line feeds.
        public bool OpenBlank;
    }

    // EndsWithPad: the row fills the screen width and its last cell is a
    // plain blank. StartsWide: its first character is two cells wide. When
    // such a row continues onto one that starts wide, the blank is the
    // padding a wide character leaves when it can't start in the last
    // column (ConPTY writes a space there), not text.
    private readonly record struct RowText(string? Full, string? Trimmed, bool ContinuedFromAbove, bool Blank, bool EndsWithPad, bool StartsWide);

    private bool EndsWithPad(Row r)
    {
        if (!_bounded || r.Cells.Count != _cols || r.TrailingSgr != null) return false;
        var last = r.Cells[^1];
        return last.Ch == ' ' && last.Ext == null && !last.Cont && last.SgrPrefix == null;
    }

    private static bool StartsWide(Row r) => r.Cells.Count > 1 && r.Cells[1].Cont;

    private static bool IsBlank(Row r)
    {
        foreach (var cell in r.Cells)
            if (cell.Ch != ' ' || cell.Ext != null) return false;
        return r.TrailingSgr == null;
    }

    private static bool RowDiffersFromBaseline(Row r)
    {
        if (r.BaselineCells == null) return true;

        // Compare visible content, ignoring trailing blanks: ConPTY's
        // repaint is "write content + \e[K", which removes trailing cells
        // here while the baseline is padded to the full width. SGR is
        // ignored too: repaints often re-assert colors around content
        // that was uncolored in the snapshot.
        int curLast = LastNonBlankIndex(r.Cells);
        int baseLast = LastNonBlankIndex(r.BaselineCells);
        if (curLast != baseLast) return true;
        for (int i = 0; i <= curLast; i++)
        {
            var a = r.Cells[i];
            var b = r.BaselineCells[i];
            if (a.Ch != b.Ch || a.Cont != b.Cont || !string.Equals(a.Ext, b.Ext, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static int LastNonBlankIndex(IReadOnlyList<Cell> cells)
    {
        int last = cells.Count - 1;
        while (last >= 0 && cells[last].Ch == ' ' && cells[last].Ext == null) last--;
        return last;
    }

    // Columns to leave out at the start of a row: the snapshot's prompt,
    // when the row still shows it unchanged.
    private int PromptCols(Row r)
    {
        if (!ReferenceEquals(r, _promptRow) || r.BaselineCells == null) return 0;
        if (r.Cells.Count < _promptCols || r.BaselineCells.Length < _promptCols) return 0;
        for (int i = 0; i < _promptCols; i++)
        {
            var a = r.Cells[i];
            var b = r.BaselineCells[i];
            if (a.Ch != b.Ch || a.Cont != b.Cont || !string.Equals(a.Ext, b.Ext, StringComparison.Ordinal))
                return 0;
        }
        return _promptCols;
    }

    private string RenderRow(Row r, bool trim) => RenderRow(r, trim, PromptCols(r));

    // Row text with SGR prefixes, from column `startCol`. trim: drop
    // trailing blank cells (cells that carry an SGR prefix are kept so a
    // color reset isn't lost).
    private static string RenderRow(Row r, bool trim, int startCol)
    {
        int last = r.Cells.Count - 1;
        if (trim)
        {
            while (last >= 0 && r.Cells[last].Ch == ' ' && r.Cells[last].Ext == null && r.Cells[last].SgrPrefix == null)
                last--;
        }
        if (last < 0 && r.TrailingSgr == null) return "";

        var sb = new StringBuilder(last + 1);
        for (int i = startCol; i <= last; i++)
        {
            var cell = r.Cells[i];
            if (cell.SgrPrefix != null) sb.Append(cell.SgrPrefix);
            if (cell.Cont) continue;
            if (cell.Ext != null) sb.Append(cell.Ext); else sb.Append(cell.Ch);
        }
        if (r.TrailingSgr != null) sb.Append(r.TrailingSgr);
        return sb.ToString();
    }

    // Active-buffer state (main vs alt).
    private List<Row> Rows => _altActive ? (_altRows ??= NewScreenRows()) : _screen;
    private int CurRow { get => _altActive ? _altRow : _row; set { if (_altActive) _altRow = value; else _row = value; } }
    private int CurCol { get => _altActive ? _altCol : _col; set { if (_altActive) _altCol = value; else _col = value; } }
    private bool WrapPending { get => _altActive ? _altWrapPending : _wrapPending; set { if (_altActive) _altWrapPending = value; else _wrapPending = value; } }
    private ref string? PendingSgr => ref (_altActive ? ref _altPendingSgr : ref _pendingSgr);

    private List<Row> NewScreenRows()
    {
        var rows = new List<Row>();
        int n = _bounded ? _height : 1;
        for (int i = 0; i < n; i++) rows.Add(new Row());
        return rows;
    }

    // Unbounded mode: make sure CurRow exists (rows grow on demand).
    private void EnsureRow(int targetRow)
    {
        if (targetRow < 0) targetRow = 0;
        if (_bounded)
        {
            CurRow = Math.Min(targetRow, _height - 1);
            return;
        }
        var rows = Rows;
        if (targetRow >= MaxRows) targetRow = MaxRows - 1;
        while (rows.Count <= targetRow) rows.Add(new Row());
        CurRow = targetRow;
    }

    private Row CurrentRow
    {
        get
        {
            if (!_bounded) EnsureRow(CurRow);
            return Rows[CurRow];
        }
    }

    /// <summary>
    /// Line feed. <paramref name="carriageReturn"/>: also go to col 0 (bare
    /// LF and CRLF both do, see the class doc; IND does not).
    /// </summary>
    private void LineFeed(bool carriageReturn)
    {
        // Deliberately NOT flushing the pending SGR: an SGR set right
        // before CRLF usually colors the first cell of the next line
        // (Node.js REPL writes \e[32m before \r\n).
        WrapPending = false;
        if (carriageReturn) CurCol = 0;
        MoveDown();
        // An explicit line feed starts a new logical line: the row it
        // lands on is not a continuation, whatever the snapshot said.
        CurrentRow.ContinuedFromAbove = false;
    }

    // Move the cursor one row down, scrolling at the bottom margin.
    private void MoveDown()
    {
        if (!_bounded)
        {
            var rows = Rows;
            if (CurRow + 1 >= MaxRows)
            {
                rows.RemoveAt(0);
                if (!_altActive) _droppedUnboundedRows++;
                EnsureRow(MaxRows - 1);
            }
            else
            {
                EnsureRow(CurRow + 1);
            }
            return;
        }
        if (CurRow == _scrollBottom) ScrollUp();
        else if (CurRow < _height - 1) CurRow++;
    }

    // Scroll the scroll region up one row. On the main screen with the
    // region at the top, the top row leaves the screen for good: move it
    // to the scrollback.
    private void ScrollUp()
    {
        var rows = Rows;
        var top = rows[_scrollTop];
        rows.RemoveAt(_scrollTop);
        rows.Insert(_scrollBottom, new Row());
        if (!_altActive && _scrollTop == 0) PushScrollback(top);
    }

    private void ScrollDown()
    {
        var rows = Rows;
        rows.RemoveAt(_scrollBottom);
        rows.Insert(_scrollTop, new Row());
    }

    // The top row left the screen for good: its line can be assembled now.
    private void PushScrollback(Row row) => ProcessRow(MakeRowText(row));

    // Auto-wrap: the pending wrap fires on the next printable character.
    private void Wrap()
    {
        WrapPending = false;
        CurCol = 0;
        MoveDown();
        CurrentRow.ContinuedFromAbove = true;
    }

    /// <summary>
    /// Print one character of display width <paramref name="width"/> at the
    /// cursor. <paramref name="ext"/> is its text when it is not the single
    /// BMP char <paramref name="ch"/>.
    /// </summary>
    private void Print(char ch, string? ext, int width)
    {
        if (width == 0)
        {
            AppendToPreviousCell(ext ?? ch.ToString());
            return;
        }
        if (_bounded && width > _cols) width = 1;

        if (WrapPending) Wrap();
        // A wide character doesn't fit in the last column: it wraps first,
        // leaving that column blank (ConPTY writes a space there itself).
        if (_bounded && width == 2 && CurCol == _cols - 1) Wrap();
        if (!_bounded && CurCol + width > _cols) return;

        var row = CurrentRow;
        var cells = row.Cells;
        if (!PadTo(cells, CurCol)) CurCol = cells.Count;

        var prefix = PendingSgr;
        PendingSgr = null;

        int col = CurCol;
        ClearWideRemnants(cells, col, width);
        SetCell(cells, col, ResolveCell(cells, col, ch, ext, prefix));
        if (width == 2) SetCell(cells, col + 1, Cell.Continuation);

        int next = col + width;
        if (_bounded && next >= _cols)
        {
            CurCol = _cols - 1;
            WrapPending = true;
        }
        else
        {
            CurCol = next;
        }
    }

    // SGR resolution on overwrite: a new SGR wins; rewriting the same char
    // with no new SGR keeps the cell's SGR (ConPTY repaints must not
    // create a diff); a different char with no new SGR drops the old SGR
    // (it belonged to the old char; e.g. Write-Progress's reverse video
    // must not leak into text written over the bar).
    private static Cell ResolveCell(List<Cell> cells, int col, char ch, string? ext, string? prefix)
    {
        string? sgr = prefix;
        if (sgr == null && col < cells.Count)
        {
            var existing = cells[col];
            if (!existing.Cont && existing.Ch == ch && string.Equals(existing.Ext, ext, StringComparison.Ordinal))
                sgr = existing.SgrPrefix;
        }
        return new Cell { Ch = ch, Ext = ext, SgrPrefix = sgr };
    }

    private static void SetCell(List<Cell> cells, int col, Cell cell)
    {
        if (col < cells.Count) cells[col] = cell;
        else cells.Add(cell);
    }

    // Writing `width` cells at `col` must not leave half a wide character:
    // blank the other half of any wide character it overlaps.
    private static void ClearWideRemnants(List<Cell> cells, int col, int width)
    {
        if (col < cells.Count && cells[col].Cont && col > 0)
            cells[col - 1] = Cell.Blank;
        int end = col + width - 1;
        if (end < cells.Count && end + 1 < cells.Count && cells[end + 1].Cont)
            cells[end + 1] = Cell.Blank;
    }

    // A zero-width character (combining mark, ZWJ, variation selector)
    // joins the character before the cursor.
    private void AppendToPreviousCell(string text)
    {
        var cells = CurrentRow.Cells;
        int col = WrapPending ? CurCol : CurCol - 1;
        if (col >= cells.Count) col = cells.Count - 1;
        while (col >= 0 && cells[col].Cont) col--;
        if (col < 0) return;
        var cell = cells[col];
        cell.Ext = (cell.Ext ?? cell.Ch.ToString()) + text;
        cells[col] = cell;
    }

    /// <summary>
    /// Append blank cells until the row reaches <paramref name="col"/>,
    /// within <see cref="MaxPaddingCells"/>. False if the budget ran out
    /// first; the row then ends short of <paramref name="col"/>.
    /// </summary>
    private bool PadTo(List<Cell> cells, int col)
    {
        int gap = col - cells.Count;
        if (gap <= 0) return true;
        int n = Math.Min(gap, _paddingBudget);
        if (n > 0)
        {
            _paddingBudget -= n;
            cells.AddRange(Enumerable.Repeat(Cell.Blank, n));
        }
        return n == gap;
    }

    private void RecordSgr(string sgrSequence)
    {
        ref string? slot = ref PendingSgr;
        slot = slot is null ? sgrSequence : slot + sgrSequence;
    }

    private void FlushPendingSgrAsTrailing()
    {
        ref string? slot = ref PendingSgr;
        if (slot is null) return;
        var sgr = slot;
        slot = null;
        // Attach to the last row with visible content rather than the
        // cursor row: after a trailing CRLF the cursor sits on a fresh
        // empty row, but the SGR belongs after the text before it.
        var rows = Rows;
        for (int r = rows.Count - 1; r >= 0; r--)
        {
            if (rows[r].Cells.Count > 0 || rows[r].TrailingSgr != null || r == 0)
            {
                if (!_altActive && r == 0 && rows[0].Cells.Count == 0 && rows[0].TrailingSgr == null
                    && AttachToScrollback(sgr))
                    return;
                rows[r].TrailingSgr = rows[r].TrailingSgr is null ? sgr : rows[r].TrailingSgr + sgr;
                return;
            }
        }
    }

    // The screen is empty but output scrolled off: the SGR belongs after
    // the last line with text, which may still be being assembled.
    private bool AttachToScrollback(string sgr)
    {
        if (_pendRow is { } pend)
        {
            _pendRow = pend with { Full = pend.Full + sgr, Trimmed = pend.Trimmed + sgr, Blank = false };
            return true;
        }
        return _sink.AppendToLastLine(sgr);
    }

    private void EraseLine(int mode)
    {
        var row = CurrentRow;
        var cells = row.Cells;
        int col = CurCol;
        if (mode == 0)
        {
            if (col < cells.Count)
            {
                if (cells[col].Cont && col > 0) cells[col - 1] = Cell.Blank;
                cells.RemoveRange(col, cells.Count - col);
            }
            row.TrailingSgr = null;
        }
        else if (mode == 1)
        {
            int end = Math.Min(col + 1, cells.Count);
            for (int i = 0; i < end; i++) cells[i] = Cell.Blank;
            if (end < cells.Count && cells[end].Cont) cells[end] = Cell.Blank;
        }
        else if (mode == 2)
        {
            cells.Clear();
            row.TrailingSgr = null;
        }
    }

    private void EraseDisplay(int mode)
    {
        var rows = Rows;
        if (mode == 0)
        {
            EraseLine(0);
            for (int r = CurRow + 1; r < rows.Count; r++) ClearRow(rows[r]);
        }
        else if (mode == 1)
        {
            for (int r = 0; r < CurRow; r++) ClearRow(rows[r]);
            EraseLine(1);
        }
        else if (mode == 2 || mode == 3)
        {
            foreach (var r in rows) ClearRow(r);
            PendingSgr = null;
            // Unbounded rows aren't a screen; ED 2 there starts over at the
            // top, as the cursor of a cleared screen would.
            if (!_bounded) { CurRow = 0; CurCol = 0; }
        }
    }

    private static void ClearRow(Row row)
    {
        row.Cells.Clear();
        row.TrailingSgr = null;
        row.ContinuedFromAbove = false;
    }

    private void EraseChars(int n)
    {
        var cells = CurrentRow.Cells;
        n = Math.Max(1, n);
        int end = Math.Min(CurCol + n, cells.Count);
        if (CurCol < cells.Count && cells[CurCol].Cont && CurCol > 0) cells[CurCol - 1] = Cell.Blank;
        for (int i = CurCol; i < end; i++) cells[i] = Cell.Blank;
        if (end < cells.Count && cells[end].Cont) cells[end] = Cell.Blank;
    }

    private void DeleteChars(int n)
    {
        var cells = CurrentRow.Cells;
        n = Math.Max(1, n);
        if (CurCol >= cells.Count) return;
        if (cells[CurCol].Cont && CurCol > 0) cells[CurCol - 1] = Cell.Blank;
        int actual = Math.Min(n, cells.Count - CurCol);
        cells.RemoveRange(CurCol, actual);
        if (CurCol < cells.Count && cells[CurCol].Cont) cells[CurCol] = Cell.Blank;
    }

    private void InsertChars(int n)
    {
        var cells = CurrentRow.Cells;
        if (!PadTo(cells, CurCol)) CurCol = cells.Count;
        n = Math.Min(Math.Max(1, n), Math.Min(_paddingBudget, _cols - CurCol));
        if (n <= 0) return;
        _paddingBudget -= n;
        if (CurCol < cells.Count && cells[CurCol].Cont && CurCol > 0) cells[CurCol - 1] = Cell.Blank;
        cells.InsertRange(CurCol, Enumerable.Repeat(Cell.Blank, n));
        // Characters pushed past the right margin are lost.
        if (_bounded && cells.Count > _cols) cells.RemoveRange(_cols, cells.Count - _cols);
    }

    private void InsertLines(int n)
    {
        n = Math.Max(1, n);
        var rows = Rows;
        if (!_bounded)
        {
            EnsureRow(CurRow);
            for (int i = 0; i < n && rows.Count < MaxRows; i++) rows.Insert(CurRow, new Row());
            return;
        }
        if (CurRow < _scrollTop || CurRow > _scrollBottom) return;
        n = Math.Min(n, _scrollBottom - CurRow + 1);
        for (int i = 0; i < n; i++)
        {
            rows.RemoveAt(_scrollBottom);
            rows.Insert(CurRow, new Row());
        }
        CurCol = 0;
    }

    private void DeleteLines(int n)
    {
        n = Math.Max(1, n);
        var rows = Rows;
        if (!_bounded)
        {
            EnsureRow(CurRow);
            int actual = Math.Min(n, rows.Count - CurRow);
            if (actual > 0) rows.RemoveRange(CurRow, actual);
            if (rows.Count == 0) rows.Add(new Row());
            if (CurRow >= rows.Count) CurRow = rows.Count - 1;
            return;
        }
        if (CurRow < _scrollTop || CurRow > _scrollBottom) return;
        n = Math.Min(n, _scrollBottom - CurRow + 1);
        for (int i = 0; i < n; i++)
        {
            rows.RemoveAt(CurRow);
            rows.Insert(_scrollBottom, new Row());
        }
        CurCol = 0;
    }

    private void SetScrollRegion(int top1, int bottom1)
    {
        if (!_bounded) return;
        int top = Math.Clamp(top1 - 1, 0, _height - 1);
        int bottom = Math.Clamp(bottom1 - 1, 0, _height - 1);
        if (top >= bottom) { top = 0; bottom = _height - 1; }
        _scrollTop = top;
        _scrollBottom = bottom;
        WrapPending = false;
        CurRow = 0;
        CurCol = 0;
    }

    private void ReverseIndex()
    {
        WrapPending = false;
        if (!_bounded) { if (CurRow > 0) CurRow--; return; }
        if (CurRow == _scrollTop) ScrollDown();
        else if (CurRow > 0) CurRow--;
    }

    private void SaveCursor() { _savedRow = CurRow; _savedCol = CurCol; }

    private void RestoreCursor()
    {
        WrapPending = false;
        EnsureRow(_savedRow);
        CurCol = Math.Min(_savedCol, _cols - 1);
    }

    private void EnterAlt()
    {
        if (_altActive) return;
        _altReturnRow = _row;
        _altReturnCol = _col;
        _altActive = true;
        _altEverEntered = true;
        _altRows = NewScreenRows();
        _altRow = 0;
        _altCol = 0;
        _altWrapPending = false;
        _altPendingSgr = null;
    }

    private void ExitAlt()
    {
        if (!_altActive) return;
        _altActive = false;
        _altRows = null;       // discard; only the placeholder reaches output
        _altPendingSgr = null;
        // ConPTY's post-exit repaint addresses main-screen cells that
        // already hold their values, so it creates no diff.
        _row = _altReturnRow;
        _col = _altReturnCol;
        _wrapPending = false;
    }

    // Cursor moves. Bounded: clamped to the screen. Unbounded: rows grow,
    // and an absolute row never goes above the current row.
    private void MoveCursorTo(int row, int col)
    {
        WrapPending = false;
        if (_bounded) CurRow = Math.Clamp(row, 0, _height - 1);
        else EnsureRow(row);
        CurCol = Math.Clamp(col, 0, _cols - 1);
    }

    private int AbsoluteRow(int row1) => _bounded || _altActive
        ? row1 - 1
        : Math.Max(CurRow, row1 - 1);

    private int ParseEscape(ReadOnlySpan<char> input, int start)
    {
        // Returns -1 when the sequence continues past the end of the input.
        int i = start + 1;
        if (i >= input.Length) return -1;

        char next = input[i];
        if (next == '[')
        {
            int paramStart = i + 1;
            int j = paramStart;
            while (j < input.Length && input[j] >= 0x30 && input[j] <= 0x3f) j++;
            var paramsSpan = j > paramStart ? input.Slice(paramStart, j - paramStart) : ReadOnlySpan<char>.Empty;
            while (j < input.Length && input[j] >= 0x20 && input[j] <= 0x2f) j++;
            if (j >= input.Length) return -1;
            char final = input[j];
            ApplyCsi(paramsSpan, final, input, start, j);
            return j + 1;
        }
        if (next == ']')
        {
            int payloadStart = i + 1;
            int j = payloadStart;
            int payloadEnd = -1;
            int terminatorLen = 0;
            while (j < input.Length)
            {
                if (input[j] == '\x07') { payloadEnd = j; terminatorLen = 1; break; }
                if (input[j] == '\x1b' && j + 1 < input.Length && input[j + 1] == '\\') { payloadEnd = j; terminatorLen = 2; break; }
                j++;
            }
            if (payloadEnd < 0) return -1; // terminator not here yet

            // OSC 8 hyperlink: `8 ; <params> ; <URI>`. A non-empty URI opens
            // a link, an empty one closes it; on close the URI is written as
            // `<URI>` so the destination survives the plain-text response.
            // Every other OSC (title, cwd, our 633 markers) is dropped.
            var payload = input.Slice(payloadStart, payloadEnd - payloadStart);
            if (payload.Length >= 2 && payload[0] == '8' && payload[1] == ';')
            {
                int secondSemicolon = payload.Slice(2).IndexOf(';');
                if (secondSemicolon >= 0)
                {
                    var uri = payload.Slice(2 + secondSemicolon + 1);
                    if (uri.Length > 0)
                    {
                        _pendingHyperlinkUrl = uri.ToString();
                    }
                    else if (!string.IsNullOrEmpty(_pendingHyperlinkUrl))
                    {
                        var url = _pendingHyperlinkUrl;
                        _pendingHyperlinkUrl = null;
                        FeedCore(("<" + url + ">").AsSpan());
                    }
                }
            }
            return payloadEnd + terminatorLen;
        }
        if (next == '(' || next == ')') return i + 1 < input.Length ? i + 2 : -1;
        if (next == '7') { SaveCursor(); return i + 1; }
        if (next == '8') { RestoreCursor(); return i + 1; }
        if (next == 'D') { LineFeed(carriageReturn: false); return i + 1; }   // IND
        if (next == 'E') { LineFeed(carriageReturn: true); return i + 1; }    // NEL
        if (next == 'M') { ReverseIndex(); return i + 1; }                    // RI
        return i + 1;
    }

    private void ApplyCsi(ReadOnlySpan<char> paramsSpan, char final, ReadOnlySpan<char> fullInput, int seqStart, int finalIdx)
    {
        if (paramsSpan.Length > 0 && paramsSpan[0] == '?')
        {
            var modeSpan = paramsSpan.Slice(1);
            if (modeSpan.SequenceEqual("1049".AsSpan())
                || modeSpan.SequenceEqual("1047".AsSpan())
                || modeSpan.SequenceEqual("47".AsSpan()))
            {
                if (final == 'h') EnterAlt();
                else if (final == 'l') ExitAlt();
            }
            return;
        }

        int n1 = Math.Max(1, GetParam(paramsSpan, 0, 1));
        switch (final)
        {
            case 'A': MoveCursorTo(Math.Max(0, CurRow - n1), CurCol); break;
            case 'B': MoveCursorTo(CurRow + n1, CurCol); break;
            case 'C': MoveCursorTo(CurRow, Math.Min(_cols - 1, CurCol + n1)); break;
            case 'D': MoveCursorTo(CurRow, Math.Max(0, CurCol - n1)); break;
            case 'E': MoveCursorTo(CurRow + n1, 0); break;
            case 'F': MoveCursorTo(Math.Max(0, CurRow - n1), 0); break;
            case 'G': MoveCursorTo(CurRow, GetParam(paramsSpan, 0, 1) - 1); break;
            case 'H':
            case 'f':
                MoveCursorTo(AbsoluteRow(GetParam(paramsSpan, 0, 1)), GetParam(paramsSpan, 1, 1) - 1);
                break;
            case 'd': MoveCursorTo(AbsoluteRow(GetParam(paramsSpan, 0, 1)), CurCol); break;
            case 'K': WrapPending = false; EraseLine(GetParam(paramsSpan, 0, 0)); break;
            case 'J': WrapPending = false; EraseDisplay(GetParam(paramsSpan, 0, 0)); break;
            case 'X': WrapPending = false; EraseChars(GetParam(paramsSpan, 0, 1)); break;
            case 'P': WrapPending = false; DeleteChars(GetParam(paramsSpan, 0, 1)); break;
            case '@': WrapPending = false; InsertChars(GetParam(paramsSpan, 0, 1)); break;
            case 'L': WrapPending = false; InsertLines(GetParam(paramsSpan, 0, 1)); break;
            case 'M': WrapPending = false; DeleteLines(GetParam(paramsSpan, 0, 1)); break;
            case 'S': for (int k = 0; k < Math.Min(n1, _height); k++) if (_bounded) ScrollUp(); break;
            case 'T': for (int k = 0; k < Math.Min(n1, _height); k++) if (_bounded) ScrollDown(); break;
            case 'r': SetScrollRegion(GetParam(paramsSpan, 0, 1), GetParam(paramsSpan, 1, _height)); break;
            case 's': SaveCursor(); break;
            case 'u': RestoreCursor(); break;
            case 'm':
                RecordSgr(fullInput.Slice(seqStart, finalIdx - seqStart + 1).ToString());
                break;
        }
    }

    private static int GetParam(ReadOnlySpan<char> paramsSpan, int idx, int def)
    {
        int count = 0;
        int start = 0;
        for (int k = 0; k <= paramsSpan.Length; k++)
        {
            if (k == paramsSpan.Length || paramsSpan[k] == ';')
            {
                if (count == idx)
                {
                    int len = k - start;
                    if (len == 0) return def;
                    return int.TryParse(paramsSpan.Slice(start, len), out var n) ? n : def;
                }
                count++;
                start = k + 1;
            }
        }
        return def;
    }
}
