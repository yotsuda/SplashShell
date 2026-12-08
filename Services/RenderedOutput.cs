using System.Text;

namespace SplashShell.Services;

/// <summary>
/// Where <see cref="CommandOutputRenderer"/> sends finished logical lines,
/// in output order. Blank lines at the start and end are already removed.
/// </summary>
internal interface IRenderedLineSink
{
    void Append(string line);

    /// <summary>
    /// Append <paramref name="text"/> to the most recent line (an SGR that
    /// arrived after the last visible text). False when there is no line.
    /// </summary>
    bool AppendToLastLine(string text);

    /// <summary>True if the sink dropped lines at the start to stay bounded.</summary>
    bool DroppedLines { get; }
}

/// <summary>
/// In-memory sink: the whole output as one string. Keeps at most
/// <see cref="CommandOutputRenderer.MaxRows"/> lines, dropping the oldest.
/// </summary>
internal sealed class StringLineSink : IRenderedLineSink
{
    private readonly List<string> _lines = new();

    public bool DroppedLines { get; private set; }

    public string Text => string.Join("\n", _lines);

    public void Append(string line)
    {
        _lines.Add(line);
        if (_lines.Count > CommandOutputRenderer.MaxRows)
        {
            // Drop a tenth at once so dropping stays cheap per line.
            _lines.RemoveRange(0, CommandOutputRenderer.MaxRows / 10);
            DroppedLines = true;
        }
    }

    public bool AppendToLastLine(string text)
    {
        if (_lines.Count == 0) return false;
        _lines[^1] += text;
        return true;
    }
}

/// <summary>
/// Sink for a command's output while it runs, so output of any length is
/// kept without holding it in memory. The first <see cref="HeadBudgetChars"/>
/// stay in memory as lines (an output that fits is handled as one string,
/// the same way as before). Lines past that go to a private scratch file,
/// up to <see cref="MaxBodyChars"/>; past that only their count is kept,
/// with the last <see cref="TailKeepChars"/> for the preview. The most
/// recent line is held back so the end can still be trimmed or get an SGR.
///
/// The worker turns a spilled store into the saved output file with
/// <see cref="OutputTruncationHelper.ProcessStreamed"/>: the head after the
/// start-of-output transforms (input echo removal and the rest), then the
/// scratch file, then the last line.
/// </summary>
internal sealed class RenderedOutputStore : IRenderedLineSink, IDisposable
{
    /// <summary>Chars kept in memory before lines go to the scratch file.</summary>
    public const int HeadBudgetChars = 1024 * 1024;

    /// <summary>
    /// Most chars written to the scratch file (UTF-16, so twice the bytes);
    /// the saved output file is bounded by about this much too.
    /// </summary>
    public const long MaxBodyChars = 32L * 1024 * 1024;

    /// <summary>Chars of the latest body text kept for the preview.</summary>
    public const int TailKeepChars = 4096;

    private const string ScratchPrefix = "splashshell_rendered_";
    private const string ScratchSuffix = ".bin";

    private readonly object _lock = new();
    private readonly ICaptureScratchStore _scratchStore;
    private readonly int _headBudget;
    private readonly long _maxBody;

    private readonly List<string> _head = new();
    private long _headChars;
    private string? _last;

    private IDisposableStream? _body;
    private string? _bodyPath;
    private long _bodyChars;
    private long _omittedChars;
    private readonly StringBuilder _tail = new();
    private bool _disposed;

    public RenderedOutputStore()
        : this(DefaultCaptureScratchStore.Instance, HeadBudgetChars, MaxBodyChars) { }

    public RenderedOutputStore(ICaptureScratchStore scratchStore, int headBudget, long maxBody)
    {
        _scratchStore = scratchStore ?? throw new ArgumentNullException(nameof(scratchStore));
        _headBudget = headBudget;
        _maxBody = maxBody;
    }

    public bool DroppedLines => false;

    /// <summary>True once lines went past the head into the scratch file.</summary>
    public bool Spilled { get { lock (_lock) return _bodyPath != null; } }

    /// <summary>Chars of body text written to the scratch file.</summary>
    public long BodyChars { get { lock (_lock) return _bodyChars; } }

    /// <summary>Chars of body text past <see cref="MaxBodyChars"/>, not kept.</summary>
    public long OmittedChars { get { lock (_lock) return _omittedChars; } }

    public void Append(string line)
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (_last != null) Commit(_last);
            _last = line;
        }
    }

    public bool AppendToLastLine(string text)
    {
        lock (_lock)
        {
            if (_last == null) return false;
            _last += text;
            return true;
        }
    }

    // A line before the latest: into the head while it has room, else the
    // body. Once the body has started every later line goes there, so
    // the order is kept.
    private void Commit(string line)
    {
        if (_bodyPath == null && _headChars + line.Length + 1 <= _headBudget)
        {
            _head.Add(line);
            _headChars += line.Length + 1;
            return;
        }

        // Body lines get the per-line transform here; the head gets the
        // whole-output transforms when the worker finishes.
        var text = CommandOutputFinalizer.ReplaceTempfilePaths(line) + "\n";
        if (_bodyChars + text.Length <= _maxBody)
        {
            if (_body == null)
            {
                var (path, stream) = _scratchStore.CreateScratch(ScratchPrefix, ScratchSuffix);
                _bodyPath = path;
                _body = stream;
            }
            _body.WriteChars(text.AsSpan());
            _bodyChars += text.Length;
        }
        else
        {
            _bodyPath ??= "";   // spilled, though nothing fit in the body
            _omittedChars += text.Length;
        }

        _tail.Append(text);
        if (_tail.Length > 2 * TailKeepChars) _tail.Remove(0, _tail.Length - TailKeepChars);
    }

    /// <summary>
    /// The whole output as one string. Only for a store that did not spill.
    /// </summary>
    public string Text
    {
        get
        {
            lock (_lock)
            {
                if (_bodyPath != null) throw new InvalidOperationException("Output spilled; use the streamed path.");
                return _last == null ? string.Join("\n", _head) : string.Join("\n", _head.Append(_last));
            }
        }
    }

    /// <summary>The lines kept in memory, joined (spilled store).</summary>
    public string HeadText { get { lock (_lock) return string.Join("\n", _head); } }

    /// <summary>The held last line ("" when there is none).</summary>
    public string LastLine { get { lock (_lock) return _last ?? ""; } }

    /// <summary>The end of the body text (ends with "\n"), for the preview.</summary>
    public string TailText
    {
        get
        {
            lock (_lock)
            {
                int n = Math.Min(_tail.Length, TailKeepChars);
                return _tail.ToString(_tail.Length - n, n);
            }
        }
    }

    /// <summary>Write the body text, in order, to <paramref name="writer"/>.</summary>
    public void CopyBodyTo(TextWriter writer)
    {
        lock (_lock)
        {
            if (_body == null) return;
            var buf = new char[64 * 1024];
            for (long pos = 0; pos < _bodyChars; pos += buf.Length)
            {
                int n = (int)Math.Min(buf.Length, _bodyChars - pos);
                _body.ReadChars(pos, buf.AsSpan(0, n));
                writer.Write(buf, 0, n);
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            try { _body?.Dispose(); } catch { /* best effort */ }
            if (!string.IsNullOrEmpty(_bodyPath))
            {
                try { _scratchStore.TryDelete(_bodyPath); } catch { /* best effort */ }
            }
            _body = null;
        }
    }
}
