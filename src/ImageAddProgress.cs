using System.Diagnostics;

namespace Vmlab;

// Keep service messages in the scrollback and one transient line for the download or elapsed time.
sealed class ImageAddProgress : IDisposable
{
    readonly TextWriter _writer;
    Func<int>? _width;
    readonly Func<TimeSpan> _elapsed;
    readonly Timer? _timer;
    readonly object _gate = new();
    TimeSpan _nextLog;
    string? _download;
    int _columns;
    bool _disposed;

    public ImageAddProgress(TextWriter writer, Func<int>? width)
        : this(writer, width, startTimer: true, elapsed: null) { }

    internal ImageAddProgress(TextWriter writer, Func<int>? width, bool startTimer, Func<TimeSpan>? elapsed = null)
    {
        _writer = writer;
        _width = width;
        if (elapsed is not null)
        {
            _elapsed = elapsed;
        }
        else
        {
            var sw = Stopwatch.StartNew();
            _elapsed = () => sw.Elapsed;
        }
        if (width is not null && startTimer)
            _timer = new Timer(_ => Tick(), null, 1000, 1000);
    }

    public void Report(string message)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (message.StartsWith(Eval.DownloadPrefix, StringComparison.Ordinal))
            {
                _download = OutputSanitizer.SanitizeSingleLine(message);
                if (_width is not null && TryDraw())
                    return;
                var now = _elapsed();
                if (now >= _nextLog)
                {
                    FlushDownload();
                    _nextLog = now + TimeSpan.FromSeconds(30);
                }
                return;
            }

            FlushDownload();
            OutputSanitizer.WriteLineSafe(_writer, message);
        }
    }

    internal void Tick()
    {
        lock (_gate)
        {
            if (_disposed || _width is null) return;
            TryDraw();
        }
    }

    bool TryDraw()
    {
        try
        {
            Draw();
            return true;
        }
        catch (IOException)
        {
            _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            _width = null;
            _columns = 0;
            return false;
        }
    }

    void Draw()
    {
        int available = Math.Max(0, _width!() - 1);
        var line = $"[{_elapsed():hh\\:mm\\:ss}] {_download ?? "Image add in progress..."}";
        if (line.Length > available) line = line[..available];
        _writer.Write('\r');
        _writer.Flush();
        OutputSanitizer.WriteSafe(_writer, line.PadRight(Math.Min(available, _columns)));
        _columns = line.Length;
    }

    void FlushDownload()
    {
        if (_columns > 0)
        {
            _writer.Write("\r" + new string(' ', _columns) + "\r");
            _writer.Flush();
            _columns = 0;
        }
        if (_download is null) return;
        OutputSanitizer.WriteLineSafe(_writer, _download);
        _download = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            FlushDownload();
        }
    }
}
