using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Pico4SAFTExtTrackingModule.PacketLogger;

public sealed partial class PacketLogger<T> : IDisposable where T : struct
{
    private const char CSV_DELIMITER = ';';

    private readonly Thread _thread;
    private readonly string _filePath;
    private readonly IDataExtractor<T> _dataExtractor;
    private readonly ILogger _logger;
    private int _disposed;

    // Keep at most one pending sample behind the one currently being written so slow disk I/O
    // never blocks Update() or grows memory without bound.
    private readonly Channel<T> _channel = Channel.CreateBounded<T>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = true,
        AllowSynchronousContinuations = false,
    });

    public PacketLogger(string filePath, IDataExtractor<T> dataExtractor)
        : this(filePath, dataExtractor, null)
    {
    }

    public PacketLogger(string filePath, IDataExtractor<T> dataExtractor, ILogger? logger)
    {
        _filePath = filePath;
        _dataExtractor = dataExtractor;
        _logger = logger ?? NullLogger.Instance;

        _thread = new(ThreadMethod)
        {
            IsBackground = true,
            Name = "PICO CSV writer",
        };
        _thread.Start();
    }

    public void UpdateValue(in T obj) => _channel.Writer.TryWrite(obj);

    private void ThreadMethod()
    {
        try
        {
            if (Path.GetDirectoryName(_filePath) is { Length: > 0 } directory)
                Directory.CreateDirectory(directory);

            using var writer = File.CreateText(_filePath);
            writer.WriteLine(_dataExtractor.GetCSVHeader(CSV_DELIMITER));

            while (_channel.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (_channel.Reader.TryRead(out var value))
                    writer.WriteLine(_dataExtractor.ToCSV(value, CSV_DELIMITER));
            }
        }
        catch (Exception ex)
        {
            _channel.Writer.TryComplete();
            try { LogWriteFailed(_logger, _filePath, ex); }
            catch { }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _channel.Writer.TryComplete();
        _thread.Join();
    }

    [LoggerMessage(LogLevel.Error, "PICO CSV logging stopped after a write error at '{path}'; face tracking remains active.")]
    private static partial void LogWriteFailed(ILogger logger, string path, Exception exception);
}
