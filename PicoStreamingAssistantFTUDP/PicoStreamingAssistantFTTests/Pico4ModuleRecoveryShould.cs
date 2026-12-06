using System.Diagnostics;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Pico4SAFTExtTrackingModule.BlendshapeScaler;
using Pico4SAFTExtTrackingModule.PicoConnectors;
using VRCFaceTracking;
using VRCFaceTracking.Core.Library;
using VRCFaceTracking.Core.Params.Expressions;

namespace Pico4SAFTExtTrackingModule;

[TestClass]
public class Pico4ModuleRecoveryShould
{
    [TestMethod]
    public void RebuildAfterReceiveFaultWithOneSecondBackoff()
    {
        var clock = new FakeTimeProvider();
        var first = new StubConnector { ReadError = new IOException("receiver faulted", new SocketException(10054)) };
        var second = new StubConnector();
        var queue = new Queue<IPicoConnector>([first, second]);
        int attempts = 0;
        using var module = CreateModule(clock, () => { attempts++; return queue.Dequeue(); });

        module.Update(); // Connects first, then GetBlendShapes throws -> tears down & sets 1s backoff
        Assert.AreEqual(1, attempts);
        Assert.AreEqual(1, first.Teardowns);

        clock.AdvanceSeconds(0.999);
        var sw = Stopwatch.StartNew();
        module.Update();
        Assert.IsTrue(sw.ElapsedMilliseconds >= 70, "Backoff must sleep to avoid pinning a CPU core.");
        Assert.AreEqual(1, attempts);

        clock.AdvanceSeconds(0.001);
        module.Update();
        Assert.AreEqual(2, attempts);
        Assert.AreEqual(1, second.Reads);
        Assert.AreEqual(0, second.Teardowns);
    }

    [TestMethod]
    public void RetainConnectorWhenProcessingThrows()
    {
        var clock = new FakeTimeProvider();
        var connector = new StubConnector();
        bool failScale = true;
        var scaler = CreatePassthroughScaler();
        scaler.Setup(s => s.EyeExpressionShapeScale(It.IsAny<float>(), It.IsAny<EyeExpressions>()))
            .Returns((float v, EyeExpressions _) => failScale ? throw new InvalidOperationException("bad scale") : v);

        UnifiedTracking.Data.Shapes[(int)UnifiedExpressions.JawOpen].Weight = 0f;
        int attempts = 0;
        using var module = CreateModule(clock, () => { attempts++; return connector; }, scaler.Object);

        module.Update();
        Assert.AreEqual(0, connector.Teardowns);
        Assert.AreEqual(0f, UnifiedTracking.Data.Shapes[(int)UnifiedExpressions.JawOpen].Weight);

        failScale = false;
        clock.AdvanceSeconds(1.0);
        module.Update();

        Assert.AreEqual(1, attempts);
        Assert.AreEqual(2, connector.Reads);
        Assert.AreEqual(0, connector.Teardowns);
        Assert.AreEqual(0.4f, UnifiedTracking.Data.Shapes[(int)UnifiedExpressions.JawOpen].Weight);
    }

    [TestMethod]
    public void RetryEveryFiveSecondsWhenStreamerMissingOrConnectFails()
    {
        var clock = new FakeTimeProvider();
        var log = new CapturingLogger();
        var connector = new StubConnector();
        int step = 0;
        using var module = CreateModule(clock, () =>
        {
            step++;
            if (step <= 2)
                return null;
            if (step == 3)
            {
                connector.ConnectResult = () =>
                {
                    clock.AdvanceSeconds(1.5); // Retry cooldown starts after attempt completes
                    return false;
                };
                return connector;
            }
            connector.ConnectResult = () => true;
            return connector;
        });
        module.Logger = log;

        module.Update(); // step 1: null
        clock.AdvanceSeconds(5.0);
        module.Update(); // step 2: null (must NOT log WaitingForStreamer a second time)
        Assert.AreEqual(1, log.Entries.Count(e => e.Message.Contains("waiting for PICO Connect")));

        clock.AdvanceSeconds(5.0);
        module.Update(); // step 3: Connect() takes 1.5s and returns false
        Assert.AreEqual(1, connector.Teardowns);

        clock.AdvanceSeconds(4.999);
        module.Update(); // Still inside 5s cooldown measured from end of step 3
        Assert.AreEqual(3, step);

        clock.AdvanceSeconds(0.001);
        module.Update(); // step 4: succeeds
        Assert.AreEqual(4, step);
        Assert.AreEqual(1, connector.Reads);
    }

    [TestMethod]
    public void ContinueRecoveryEvenWhenTeardownThrows()
    {
        var clock = new FakeTimeProvider();
        var broken = new StubConnector
        {
            ReadError = new SocketException(10054),
            TeardownError = new ObjectDisposedException("socket"),
        };
        var healthy = new StubConnector();
        int attempts = 0;
        using var module = CreateModule(clock, () => ++attempts == 1 ? broken : healthy);

        module.Update();
        Assert.AreEqual(1, broken.Teardowns);

        clock.AdvanceSeconds(1.0);
        module.Update();
        Assert.AreEqual(2, attempts);
        Assert.AreEqual(1, healthy.Reads);
    }

    [TestMethod]
    public void LogStreamTransitionsOnlyOnEdgesAndIgnoreInactivePauses()
    {
        var clock = new FakeTimeProvider();
        var log = new CapturingLogger();
        var connector = new StubConnector();
        using var module = CreateModule(clock, () => connector);
        module.Logger = log;

        module.Update(); // First valid sample
        Assert.AreEqual(1, log.Entries.Count(e => e.Message.Contains("Receiving face tracking data")));

        // Module paused for 10s must not count as stream silence
        module.Status = ModuleState.Idle;
        clock.AdvanceSeconds(10.0);
        module.Update();
        module.Status = ModuleState.Active;

        connector.Empty = true;
        module.Update();
        Assert.AreEqual(0, log.Entries.Count(e => e.Message.Contains("No face tracking data")));

        clock.AdvanceSeconds(5.0);
        module.Update();
        clock.AdvanceSeconds(10.0);
        module.Update(); // Still silent -> must not duplicate edge message
        Assert.AreEqual(1, log.Entries.Count(e => e.Message.Contains("No face tracking data")));

        connector.Empty = false;
        module.Update();
        Assert.AreEqual(1, log.Entries.Count(e => e.Message.Contains("Face tracking data resumed")));
    }

    [TestMethod]
    public void ThrottleRepeatedFaultsPreserveExceptionForProxyLoggerAndFlushOnRecovery()
    {
        var clock = new FakeTimeProvider();
        var log = new CapturingLogger();
        var connector = new StubConnector();
        bool fail = true;
        var scaler = CreatePassthroughScaler();
        scaler.Setup(s => s.EyeExpressionShapeScale(It.IsAny<float>(), It.IsAny<EyeExpressions>()))
            .Returns((float v, EyeExpressions _) => fail ? throw new InvalidOperationException("") : v);

        using var module = CreateModule(clock, () => connector, scaler.Object);
        module.Logger = log;

        for (int i = 0; i < 10; i++)
        {
            module.Update();
            clock.AdvanceSeconds(1.0);
        }

        var errorDetails = log.Entries.Where(e => e.Level == LogLevel.Error && !e.Message.Contains("repeated")).ToList();
        Assert.AreEqual(1, errorDetails.Count);
        StringAssert.Contains(errorDetails[0].Message, nameof(InvalidOperationException)); // Stack/type preserved even when ex.Message is empty

        fail = false;
        module.Update();

        Assert.IsTrue(log.Entries.Any(e => e.Level == LogLevel.Error && e.Message.Contains("repeated 9 more time(s)")));
        Assert.IsTrue(log.Entries.Any(e => e.Level == LogLevel.Information && e.Message.Contains("recovered after 10 failed update(s)")));
    }

    [TestMethod]
    public void TearDownCandidateCleanlyIfModuleIsDisposedDuringConnect()
    {
        var clock = new FakeTimeProvider();
        Pico4SAFTExtTrackingModule? module = null;
        var candidate = new StubConnector
        {
            ConnectResult = () =>
            {
                module!.Dispose(); // Simulate IPC thread calling Teardown() mid-Connect()
                return true;
            },
        };
        module = CreateModule(clock, () => candidate);

        module.Update();

        Assert.AreEqual(1, candidate.Teardowns);
        Assert.AreEqual(0, candidate.Reads);
    }

    private static Mock<IBlendshapeScaler> CreatePassthroughScaler()
    {
        var scaler = new Mock<IBlendshapeScaler>();
        scaler.Setup(s => s.EyeExpressionShapeScale(It.IsAny<float>(), It.IsAny<EyeExpressions>()))
            .Returns((float v, EyeExpressions _) => v);
        scaler.Setup(s => s.UnifiedExpressionShapeScale(It.IsAny<float>(), It.IsAny<UnifiedExpressions>()))
            .Returns((float v, UnifiedExpressions _) => v);
        return scaler;
    }

    private static Pico4SAFTExtTrackingModule CreateModule(
        FakeTimeProvider clock,
        Func<IPicoConnector?> factory,
        IBlendshapeScaler? scaler = null) =>
        new(null, scaler ?? CreatePassthroughScaler().Object, factory, clock)
        {
            Status = ModuleState.Active,
            Logger = NullLogger.Instance,
            TrackingState = (true, true),
        };

    private sealed class FakeTimeProvider : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerSecond;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void AdvanceSeconds(double seconds) =>
            Interlocked.Add(ref _ticks, (long)Math.Round(seconds * TimeSpan.TicksPerSecond));
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, EventId Id, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        // Mirrors VRCFaceTracking's ProxyLogger, which invokes formatter(state, exception) directly.
        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
                Entries.Add((logLevel, eventId, formatter(state, exception)));
        }
    }

    private sealed class StubConnector : IPicoConnector
    {
        private readonly float[] _shapes = new float[Pxr.BLEND_SHAPE_NUMS];

        public StubConnector() => _shapes[(int)BlendShapeIndex.JawOpen] = 0.4f;

        public Func<bool> ConnectResult { get; set; } = static () => true;
        public Exception? ReadError { get; set; }
        public Exception? TeardownError { get; set; }
        public bool Empty { get; set; }
        public int Reads { get; private set; }
        public int Teardowns { get; private set; }

        public string GetProcessName() => "PICO Connect";

        public bool Connect() => ConnectResult();

        public ReadOnlySpan<float> GetBlendShapes()
        {
            Reads++;
            if (ReadError is not null)
                throw ReadError;
            return Empty ? [] : _shapes;
        }

        public void Teardown()
        {
            Teardowns++;
            if (TeardownError is not null)
                throw TeardownError;
        }
    }
}
