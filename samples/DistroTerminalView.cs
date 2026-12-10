using System.Text;
using System.Threading.Channels;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Input;
using Aprillz.MewUI.Rendering;
using VtNetCore.VirtualTerminal;
using VtNetCore.XTermParser;

internal sealed class DistroTerminalView : Control, ITextInputClient
{
    private const int Inset = 13;
    private VirtualTerminalController _screen = null!;
    private DataConsumer _parser = null!;
    private int _scroll;
    private double _cellWidth = 8;
    private double _cellHeight = 19;
    private Size _previousSize;
    private uint _previousDpi;
    private TextPosition? _anchor;
    private TextRange? _selection;

    public ushort Columns { get; private set; } = 80;
    public ushort Rows { get; private set; } = 24;
    public event Action<byte[]>? Input;

    public DistroTerminalView()
    {
        Focusable = true;
        FontFamily = OperatingSystem.IsWindows() ? "Consolas" : OperatingSystem.IsMacOS() ? "Menlo" : "DejaVu Sans Mono";
        FontSize = 15;
        Background = Color.FromHex("#10161D");
        Reset();
    }

    public void Reset()
    {
        _screen = new VirtualTerminalController { MaximumHistoryLines = 2000 };
        _screen.ResizeView(Columns, Rows);
        _screen.SendData += (_, e) => Input?.Invoke(e.Data);
        _parser = new DataConsumer(_screen);
        _scroll = 0;
        _anchor = null;
        _selection = null;
        InvalidateVisual();
    }

    public void UpdateSize()
    {
        if (ActualWidth <= 2 * Inset || ActualHeight <= 2 * Inset) return;
        var size = new Size(ActualWidth, ActualHeight);
        uint dpi = GetDpi();
        if (size == _previousSize && dpi == _previousDpi) return;
        _previousSize = size;
        _previousDpi = dpi;
        var cell = MeasureEngineText("MMMMMMMM");
        _cellWidth = Math.Max(1, cell.Width / 8);
        _cellHeight = Math.Max(1, Math.Ceiling(cell.Height + 2));
        ushort columns = (ushort)Math.Clamp((ActualWidth - 2 * Inset) / _cellWidth, 2, 320);
        ushort rows = (ushort)Math.Clamp((ActualHeight - 2 * Inset) / _cellHeight, 2, 150);
        if (Columns == columns && Rows == rows) return;
        Columns = columns;
        Rows = rows;
        _selection = null;
        _screen.ResizeView(columns, rows);
        InvalidateVisual();
    }

    public void Append(byte[] data)
    {
        int previousTop = _screen.ViewPort.TopRow;
        _parser.Push(data);
        if (_scroll != 0) _scroll = Math.Clamp(_scroll + _screen.ViewPort.TopRow - previousTop, 0, _screen.ViewPort.TopRow);
        InvalidateVisual();
    }

    public void AppendHostText(string text) => Append(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n").Replace("\n", "\r\n")));

    private int FirstRow => Math.Max(0, _screen.ViewPort.TopRow - _scroll);

    protected override void OnRender(IGraphicsContext context)
    {
        base.OnRender(context);
        var surface = new Rect(Bounds.X + Inset, Bounds.Y + Inset, Math.Max(0, Bounds.Width - 2 * Inset),
            Math.Max(0, Bounds.Height - 2 * Inset));
        context.Save();
        try
        {
            context.SetClip(surface);
            var page = _screen.GetPageSpans(FirstRow, Rows, Columns, _selection);
            for (int row = 0; row < page.Count; row++)
            {
                double x = surface.X;
                double y = surface.Y + row * _cellHeight;
                foreach (var span in page[row].Spans)
                {
                    if (span.Text.Length == 0) continue;
                    double width = new System.Globalization.StringInfo(span.Text).LengthInTextElements * _cellWidth;
                    var bounds = new Rect(x, y, width, _cellHeight);
                    var background = Color.FromHex(span.BackgroundColor);
                    if (background != Color.Black) context.FillRectangle(bounds, background);
                    if (!span.Hidden)
                    {
                        var color = Color.FromHex(span.ForgroundColor);
                        DrawEngineText(context, span.Text, bounds, color, verticalAlignment: TextAlignment.Center, transient: true);
                        if (span.Underline) context.FillRectangle(new Rect(x, y + _cellHeight - 2, width, 1), color);
                    }
                    x += width;
                }
            }

            var cursor = _screen.ViewPort.CursorPosition;
            if (_scroll == 0 && _screen.CursorState.ShowCursor && IsFocused)
                context.FillRectangle(new Rect(surface.X + cursor.Column * _cellWidth,
                    surface.Y + (cursor.Row + 1) * _cellHeight - 2, _cellWidth, 2), Color.FromHex("#A0E7CA"));
        }
        finally
        {
            context.Restore();
        }
    }

    public void HandleTextInput(TextInputEventArgs e)
    {
        Send(e.Text);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.PrimaryKey && (e.ShiftKey || e.MetaKey) && e.Key is Key.C or Key.V)
        {
            if (e.Key == Key.C) Copy();
            else Paste();
            e.Handled = true;
            return;
        }
        if (e.ControlKey && !e.AltKey && e.Key is >= Key.A and <= Key.Z)
        {
            Send(((char)(e.Key - Key.A + 1)).ToString());
            e.Handled = true;
            return;
        }
        if (e.ShiftKey && e.Key is Key.PageUp or Key.PageDown)
        {
            Scroll(e.Key == Key.PageUp ? Rows : -Rows);
            e.Handled = true;
            return;
        }
        string arrow = _screen.CursorState.ApplicationCursorKeysMode ? "\u001bO" : "\u001b[";
        string? input = e.Key switch
        {
            Key.Enter => "\r", Key.Backspace => "\u007f", Key.Tab => e.ShiftKey ? "\u001b[Z" : "\t", Key.Escape => "\u001b",
            Key.Up => arrow + "A", Key.Down => arrow + "B", Key.Right => arrow + "C", Key.Left => arrow + "D",
            Key.Home => arrow + "H", Key.End => arrow + "F", Key.Insert => "\u001b[2~", Key.Delete => "\u001b[3~",
            Key.PageUp => "\u001b[5~", Key.PageDown => "\u001b[6~",
            Key.F1 => "\u001bOP", Key.F2 => "\u001bOQ", Key.F3 => "\u001bOR", Key.F4 => "\u001bOS",
            Key.F5 => "\u001b[15~", Key.F6 => "\u001b[17~", Key.F7 => "\u001b[18~", Key.F8 => "\u001b[19~",
            Key.F9 => "\u001b[20~", Key.F10 => "\u001b[21~", Key.F11 => "\u001b[23~", Key.F12 => "\u001b[24~",
            _ => null
        };
        if (input is null) base.OnKeyDown(e);
        else
        {
            Send(input);
            e.Handled = true;
        }
    }

    public void Copy()
    {
        string text = _selection is null ? _screen.GetScreenText() : _screen.GetText(_selection);
        Application.Current.PlatformServices.Clipboard?.TrySetText(text);
    }

    public void Paste()
    {
        if (Application.Current.PlatformServices.Clipboard?.TryGetText(out string text) != true) return;
        text = text.Replace("\r\n", "\n");
        Send(_screen.BracketedPasteMode ? $"\u001b[200~{text.Replace("\u001b", "")}\u001b[201~" : text.Replace('\n', '\r'));
    }

    private void Send(string text)
    {
        if (Input is null || text.Length == 0) return;
        _scroll = 0;
        _anchor = null;
        _selection = null;
        Input(Encoding.UTF8.GetBytes(text));
        InvalidateVisual();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButton.Left) { base.OnMouseDown(e); return; }
        Focus();
        _anchor = CellAt(e);
        _selection = null;
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!e.LeftButton || _anchor is not { } start) return;
        TextPosition end = CellAt(e);
        _selection = start == end ? null : new TextRange { Start = start, End = end };
        InvalidateVisual();
    }

    private TextPosition CellAt(MouseEventArgs e)
    {
        var point = e.GetPosition(this);
        return new TextPosition
        {
            Column = Math.Clamp((int)((point.X - Inset) / _cellWidth), 0, Columns - 1),
            Row = FirstRow + Math.Clamp((int)((point.Y - Inset) / _cellHeight), 0, Rows - 1)
        };
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        Scroll(Math.Sign(e.Delta.Y) * 3);
        e.Handled = true;
    }

    private void Scroll(int lines)
    {
        _scroll = Math.Clamp(_scroll + lines, 0, _screen.ViewPort.TopRow);
        InvalidateVisual();
    }
}

internal sealed class TerminalOutput : Stream
{
    private readonly Channel<byte[]> _chunks = Channel.CreateBounded<byte[]>(64);

    public bool TryRead(out byte[]? bytes) => _chunks.Reader.TryRead(out bytes);
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) =>
        _chunks.Writer.WriteAsync(bytes.ToArray(), cancellationToken);
}
