using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Pico4SAFTExtTrackingModule.PicoConnectors;

/// <summary>
/// Connector class for Streaming Assistant &amp; Business Streaming.
/// Also used for PICO Connect and Business Streaming 2.x when <c>faceTrackingTransferProtocol = 2</c>.
/// </summary>
public sealed partial class LegacyConnector : IPicoConnector
{
    private const int DefaultPort = 29765;
    private const int HeaderSize = 16;
    private const int WeightOffset = HeaderSize + sizeof(long);
    private const int WeightBytes = Pxr.BLEND_SHAPE_NUMS * sizeof(float);
    internal const int MinimumPacketSize = WeightOffset + WeightBytes; // 312 bytes
    private const int MaxPacketsPerBatch = 1024;
    private const int SioUdpConnReset = -1744830452;

    private static readonly TimeSpan s_idleWaitTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan s_shutdownTimeout = TimeSpan.FromMilliseconds(200);

    private readonly object _lifecycleGate = new();
    private readonly ILogger _logger;
    private readonly string _processName;
    private readonly int _port;
    private readonly Func<Socket, Memory<byte>, CancellationToken, ValueTask<int>> _receive;
    private readonly float[] _consumerWeights = new float[Pxr.BLEND_SHAPE_NUMS];
    private Session? _session;

    public LegacyConnector(ILogger logger, PicoPrograms program_using)
        : this(logger, program_using, DefaultPort, null)
    {
    }

    internal LegacyConnector(
        ILogger? logger,
        PicoPrograms program,
        int port,
        Func<Socket, Memory<byte>, CancellationToken, ValueTask<int>>? receive = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _port = port;
        _receive = receive ?? DefaultReceive;

        _processName = program switch
        {
            PicoPrograms.StreamingAssistant => "Streaming Assistant",
            PicoPrograms.BusinessStreamingV1 or PicoPrograms.BusinessStreaming => "Business Streaming",
            PicoPrograms.PicoConnect => "PICO Connect",
            _ => string.Empty,
        };

        if (string.IsNullOrEmpty(_processName))
        {
            LogWarningUnknownProcess(program);
            _processName = "[?]";
        }
    }

    internal IPEndPoint? LocalEndPoint => Volatile.Read(ref _session)?.LocalEndPoint;

    internal bool HasPendingSample
    {
        get
        {
            Session? session = Volatile.Read(ref _session);
            if (session is null)
                return false;

            lock (session.Gate)
                return session.HasSample;
        }
    }

    public string GetProcessName() => _processName;

    public bool Connect()
    {
        lock (_lifecycleGate)
        {
            if (_session is not null)
                return true;

            Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            Session? session = null;
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    try { socket.IOControl((IOControlCode)SioUdpConnReset, [0, 0, 0, 0], null); }
                    catch (SocketException) { }
                }

                socket.Bind(new IPEndPoint(IPAddress.Any, _port));
                session = new Session(socket, (IPEndPoint)socket.LocalEndPoint!);
                Volatile.Write(ref _session, session);
                LogListening(session.LocalEndPoint, _processName);
                session.Task = Task.Run(() => ReceiveLoopAsync(session));
                return true;
            }
            catch (Exception ex)
            {
                socket.Dispose();
                session?.Cancellation.Dispose();
                Volatile.Write(ref _session, null);
                LogBindFailed(_port, ex);
                return false;
            }
        }
    }

    // Copy the newest frame into a dedicated consumer buffer while holding Session.Gate
    // so downstream blendshape mapping never races with concurrent UDP writes.
    public ReadOnlySpan<float> GetBlendShapes()
    {
        Session? session = Volatile.Read(ref _session);
        if (session is null)
            return [];

        lock (session.Gate)
        {
            long waitStarted = Stopwatch.GetTimestamp();
            while (!session.HasSample && !session.Closed && session.Failure is null)
            {
                TimeSpan remaining = s_idleWaitTimeout - Stopwatch.GetElapsedTime(waitStarted);
                if (remaining <= TimeSpan.Zero)
                    break;

                Monitor.Wait(session.Gate, remaining);
            }

            if (session.Closed)
                return [];

            if (session.Failure is not null)
                throw new IOException("PICO UDP receiver stopped unexpectedly.", session.Failure);

            if (!session.HasSample)
                return [];

            session.Latest.AsSpan().CopyTo(_consumerWeights);
            session.HasSample = false;
        }

        return _consumerWeights;
    }

    private async Task ReceiveLoopAsync(Session session)
    {
        CancellationToken token = session.Cancellation.Token;
        byte[] buffer = GC.AllocateUninitializedArray<byte>(ushort.MaxValue);
        float[] batchWeights = new float[Pxr.BLEND_SHAPE_NUMS];
        bool warnedShortPacket = false;

        try
        {
            while (true)
            {
                int validCount = 0;
                int drained = 0;
                for (; drained < MaxPacketsPerBatch; drained++)
                {
                    token.ThrowIfCancellationRequested();
                    if (drained > 0 && session.Socket.Available == 0)
                        break;

                    int length;
                    try
                    {
                        length = await _receive(session.Socket, buffer, token).ConfigureAwait(false);
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
                    {
                        continue;
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
                    {
                        await Task.Delay(50, token).ConfigureAwait(false);
                        break;
                    }

                    if (length >= 3 && buffer[2] != 2)
                        continue;

                    if (length < MinimumPacketSize)
                    {
                        if (!warnedShortPacket)
                        {
                            warnedShortPacket = true;
                            LogShortPacket(length, MinimumPacketSize);
                        }
                        continue;
                    }

                    Buffer.BlockCopy(buffer, WeightOffset, batchWeights, 0, WeightBytes);
                    validCount++;
                }

                if (validCount > 0)
                {
                    lock (session.Gate)
                    {
                        if (session.Closed)
                            return;

                        batchWeights.AsSpan().CopyTo(session.Latest);
                        session.HasSample = true;
                        Monitor.PulseAll(session.Gate);
                    }
                }

                if (drained == MaxPacketsPerBatch)
                    await Task.Yield();
            }
        }
        catch (Exception) when (token.IsCancellationRequested || session.Closed)
        {
        }
        catch (Exception ex)
        {
            try { LogReceiveFailed(ex); }
            catch { }

            lock (session.Gate)
            {
                session.Failure = ex;
                Monitor.PulseAll(session.Gate);
            }
        }
        finally
        {
            session.Socket.Dispose();
            session.Cancellation.Dispose();
        }
    }

    public void Teardown()
    {
        Session? session;
        lock (_lifecycleGate)
        {
            session = _session;
            if (session is null)
                return;

            Volatile.Write(ref _session, null);
            lock (session.Gate)
            {
                session.Closed = true;
                Monitor.PulseAll(session.Gate);
            }

            try { session.Cancellation.Cancel(); }
            catch (ObjectDisposedException) { }

            session.Socket.Dispose();
        }

        LogTeardown();
        if (!session.Task.Wait(s_shutdownTimeout))
            LogShutdownTimeout();
    }

    private static ValueTask<int> DefaultReceive(Socket socket, Memory<byte> buffer, CancellationToken token) =>
        socket.ReceiveAsync(buffer, SocketFlags.None, token);

    private sealed class Session(Socket socket, IPEndPoint localEndPoint)
    {
        public readonly object Gate = new();
        public readonly Socket Socket = socket;
        public readonly IPEndPoint LocalEndPoint = localEndPoint;
        public readonly CancellationTokenSource Cancellation = new();
        public readonly float[] Latest = new float[Pxr.BLEND_SHAPE_NUMS];
        public Task Task = Task.CompletedTask;
        public bool HasSample;
        public bool Closed;
        public Exception? Failure;
    }

    [LoggerMessage(LogLevel.Warning, "Couldn't find the name for program {type}")]
    private partial void LogWarningUnknownProcess(PicoPrograms type);

    [LoggerMessage(LogLevel.Information, "Listening on {endpoint} for {process} face tracking data.")]
    private partial void LogListening(EndPoint endpoint, string process);

    [LoggerMessage(LogLevel.Warning, "Failed to bind UDP port {port}; will retry.")]
    private partial void LogBindFailed(int port, Exception exception);

    [LoggerMessage(LogLevel.Warning, "Ignored truncated PICO face tracking datagram ({length} bytes; expected at least {minimum} bytes).")]
    private partial void LogShortPacket(int length, int minimum);

    [LoggerMessage(LogLevel.Warning, "PICO UDP receiver stopped unexpectedly.")]
    private partial void LogReceiveFailed(Exception exception);

    [LoggerMessage(LogLevel.Information, "Disposing of PxrFaceTracking UDP Client.")]
    private partial void LogTeardown();

    [LoggerMessage(LogLevel.Warning, "PICO UDP receiver did not exit within 200ms after closing socket.")]
    private partial void LogShutdownTimeout();
}
