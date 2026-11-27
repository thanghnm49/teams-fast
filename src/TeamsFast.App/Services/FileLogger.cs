using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace TeamsFast.App.Services;

/// <summary>
/// Minimal asynchronous daily-rolling file logger (no third-party dependency).
/// Callers must never log tokens or message content; Graph/Auth layers only log status codes and ids.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _directory;
    private readonly LogLevel _minLevel;
    private readonly BlockingCollection<string> _queue = new(new ConcurrentQueue<string>(), 10_000);
    private readonly Thread _writer;

    public FileLoggerProvider(string directory, LogLevel minLevel)
    {
        _directory = directory;
        _minLevel = minLevel;
        Directory.CreateDirectory(directory);
        CleanupOldLogs();
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = "TeamsFast log writer", Priority = ThreadPriority.BelowNormal };
        _writer.Start();
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, ShortName(categoryName));

    public void Dispose()
    {
        _queue.CompleteAdding();
        _writer.Join(TimeSpan.FromSeconds(2));
        _queue.Dispose();
    }

    internal bool IsEnabled(LogLevel level) => level >= _minLevel && level != LogLevel.None;

    internal void Enqueue(string line)
    {
        if (!_queue.IsAddingCompleted)
        {
            _queue.TryAdd(line);
        }
    }

    private static string ShortName(string category)
    {
        var i = category.LastIndexOf('.');
        return i >= 0 ? category[(i + 1)..] : category;
    }

    private void WriteLoop()
    {
        StreamWriter? writer = null;
        var currentDay = DateOnly.MinValue;
        try
        {
            foreach (var line in _queue.GetConsumingEnumerable())
            {
                var today = DateOnly.FromDateTime(DateTime.Now);
                if (writer is null || today != currentDay)
                {
                    writer?.Dispose();
                    currentDay = today;
                    var path = Path.Combine(_directory, $"teamsfast-{today:yyyyMMdd}.log");
                    writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = false };
                }

                writer.WriteLine(line);
                if (_queue.Count == 0)
                {
                    writer.Flush();
                }
            }
        }
        catch (IOException)
        {
            // Logging must never crash the app.
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            writer?.Dispose();
        }
    }

    private void CleanupOldLogs()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_directory, "teamsfast-*.log"))
            {
                if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-7))
                {
                    File.Delete(f);
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => provider.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var sb = new StringBuilder(128);
            sb.Append(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture))
              .Append(' ').Append(LevelCode(logLevel)).Append(' ').Append(category).Append(": ")
              .Append(formatter(state, exception));
            if (exception is not null)
            {
                // Type and stack only: exception messages from HTTP layers may echo request data.
                sb.Append(" | ").Append(exception.GetType().FullName).Append(Environment.NewLine).Append(exception.StackTrace);
            }

            provider.Enqueue(sb.ToString());
        }

        private static string LevelCode(LogLevel l) => l switch
        {
            LogLevel.Trace => "TRC",
            LogLevel.Debug => "DBG",
            LogLevel.Information => "INF",
            LogLevel.Warning => "WRN",
            LogLevel.Error => "ERR",
            LogLevel.Critical => "CRT",
            _ => "???",
        };
    }
}
