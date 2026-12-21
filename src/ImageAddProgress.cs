using System.Diagnostics;

namespace Vmlab;

// Keep service messages in the scrollback and one transient line for the download or elapsed time.
sealed class ImageAddProgress : IDisposable
{
    readonly TextWriter _writer;
    readonly Func<int>? _width;
    readonly Stopwatch _elapsed = Stopwatch.StartNew();
    readonly Timer? _timer;
    readonly object _gate = new();
    TimeSpan _nextLog;
    string? _download;
    int _columns;
    bool _disposed;

    public ImageAddProgress(TextWriter writer, Func<int>? width)
    {
        _writer = writer;
        _width = width;
        if (width is not null)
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
                if (_width is not null)
                    Draw();
                else if (_elapsed.Elapsed >= _nextLog)
                {
                    FlushDownload();
                    _nextLog = _elapsed.Elapsed + TimeSpan.FromSeconds(30);
                }
                return;
            }

            FlushDownload();
            OutputSanitizer.WriteLineSafe(_writer, message);
        }
    }

    void Tick()
    {
        lock (_gate)
        {
            if (_disposed) return;
            try { Draw(); }
            catch (IOException) { _timer?.Change(Timeout.Infinite, Timeout.Infinite); }
        }
    }

    void Draw()
    {
        int available = Math.Max(0, _width!() - 1);
        var line = $"[{_elapsed.Elapsed:hh\\:mm\\:ss}] {_download ?? "Image add in progress..."}";
        if (line.Length > available) line = line[..available];
        _writer.Write('\r');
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
