using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Pico4SAFTExtTrackingModule.PacketLogger;

[TestClass]
public class PacketLoggerShould
{
    [TestMethod, Timeout(5000)]
    public void KeepOnlyNewestPendingSampleWithoutBlockingProducerAndDrainOnDispose()
    {
        string path = Path.GetTempFileName();
        using var writerBlocked = new ManualResetEventSlim();
        using var unblockWriter = new ManualResetEventSlim();

        var extractor = new IntExtractor(value =>
        {
            if (value == 1)
            {
                writerBlocked.Set();
                Assert.IsTrue(unblockWriter.Wait(TimeSpan.FromSeconds(3)));
            }
            return value.ToString();
        });

        var logger = new PacketLogger<int>(path, extractor);
        try
        {
            logger.UpdateValue(1);
            Assert.IsTrue(writerBlocked.Wait(TimeSpan.FromSeconds(2)));

            var sw = Stopwatch.StartNew();
            for (int v = 2; v <= 5_000; v++)
                logger.UpdateValue(v);

            Assert.IsTrue(sw.ElapsedMilliseconds < 2000, "Producer must never block on slow disk writes.");

            unblockWriter.Set();
            logger.Dispose();
            logger.Dispose(); // Idempotent

            CollectionAssert.AreEqual(new[] { "value", "1", "5000" }, File.ReadAllLines(path));
        }
        finally
        {
            unblockWriter.Set();
            logger.Dispose();
            File.Delete(path);
        }
    }

    [TestMethod, Timeout(5000)]
    public void IsolateFileCreationAndRowWriteErrorsWithSingleErrorLog()
    {
        string dirPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dirPath);
        string rowFilePath = Path.GetTempFileName();

        try
        {
            // 1. File.CreateText fails when target path is an existing directory
            int createErrors = 0;
            var createLog = CreateErrorCountingLogger(() => Interlocked.Increment(ref createErrors));
            using (var badPathLogger = new PacketLogger<int>(dirPath, new IntExtractor(v => v.ToString()), createLog.Object))
            {
                badPathLogger.UpdateValue(1);
            }
            Assert.AreEqual(1, Volatile.Read(ref createErrors));

            // 2. Row formatting / writing fails mid-stream
            int rowErrors = 0;
            var rowLog = CreateErrorCountingLogger(() => Interlocked.Increment(ref rowErrors));
            var rowLogger = new PacketLogger<int>(rowFilePath, new IntExtractor(_ => throw new IOException("disk full")), rowLog.Object);
            rowLogger.UpdateValue(10);
            rowLogger.Dispose();
            rowLogger.UpdateValue(11); // Must silently no-op after failure/dispose
            Assert.AreEqual(1, Volatile.Read(ref rowErrors));
        }
        finally
        {
            Directory.Delete(dirPath, recursive: true);
            File.Delete(rowFilePath);
        }
    }

    private static Mock<ILogger> CreateErrorCountingLogger(Action onError)
    {
        var logMock = new Mock<ILogger>();
        logMock.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        logMock.Setup(l => l.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
            .Callback(onError);
        return logMock;
    }

    private sealed class IntExtractor(Func<int, string> format) : IDataExtractor<int>
    {
        public void Clone(in int obj, ref int ret) => ret = obj;
        public string GetCSVHeader(char delimiter) => "value";
        public string ToCSV(in int obj, char delimiter) => format(obj);
    }
}
