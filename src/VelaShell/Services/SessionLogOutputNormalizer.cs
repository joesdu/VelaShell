using System.Text;
using VelaShell.Terminal.Emulation;

namespace VelaShell.Services;

/// <summary>
/// Turns a remote terminal byte stream into a plain-text transcript for session logs.
/// VT state is kept across writes so split escape sequences, UTF-8 characters and
/// readline redraws are handled as one stream.
/// </summary>
public sealed class SessionLogOutputNormalizer : IDisposable
{
    private readonly Func<Encoding> _encodingProvider;
    private readonly Action<byte[]> _sink;
    private readonly Utf8Sink _decoder;
    private readonly TranscriptActions _actions = new();
    private readonly VtParser _parser;
    private readonly Lock _gate = new();
    private Encoding _encoding;
    private bool _closed;

    /// <summary>Creates a stateful normalizer for one session and its log sink.</summary>
    public SessionLogOutputNormalizer(Encoding encoding, Action<byte[]> sink)
        : this(CreateEncodingProvider(encoding), sink)
    {
    }

    /// <summary>Creates a normalizer whose input encoding follows the active session.</summary>
    public SessionLogOutputNormalizer(Func<Encoding> encodingProvider, Action<byte[]> sink)
    {
        _encodingProvider = encodingProvider ?? throw new ArgumentNullException(nameof(encodingProvider));
        _encoding = _encodingProvider() ?? throw new InvalidOperationException("Session encoding is unavailable.");
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _decoder = new Utf8Sink(_encoding);
        _parser = new VtParser(_actions);
    }

    /// <summary>Consumes one raw output chunk without doing file I/O itself.</summary>
    public void Write(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length == 0)
        {
            return;
        }
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }
            EnsureEncoding();
            _parser.Parse(_decoder.Decode(data));
            DrainOutput();
        }
    }

    /// <summary>Writes the last unfinished visible line and prevents later writes.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }
            _actions.FlushLine();
            DrainOutput();
            _closed = true;
        }
        GC.SuppressFinalize(this);
    }

    private void EnsureEncoding()
    {
        Encoding encoding = _encodingProvider() ?? throw new InvalidOperationException("Session encoding is unavailable.");
        if (encoding.CodePage != _encoding.CodePage)
        {
            _decoder.SetEncoding(encoding);
            _encoding = encoding;
        }
    }

    private static Func<Encoding> CreateEncodingProvider(Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(encoding);
        return () => encoding;
    }

    private void DrainOutput()
    {
        string text = _actions.TakeOutput();
        if (text.Length > 0)
        {
            _sink(Encoding.UTF8.GetBytes(text));
        }
    }

    private sealed class TranscriptActions : IVtActions
    {
        private readonly List<string> _cells = [];
        private readonly StringBuilder _output = new();
        private int _cursor;
        private int _lastGraphic = -1;
        private int _savedCursor;
        private int _gl;
        private bool _decSpecial;
        private bool _invisible;

        public void Print(int rune)
        {
            if (_decSpecial && _gl == 0)
            {
                rune = Charsets.MapDecSpecial(rune);
            }
            string glyph = char.ConvertFromUtf32(rune);
            int width = CharWidth.Of(rune);
            if (width == 0)
            {
                if (_cursor > 0 && _cursor - 1 < _cells.Count)
                {
                    _cells[_cursor - 1] += glyph;
                }
                return;
            }
            if (_invisible)
            {
                _cursor += Math.Max(1, width);
                return;
            }
            width = Math.Max(1, width);
            Ensure(_cursor + width);
            _cells[_cursor] = glyph;
            for (int i = 1; i < width; i++)
            {
                _cells[_cursor + i] = string.Empty;
            }
            _cursor += width;
            _lastGraphic = rune;
        }

        public void PrintRun(ReadOnlySpan<char> text)
        {
            foreach (char c in text)
            {
                Print(c);
            }
        }

        public void Execute(char control)
        {
            switch (control)
            {
                case '\b':
                    _cursor = Math.Max(0, _cursor - 1);
                    break;
                case '\t':
                    _cursor = ((_cursor / 8) + 1) * 8;
                    break;
                case '\r':
                    _cursor = 0;
                    break;
                case '\n':
                case '\v':
                case '\f':
                    CommitLine();
                    break;
                case '\x0E':
                    _gl = 1;
                    break;
                case '\x0F':
                    _gl = 0;
                    break;
            }
        }

        public void EscDispatch(string intermediates, char final)
        {
            if (intermediates == "(")
            {
                _decSpecial = final == '0';
                return;
            }
            switch (final)
            {
                case '7':
                    _savedCursor = _cursor;
                    break;
                case '8':
                    _cursor = _savedCursor;
                    break;
            }
        }

        public void CsiDispatch(char prefix, IReadOnlyList<int> parameters, string intermediates, char final)
        {
            switch (final)
            {
                case 'D':
                    _cursor = Math.Max(0, _cursor - Parameter(parameters, 0, 1));
                    break;
                case 'C':
                case 'G':
                case '`':
                    _cursor += final is 'G' or '`'
                        ? Math.Max(0, Parameter(parameters, 0, 1) - 1) - _cursor
                        : Parameter(parameters, 0, 1);
                    if (_cursor < 0)
                    {
                        _cursor = 0;
                    }
                    break;
                case 'E':
                    CommitLine();
                    _cursor += Math.Max(0, Parameter(parameters, 0, 1) - 1);
                    break;
                case 'F':
                    _cursor = 0;
                    break;
                case 'K':
                    EraseLine(Parameter(parameters, 0, 0));
                    break;
                case 'J':
                    if (Parameter(parameters, 0, 0) is 2 or 3)
                    {
                        _cells.Clear();
                        _cursor = 0;
                    }
                    break;
                case 'P':
                    DeleteCells(Parameter(parameters, 0, 1));
                    break;
                case '@':
                    InsertCells(Parameter(parameters, 0, 1));
                    break;
                case 'X':
                    EraseCells(Parameter(parameters, 0, 1));
                    break;
                case 'b':
                    if (_lastGraphic >= 0)
                    {
                        int count = Math.Min(Parameter(parameters, 0, 1), 4096);
                        for (int i = 0; i < count; i++)
                        {
                            Print(_lastGraphic);
                        }
                    }
                    break;
                case 's':
                    _savedCursor = _cursor;
                    break;
                case 'u':
                    _cursor = _savedCursor;
                    break;
                case 'm':
                    ApplySgr(parameters);
                    break;
            }
        }

        public void OscDispatch(IReadOnlyList<string> parameters)
        {
        }

        public void DcsDispatch(char prefix, IReadOnlyList<int> parameters, string intermediates, char final, string data)
        {
        }

        public void FlushLine()
        {
            if (_cells.Count > 0 || _cursor > 0)
            {
                CommitLine(newline: false);
            }
        }

        public string TakeOutput()
        {
            if (_output.Length == 0)
            {
                return string.Empty;
            }
            string text = _output.ToString();
            _output.Clear();
            return text;
        }

        private void ApplySgr(IReadOnlyList<int> parameters)
        {
            if (parameters.Count == 0)
            {
                _invisible = false;
                return;
            }
            foreach (int parameter in parameters)
            {
                if (parameter is 0 or 28)
                {
                    _invisible = false;
                }
                else if (parameter == 8)
                {
                    _invisible = true;
                }
            }
        }

        private void CommitLine(bool newline = true)
        {
            int last = _cells.Count - 1;
            while (last >= 0 && _cells[last].Length == 0)
            {
                last--;
            }
            for (int i = 0; i <= last; i++)
            {
                _output.Append(_cells[i]);
            }
            if (newline)
            {
                _output.Append('\n');
            }
            _cells.Clear();
            _cursor = 0;
        }

        private void EraseLine(int mode)
        {
            switch (mode)
            {
                case 1:
                    Ensure(_cursor + 1);
                    for (int i = 0; i <= _cursor; i++)
                    {
                        _cells[i] = string.Empty;
                    }
                    break;
                case 2:
                    _cells.Clear();
                    break;
                default:
                    Ensure(_cursor);
                    for (int i = _cursor; i < _cells.Count; i++)
                    {
                        _cells[i] = string.Empty;
                    }
                    break;
            }
        }

        private void DeleteCells(int count)
        {
            if (_cursor >= _cells.Count || count <= 0)
            {
                return;
            }
            int remove = Math.Min(count, _cells.Count - _cursor);
            _cells.RemoveRange(_cursor, remove);
        }

        private void InsertCells(int count)
        {
            if (count > 0)
            {
                _cells.InsertRange(Math.Min(_cursor, _cells.Count), Enumerable.Repeat(string.Empty, count));
            }
        }

        private void EraseCells(int count)
        {
            if (count <= 0)
            {
                return;
            }
            Ensure(_cursor + count);
            for (int i = _cursor; i < _cursor + count; i++)
            {
                _cells[i] = string.Empty;
            }
        }

        private void Ensure(int length)
        {
            while (_cells.Count < length)
            {
                _cells.Add(string.Empty);
            }
        }

        private static int Parameter(IReadOnlyList<int> parameters, int index, int fallback)
        {
            if (index >= parameters.Count || parameters[index] <= 0)
            {
                return fallback;
            }
            return parameters[index];
        }
    }
}
