using System.Collections.Concurrent;
using System.Text;

namespace Wolvox.Invoice.Api;

/// <summary>
/// Günlük dosya logu: logs/wolvox-api-YYYYMMDD.log, eski dosyalar saklama süresinden sonra silinir.
/// Windows servisi olarak çalışırken konsol olmadığı için. Şifre/anahtar loglanmaz (hiçbir yerde loglanmıyor).
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _dir;
    private readonly int _retentionDays;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new();
    private DateOnly _cleanedOn;

    public FileLoggerProvider(string dir, int retentionDays)
    {
        _dir = dir;
        _retentionDays = Math.Max(1, retentionDays);
        Directory.CreateDirectory(_dir);
    }

    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, c => new FileLogger(this, c));

    internal void Write(string line)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        lock (_gate)
        {
            File.AppendAllText(Path.Combine(_dir, $"wolvox-api-{today:yyyyMMdd}.log"), line + Environment.NewLine, Encoding.UTF8);
            if (_cleanedOn != today)
            {
                _cleanedOn = today;
                foreach (var f in Directory.GetFiles(_dir, "wolvox-api-*.log"))
                    if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-_retentionDays))
                        try { File.Delete(f); } catch { /* bir sonraki gün tekrar denenir */ }
            }
        }
    }

    public void Dispose() { }

    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var msg = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{logLevel}] {category}: {formatter(state, exception)}";
            // İstisnada yalnızca tip + ilk satır (bağlantı dizesi vb. taşımasın diye yığın izi yazılmaz)
            if (exception is not null) msg += $" | {exception.GetType().Name}: {exception.Message.Split('\n')[0]}";
            owner.Write(msg);
        }
    }
}
