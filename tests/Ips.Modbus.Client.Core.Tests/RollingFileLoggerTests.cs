using System.Diagnostics;
using System.Text.Json;
using Ips.Modbus.Client.Core.Observability;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed partial class RollingFileLoggerTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 20, 17, 10, 5, 123, TimeSpan.Zero);

    [LoggerMessage(EventId = 0, Level = LogLevel.Information, Message = "Check {TargetServer} {Password}")]
    private static partial void LogCheck(ILogger logger, string targetServer, string password);

    [LoggerMessage(EventId = 0, Level = LogLevel.Error, Message = "Op failed")]
    private static partial void LogOpFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 0, Level = LogLevel.Information, Message = "Line {Index} payload-0123456789012345678901234567890123456789")]
    private static partial void LogPayloadLine(ILogger logger, int index);

    [LoggerMessage(EventId = 0, Level = LogLevel.Information, Message = "Burst message {Index}")]
    private static partial void LogBurst(ILogger logger, int index);

    [LoggerMessage(EventId = 0, Level = LogLevel.Warning, Message = "{Message}")]
    private static partial void LogWarn(ILogger logger, string message);

    [LoggerMessage(EventId = 0, Level = LogLevel.Information, Message = "{Message}")]
    private static partial void LogInfo(ILogger logger, string message);

    [Fact]
    public void PathResolverBuildsDefaultCommandAndSessionFilenamesAndRejectsConflicts()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "ips-base");

        // Non-run command default filename
        Assert.True(LogFilePathResolver.TryResolve(
            "read",
            sessionName: null,
            shortSessionId: null,
            FixedNow,
            baseDir,
            logDirFlag: null,
            envLogDir: null,
            logFileFlag: null,
            out var readPath,
            out var err1));
        Assert.Null(err1);
        Assert.Equal(Path.Combine(baseDir, "logs", "ipsModbusClient_read_20261220T171005Z.log"), readPath);

        // Run session filename with invalid chars sanitized
        Assert.True(LogFilePathResolver.TryResolve(
            "run",
            sessionName: "FAT/Substation:Feeder 1*",
            shortSessionId: "a1b2c3d4",
            FixedNow,
            baseDir,
            logDirFlag: null,
            envLogDir: "/custom/logs",
            logFileFlag: null,
            out var runPath,
            out var err2));
        Assert.Null(err2);
        var fileName = Path.GetFileName(runPath!);
        Assert.StartsWith("FAT_Substation_Feeder_1", fileName, StringComparison.Ordinal);
        Assert.EndsWith("_20261220T171005Z_a1b2c3d4.log", fileName, StringComparison.Ordinal);
        Assert.Equal("/custom/logs", Path.GetDirectoryName(runPath));

        // --log-dir and --log-file mutually exclusive
        Assert.False(LogFilePathResolver.TryResolve(
            "read",
            null,
            null,
            FixedNow,
            baseDir,
            logDirFlag: "/a",
            envLogDir: null,
            logFileFlag: "/b/out.log",
            out _,
            out var conflictError));
        Assert.Contains("--log-dir", conflictError, StringComparison.Ordinal);
        Assert.Contains("--log-file", conflictError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WritesStructuredTextAndOtelJsonWithTraceCorrelationAndRedaction()
    {
        var tempDir = CreateTempDir();
        try
        {
            var time = new FakeTimeProvider(FixedNow);
            var resource = IpsResourceInfo.Create(time);
            var redactor = new SecretRedactor(["secret-123"]);
            var levelSwitch = new LogLevelSwitch(LogLevel.Information);
            using var warnings = new StringWriter();

            // Text format
            var textPath = Path.Combine(tempDir, "app.log");
            var textProvider = new RollingFileLoggerProvider(
                new RollingFileLoggerOptions(textPath, LogFileFormat.Text, MaxFileSizeMb: 10, MaxFiles: 5),
                resource,
                levelSwitch,
                time,
                redactor,
                warnings.WriteLine);

            using (var factory = LoggerFactory.Create(b =>
            {
                b.SetMinimumLevel(LogLevel.Trace);
                b.AddProvider(textProvider);
            }))
            {
                var logger = factory.CreateLogger("Ips.Modbus.Client.Core");
                IpsLogMessages.SessionStarted(logger, "sess-1", "MySession");
                LogOpFailed(logger, new InvalidOperationException("Boom with Password=pw1 and secret-123"));
            }

            await textProvider.DisposeAsync();
            var textLines = await File.ReadAllLinesAsync(textPath);
            Assert.Equal(2, textLines.Length);
            Assert.StartsWith("2026-12-20T17:10:05.123Z [INF] [Ips.Modbus.Client.Core] Session started", textLines[0], StringComparison.Ordinal);
            Assert.Contains("| ", textLines[0], StringComparison.Ordinal);
            Assert.Contains("session_id=sess-1", textLines[0], StringComparison.Ordinal);
            Assert.DoesNotContain("pw1", textLines[1], StringComparison.Ordinal);
            Assert.DoesNotContain("secret-123", textLines[1], StringComparison.Ordinal);

            // JSON format with Activity trace_id / span_id
            var jsonPath = Path.Combine(tempDir, "app-json.log");
            using var source = new ActivitySource("Ips.Test.Json");
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == "Ips.Test.Json",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            };
            ActivitySource.AddActivityListener(listener);

            var jsonProvider = new RollingFileLoggerProvider(
                new RollingFileLoggerOptions(jsonPath, LogFileFormat.Json, MaxFileSizeMb: 10, MaxFiles: 5),
                resource,
                levelSwitch,
                time,
                redactor,
                warnings.WriteLine);

            string expectedTraceId;
            string expectedSpanId;
            using (var factory = LoggerFactory.Create(b =>
            {
                b.SetMinimumLevel(LogLevel.Trace);
                b.AddProvider(jsonProvider);
            }))
            using (var activity = source.StartActivity("test.span")!)
            {
                expectedTraceId = activity.TraceId.ToString();
                expectedSpanId = activity.SpanId.ToString();
                var logger = factory.CreateLogger("Ips.Modbus.Client.Core");
                LogCheck(logger, "10.0.1.20:502", "hidden-val");
                LogOpFailed(logger, new InvalidOperationException("err secret-123"));
            }

            await jsonProvider.DisposeAsync();
            var jsonLines = await File.ReadAllLinesAsync(jsonPath);
            Assert.Equal(2, jsonLines.Length);

            using var first = JsonDocument.Parse(jsonLines[0]);
            var r = first.RootElement;
            Assert.Equal("2026-12-20T17:10:05.123Z", r.GetProperty("timestamp").GetString());
            Assert.Equal("Information", r.GetProperty("level").GetString());
            Assert.Equal("Ips.Modbus.Client.Core", r.GetProperty("category").GetString());
            Assert.Equal(0, r.GetProperty("event_id").GetInt32());
            Assert.Equal(expectedTraceId, r.GetProperty("trace_id").GetString());
            Assert.Equal(expectedSpanId, r.GetProperty("span_id").GetString());
            Assert.Equal("ips", r.GetProperty("service").GetProperty("namespace").GetString());
            Assert.Equal("ipsModbusClient", r.GetProperty("service").GetProperty("name").GetString());
            Assert.Equal(resource.Version, r.GetProperty("service").GetProperty("version").GetString());
            Assert.Equal(resource.InstanceId, r.GetProperty("service").GetProperty("instance_id").GetString());
            Assert.Equal("10.0.1.20:502", r.GetProperty("attributes").GetProperty("TargetServer").GetString());
            Assert.Equal(SecretRedactor.RedactedPlaceholder, r.GetProperty("attributes").GetProperty("Password").GetString());
            Assert.Equal(JsonValueKind.Null, r.GetProperty("exception").ValueKind);

            using var second = JsonDocument.Parse(jsonLines[1]);
            Assert.DoesNotContain("secret-123", second.RootElement.GetProperty("exception").GetString() ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(string.Empty, warnings.ToString());
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public async Task RotatesFilesWithinMaxFilesBoundForMaxFiles3AndMaxFiles1()
    {
        var tempDir = CreateTempDir();
        try
        {
            var time = new FakeTimeProvider(FixedNow);
            var resource = IpsResourceInfo.Create(time);
            var levelSwitch = new LogLevelSwitch(LogLevel.Information);

            // MaxFiles = 3
            var base3 = Path.Combine(tempDir, "rot3.log");
            await using (var provider = new RollingFileLoggerProvider(
                new RollingFileLoggerOptions(base3, LogFileFormat.Text, MaxFileSizeMb: 1, MaxFiles: 3, MaxFileSizeBytesOverride: 220),
                resource,
                levelSwitch,
                time,
                SecretRedactor.Default))
            {
                var logger = provider.CreateLogger("Rot");
                for (var i = 0; i < 20; i++)
                {
                    LogPayloadLine(logger, i);
                }
            }

            Assert.True(File.Exists(base3));
            Assert.True(File.Exists(Path.Combine(tempDir, "rot3.1.log")));
            Assert.True(File.Exists(Path.Combine(tempDir, "rot3.2.log")));
            Assert.False(File.Exists(Path.Combine(tempDir, "rot3.3.log")));

            // MaxFiles = 1
            var base1 = Path.Combine(tempDir, "rot1.log");
            await using (var provider = new RollingFileLoggerProvider(
                new RollingFileLoggerOptions(base1, LogFileFormat.Text, MaxFileSizeMb: 1, MaxFiles: 1, MaxFileSizeBytesOverride: 220),
                resource,
                levelSwitch,
                time,
                SecretRedactor.Default))
            {
                var logger = provider.CreateLogger("Rot");
                for (var i = 0; i < 10; i++)
                {
                    LogPayloadLine(logger, i);
                }
            }

            Assert.True(File.Exists(base1));
            Assert.False(File.Exists(Path.Combine(tempDir, "rot1.1.log")));
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public async Task BoundedQueueDropsOldestAndEmitsSingleNotice()
    {
        var tempDir = CreateTempDir();
        try
        {
            var time = new FakeTimeProvider(FixedNow);
            var resource = IpsResourceInfo.Create(time);
            var levelSwitch = new LogLevelSwitch(LogLevel.Information);
            var filePath = Path.Combine(tempDir, "overflow.log");

            var slowFs = new DelayedRollingFileSystem(TimeSpan.FromMilliseconds(15));
            await using (var provider = new RollingFileLoggerProvider(
                new RollingFileLoggerOptions(filePath, LogFileFormat.Json, MaxFileSizeMb: 10, MaxFiles: 5, QueueCapacity: 4),
                resource,
                levelSwitch,
                time,
                SecretRedactor.Default,
                fileSystem: slowFs))
            {
                var logger = provider.CreateLogger("Overflow");
                for (var i = 0; i < 100; i++)
                {
                    LogBurst(logger, i);
                }
            }

            var lines = await File.ReadAllLinesAsync(filePath);
            var dropNotices = lines
                .Select(l => JsonDocument.Parse(l))
                .Where(d => d.RootElement.GetProperty("event_id").GetInt32() == IpsEventIds.LogEntriesDropped.Id)
                .ToArray();

            try
            {
                Assert.Single(dropNotices);
            }
            finally
            {
                foreach (var d in dropNotices)
                {
                    d.Dispose();
                }
            }
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public async Task FlushesImmediatelyOnWarningAndEveryOneSecondOnInfo()
    {
        var tempDir = CreateTempDir();
        try
        {
            var time = new FakeTimeProvider(FixedNow);
            var resource = IpsResourceInfo.Create(time);
            var levelSwitch = new LogLevelSwitch(LogLevel.Information);
            var filePath = Path.Combine(tempDir, "flush.log");

            await using var provider = new RollingFileLoggerProvider(
                new RollingFileLoggerOptions(filePath, LogFileFormat.Text, MaxFileSizeMb: 10, MaxFiles: 5),
                resource,
                levelSwitch,
                time,
                SecretRedactor.Default);

            var logger = provider.CreateLogger("Flush");
            LogWarn(logger, "Immediate warning");
            await WaitUntilAsync(() => ReadShared(filePath).Contains("Immediate warning", StringComparison.Ordinal));

            LogInfo(logger, "Periodic info");
            // Advance FakeTimeProvider by 1s to trigger periodic flush without disposing.
            await Task.Delay(30);
            time.Advance(TimeSpan.FromSeconds(1));
            await WaitUntilAsync(() => ReadShared(filePath).Contains("Periodic info", StringComparison.Ordinal));
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public async Task MirrorsHexDumpLinesInTextAndJsonModesEvenWhenLogLevelIsWarning()
    {
        var tempDir = CreateTempDir();
        try
        {
            var time = new FakeTimeProvider(FixedNow);
            var resource = IpsResourceInfo.Create(time);
            var levelSwitch = new LogLevelSwitch(LogLevel.Warning);

            var textPath = Path.Combine(tempDir, "hex.log");
            await using (var provider = new RollingFileLoggerProvider(
                new RollingFileLoggerOptions(textPath, LogFileFormat.Text, MaxFileSizeMb: 10, MaxFiles: 5),
                resource,
                levelSwitch,
                time,
                SecretRedactor.Default))
            {
                provider.EnqueueHexDump(FixedNow, "[2026-12-20T17:10:05.123Z] TX target=10.0.1.20:502 tid=0x0001 uid=1 fc=0x03 len=12: 00 01");
            }

            var textContent = await File.ReadAllTextAsync(textPath);
            Assert.Contains("TX target=10.0.1.20:502", textContent, StringComparison.Ordinal);

            var jsonPath = Path.Combine(tempDir, "hex-json.log");
            await using (var provider = new RollingFileLoggerProvider(
                new RollingFileLoggerOptions(jsonPath, LogFileFormat.Json, MaxFileSizeMb: 10, MaxFiles: 5),
                resource,
                levelSwitch,
                time,
                SecretRedactor.Default))
            {
                provider.EnqueueHexDump(FixedNow, "[2026-12-20T17:10:05.123Z] RX target=10.0.1.20:502 tid=0x0001 uid=1 fc=0x03 len=13 rtt=2.14ms: 00 01");
            }

            var jsonLine = (await File.ReadAllLinesAsync(jsonPath)).Single();
            using var doc = JsonDocument.Parse(jsonLine);
            Assert.Equal(IpsEventIds.HexDumpMirrored.Id, doc.RootElement.GetProperty("event_id").GetInt32());
            Assert.Contains("RX target=10.0.1.20:502", doc.RootElement.GetProperty("message").GetString() ?? string.Empty, StringComparison.Ordinal);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public async Task DisablesFileLoggingWithWarningOnInitialOpenAndMidStreamIoErrors()
    {
        var tempDir = CreateTempDir();
        try
        {
            var time = new FakeTimeProvider(FixedNow);
            var resource = IpsResourceInfo.Create(time);
            var levelSwitch = new LogLevelSwitch(LogLevel.Information);

            // Initial open failure: regular file blocks parent directory
            var blocker = Path.Combine(tempDir, "blocker");
            await File.WriteAllTextAsync(blocker, "not a directory");
            using var openWarnings = new StringWriter();

            await using (var provider = new RollingFileLoggerProvider(
                new RollingFileLoggerOptions(Path.Combine(blocker, "app.log"), LogFileFormat.Text, 10, 5),
                resource,
                levelSwitch,
                time,
                SecretRedactor.Default,
                openWarnings.WriteLine))
            {
                var openLogger = provider.CreateLogger("Test");
                LogInfo(openLogger, "Should not throw");
                Assert.True(provider.IsDisabled);
            }

            Assert.Contains("File logging disabled", openWarnings.ToString(), StringComparison.Ordinal);

            // Mid-stream I/O failure via injectable file system
            var failFs = new FailingWriteFileSystem(failAfterWrites: 1);
            using var writeWarnings = new StringWriter();

            await using (var provider = new RollingFileLoggerProvider(
                new RollingFileLoggerOptions(Path.Combine(tempDir, "midstream.log"), LogFileFormat.Text, 10, 5),
                resource,
                levelSwitch,
                time,
                SecretRedactor.Default,
                writeWarnings.WriteLine,
                failFs))
            {
                var logger = provider.CreateLogger("Test");
                LogWarn(logger, "First succeeds");
                LogWarn(logger, "Second fails");
                await WaitUntilAsync(() => provider.IsDisabled);
                LogWarn(logger, "After disable is ignored");
            }

            Assert.Contains("Disk full", writeWarnings.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ips-modbus-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupTempDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private static string ReadShared(string path)
    {
        if (!File.Exists(path))
        {
            return string.Empty;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                Assert.Fail("Condition was not satisfied before timeout.");
            }

            await Task.Delay(15);
        }
    }

    private sealed class DelayedRollingFileSystem(TimeSpan delay) : IRollingFileSystem
    {
        private readonly PhysicalRollingFileSystem _inner = new();

        public void EnsureDirectory(string directoryPath) => _inner.EnsureDirectory(directoryPath);

        public Stream OpenAppend(string path) => new DelayedStream(_inner.OpenAppend(path), delay);

        public long GetFileLength(string path) => _inner.GetFileLength(path);

        public bool Exists(string path) => _inner.Exists(path);

        public void MoveOverwrite(string sourcePath, string destinationPath) => _inner.MoveOverwrite(sourcePath, destinationPath);

        public void DeleteIfExists(string path) => _inner.DeleteIfExists(path);

        private sealed class DelayedStream(Stream inner, TimeSpan delay) : Stream
        {
            public override bool CanRead => inner.CanRead;
            public override bool CanSeek => inner.CanSeek;
            public override bool CanWrite => inner.CanWrite;
            public override long Length => inner.Length;
            public override long Position { get => inner.Position; set => inner.Position = value; }
            public override void Flush() => inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
            public override void SetLength(long value) => inner.SetLength(value);
            public override void Write(byte[] buffer, int offset, int count)
            {
                Thread.Sleep(delay);
                inner.Write(buffer, offset, count);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    inner.Dispose();
                }

                base.Dispose(disposing);
            }
        }
    }

    private sealed class FailingWriteFileSystem(int failAfterWrites) : IRollingFileSystem
    {
        private readonly int _failAfterWrites = failAfterWrites;
        private int _writes;

        public void EnsureDirectory(string directoryPath)
        {
        }

        public Stream OpenAppend(string path) => new FailingStream(this);

        public long GetFileLength(string path) => 0;

        public bool Exists(string path) => false;

        public void MoveOverwrite(string sourcePath, string destinationPath)
        {
        }

        public void DeleteIfExists(string path)
        {
        }

        private sealed class FailingStream(FailingWriteFileSystem owner) : MemoryStream
        {
            public override void Write(byte[] buffer, int offset, int count)
            {
                if (Interlocked.Increment(ref owner._writes) > owner._failAfterWrites)
                {
                    throw new IOException("Disk full");
                }

                base.Write(buffer, offset, count);
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                if (Interlocked.Increment(ref owner._writes) > owner._failAfterWrites)
                {
                    throw new IOException("Disk full");
                }

                base.Write(buffer);
            }
        }
    }
}
