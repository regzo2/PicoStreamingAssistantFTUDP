using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Pico4SAFTExtTrackingModule.PicoConnectors;

[TestClass]
public class ItLegacyConnectorShould
{
    private static LegacyConnector CreateConnector() => new(NullLogger.Instance, PicoPrograms.PicoConnect, port: 0);

    private static byte[] BuildPacket(float weight, int size = LegacyConnector.MinimumPacketSize, byte trackingType = 2)
    {
        byte[] packet = new byte[size];
        if (size >= 3)
            packet[2] = trackingType;

        if (size >= LegacyConnector.MinimumPacketSize)
        {
            for (int i = 0; i < Pxr.BLEND_SHAPE_NUMS; i++)
                BitConverter.TryWriteBytes(packet.AsSpan(24 + i * sizeof(float), sizeof(float)), weight);
        }

        return packet;
    }

    private static void Send(UdpClient sender, LegacyConnector connector, byte[] packet) =>
        sender.Send(packet, packet.Length, new IPEndPoint(IPAddress.Loopback, connector.LocalEndPoint!.Port));

    [TestMethod, Timeout(5000)]
    public void BindImmediatelyWithoutFirstPacketAndReleasePortOnTeardown()
    {
        var connector = CreateConnector();
        var sw = Stopwatch.StartNew();

        Assert.IsTrue(connector.Connect());
        Assert.IsTrue(sw.ElapsedMilliseconds < 2000);

        int boundPort = connector.LocalEndPoint!.Port;
        sw.Restart();
        connector.Teardown();
        connector.Teardown(); // Idempotent
        Assert.IsTrue(sw.ElapsedMilliseconds < 2000);

        using var rebound = new UdpClient(boundPort);
    }

    [TestMethod, Timeout(5000)]
    public void ReturnFalsePromptlyWhenPortIsOccupied()
    {
        using var occupied = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
        {
            ExclusiveAddressUse = true,
        };
        occupied.Bind(new IPEndPoint(IPAddress.Any, 0));
        int port = ((IPEndPoint)occupied.LocalEndPoint!).Port;

        var connector = new LegacyConnector(NullLogger.Instance, PicoPrograms.PicoConnect, port);
        var sw = Stopwatch.StartNew();

        Assert.IsFalse(connector.Connect());
        Assert.IsTrue(sw.ElapsedMilliseconds < 2000);
        connector.Teardown();
    }

    [TestMethod, Timeout(5000)]
    public void IgnoreShortOrNonFacePacketsAndPublishNewestValidFrame()
    {
        var connector = CreateConnector();
        using var sender = new UdpClient();
        try
        {
            Assert.IsTrue(connector.Connect());

            foreach (int shortSize in new[] { 0, 2, 16, 311 })
                Send(sender, connector, BuildPacket(99f, shortSize));

            Send(sender, connector, BuildPacket(88f, size: 312, trackingType: 1));
            Send(sender, connector, BuildPacket(1f, size: 312));
            Send(sender, connector, BuildPacket(2f, size: 908));
            Send(sender, connector, BuildPacket(3f, size: 2048));
            Send(sender, connector, BuildPacket(77f, size: 10)); // Trailing invalid packet must not clobber valid sample

            Assert.IsTrue(SpinWait.SpinUntil(() =>
            {
                var shapes = connector.GetBlendShapes();
                return !shapes.IsEmpty && shapes[0] == 3f;
            }, 2000));
        }
        finally
        {
            connector.Teardown();
        }
    }

    [TestMethod, Timeout(5000)]
    public void SleepWhenIdleAndWakeImmediatelyOnDataOrTeardown()
    {
        var connector = CreateConnector();
        using var sender = new UdpClient();
        try
        {
            Assert.IsTrue(connector.Connect());

            var sw = Stopwatch.StartNew();
            Assert.IsTrue(connector.GetBlendShapes().IsEmpty);
            Assert.IsTrue(sw.ElapsedMilliseconds >= 70, "Idle read must block briefly so VRCFT's tight Update loop does not spin CPU.");

            var readTask = Task.Run(() => connector.GetBlendShapes().ToArray());
            Send(sender, connector, BuildPacket(5f));
            Assert.IsTrue(readTask.Wait(1000));
            Assert.AreEqual(5f, readTask.Result[0]);

            var shutdownReadTask = Task.Run(() => connector.GetBlendShapes().ToArray());
            connector.Teardown();
            Assert.IsTrue(shutdownReadTask.Wait(1000));
            Assert.AreEqual(0, shutdownReadTask.Result.Length);
        }
        finally
        {
            connector.Teardown();
        }
    }

    [TestMethod, Timeout(5000)]
    public void RecoverFromTransientSocketErrorsAndPropagateFatalReceiverFaults()
    {
        int call = 0;
        var fatal = new InvalidOperationException("fatal receiver fault");
        var allowFault = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async ValueTask<int> FaultingReceive(Socket socket, Memory<byte> buffer, CancellationToken token)
        {
            int step = Interlocked.Increment(ref call);
            if (step == 1)
                throw new SocketException((int)SocketError.ConnectionReset);
            if (step == 2)
                throw new SocketException((int)SocketError.TimedOut);
            if (step == 3)
            {
                BuildPacket(42f).CopyTo(buffer);
                return LegacyConnector.MinimumPacketSize;
            }

            await allowFault.Task.WaitAsync(token);
            throw fatal;
        }

        var connector = new LegacyConnector(NullLogger.Instance, PicoPrograms.PicoConnect, port: 0, FaultingReceive);
        try
        {
            Assert.IsTrue(connector.Connect());
            Assert.IsTrue(SpinWait.SpinUntil(() =>
            {
                var sample = connector.GetBlendShapes();
                return !sample.IsEmpty && sample[0] == 42f;
            }, 2000));

            allowFault.SetResult();
            IOException? caught = null;
            Assert.IsTrue(SpinWait.SpinUntil(() =>
            {
                try
                {
                    connector.GetBlendShapes();
                    return false;
                }
                catch (IOException ex)
                {
                    caught = ex;
                    return true;
                }
            }, 2000));

            Assert.AreSame(fatal, caught!.InnerException);
            Assert.IsNotNull(connector.LocalEndPoint); // Cached endpoint remains safe after socket disposal
        }
        finally
        {
            connector.Teardown();
        }
    }

    [TestMethod, Timeout(10000)]
    public void IsolateConsumerSnapshotFromConcurrentIncomingFrames()
    {
        var connector = CreateConnector();
        using var sender = new UdpClient();
        try
        {
            Assert.IsTrue(connector.Connect());
            Send(sender, connector, BuildPacket(1f));

            ReadOnlySpan<float> first = default;
            for (int attempt = 0; attempt < 20 && first.IsEmpty; attempt++)
                first = connector.GetBlendShapes();

            Assert.AreEqual(Pxr.BLEND_SHAPE_NUMS, first.Length);

            Send(sender, connector, BuildPacket(2f));
            Assert.IsTrue(SpinWait.SpinUntil(() => connector.HasPendingSample, 2000));

            foreach (float v in first)
                Assert.AreEqual(1f, v, "Background UDP writes must not mutate the span already handed to Update().");

            var second = connector.GetBlendShapes();
            Assert.AreEqual(Pxr.BLEND_SHAPE_NUMS, second.Length);
            foreach (float v in second)
                Assert.AreEqual(2f, v);
        }
        finally
        {
            connector.Teardown();
        }
    }
}
