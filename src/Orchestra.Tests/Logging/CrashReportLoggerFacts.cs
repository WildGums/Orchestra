namespace Orchestra.Tests;

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Catel;
using Catel.IoC;
using Catel.Logging;
using Catel.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Orc.FileSystem;
using Orchestra.Logging;

[TestFixture, NonParallelizable]
public class CrashReportLoggerFacts
{
    private string _directory = string.Empty;
    private ServiceProvider _serviceProvider = null!;
    private CrashReportLogger _helper = null!;
    private InMemoryLoggingContainer _inMemoryLoggingContainer = null!;
    private Mock<IDirectoryService> _directoryService = null!;
    private Mock<IFileService> _fileService = null!;
    private Mock<ITimeProvider> _timeProvider = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"OrchestraCrashReportTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        _inMemoryLoggingContainer = new InMemoryLoggingContainer();

        var appDataService = new Mock<IAppDataService>();
        appDataService.Setup(x => x.GetApplicationDataDirectory(Catel.IO.ApplicationDataTarget.UserRoaming)).Returns(_directory);
        _directoryService = new Mock<IDirectoryService>();
        _directoryService.Setup(x => x.Create(It.IsAny<string>())).Callback<string>(directory =>
        {
            Directory.CreateDirectory(directory);
        });
        _directoryService.Setup(x => x.Exists(It.IsAny<string>())).Returns<string>(Directory.Exists);
        _directoryService.Setup(x => x.GetFiles(It.IsAny<string>(), It.IsAny<string>(), SearchOption.TopDirectoryOnly))
            .Returns<string, string, SearchOption>(Directory.GetFiles);
        _fileService = new Mock<IFileService>();
        _fileService.Setup(x => x.Delete(It.IsAny<string>())).Callback<string>(File.Delete);
        _timeProvider = new Mock<ITimeProvider>();
        _timeProvider.Setup(x => x.GetUtcNow()).Returns(new DateTimeOffset(2026, 12, 3, 10, 11, 12, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOrchestraCore();
        services.AddSingleton(appDataService.Object);
        services.AddSingleton(_directoryService.Object);
        services.AddSingleton(_fileService.Object);
        services.AddSingleton(_timeProvider.Object);
        services.AddSingleton<IInMemoryLoggingContainer>(_inMemoryLoggingContainer);
        _serviceProvider = services.BuildServiceProvider();
        _helper = _serviceProvider.GetRequiredService<CrashReportLogger>();
        _helper.Detach();
    }

    [TearDown]
    public void TearDown()
    {
        _helper.Detach();
        _serviceProvider.Dispose();

        var logDirectory = Path.Combine(_directory, "log");
        if (Directory.Exists(logDirectory))
        {
            foreach (var file in Directory.GetFiles(logDirectory))
            {
                File.Delete(file);
            }

            Directory.Delete(logDirectory);
        }
        else if (File.Exists(logDirectory))
        {
            File.Delete(logDirectory);
        }

        Directory.Delete(_directory);
    }

    [Test]
    public async Task HandleException_Writes_The_Unhandled_Exception_To_The_Configured_Log_Directory()
    {
        var exception = new InvalidOperationException("Unhandled exception", new Exception("Inner exception"));
        var firstChanceException = new Exception($"First chance {Guid.NewGuid():N}");
        var before = DateTimeOffset.UtcNow;

        var result = await HandleExceptionAsync(exception, firstChanceException);
        var after = DateTimeOffset.UtcNow;

        Assert.That(result, Is.True);
        var files = Directory.GetFiles(Path.Combine(_directory, "log"), $"{LogFilePrefixes.CrashReport}-*.log");
        Assert.That(files, Has.Length.EqualTo(1));
        var report = await File.ReadAllTextAsync(files[0]);
        Assert.That(report, Does.Contain(exception.ToString()));
        Assert.That(report, Does.Contain("Recent first-chance exceptions:"));
        var match = Regex.Match(report, $@"First-chance exception observed at (?<time>\S+):\s+{Regex.Escape(firstChanceException.ToString())}");
        Assert.That(match.Success, Is.True);
        Assert.That(Regex.Matches(report, Regex.Escape(firstChanceException.ToString())), Has.Count.EqualTo(1));
        var timestamp = DateTimeOffset.ParseExact(match.Groups["time"].Value, "O", CultureInfo.InvariantCulture);
        Assert.That(timestamp, Is.InRange(before, after));
    }

    [Test]
    public async Task HandleException_Continues_When_The_Report_Cannot_Be_Written()
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "log"), "not a directory");

        var result = await HandleExceptionAsync(new Exception("Unhandled exception"));

        Assert.That(result, Is.True);
    }

    [Test]
    public void WriteCrashReport_Includes_First_Chance_Exceptions_And_Uses_Unique_Files()
    {
        var method = typeof(CrashReportLogger).GetMethod("WriteCrashReport", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(method, Is.Not.Null);
        var directory = Path.Combine(_directory, "log");
        var exception = new Exception("Unhandled exception");
        var firstChanceExceptions = new[] { new Exception("First"), new Exception("Second") };
        var exceptionInfoType = typeof(CrashReportLogger).GetNestedType("ExceptionInfo", BindingFlags.NonPublic);
        Assert.That(exceptionInfoType, Is.Not.Null);
        var timestamp = new DateTimeOffset(2026, 12, 3, 10, 11, 12, TimeSpan.Zero);
        var unhandledInfo = Activator.CreateInstance(exceptionInfoType!, exception, timestamp);
        var firstChanceInfos = Array.CreateInstance(exceptionInfoType!, firstChanceExceptions.Length);
        firstChanceInfos.SetValue(Activator.CreateInstance(exceptionInfoType!, firstChanceExceptions[0], timestamp.AddSeconds(-2)), 0);
        firstChanceInfos.SetValue(Activator.CreateInstance(exceptionInfoType!, firstChanceExceptions[1], timestamp.AddSeconds(-1)), 1);

        var firstFile = (string)method!.Invoke(_helper, new object[] { directory, unhandledInfo!, firstChanceInfos })!;
        var secondFile = (string)method.Invoke(_helper, new object[] { directory, unhandledInfo!, firstChanceInfos })!;

        Assert.That(secondFile, Is.Not.EqualTo(firstFile));
        var report = File.ReadAllText(firstFile);
        Assert.That(report, Does.Contain(exception.ToString()));
        Assert.That(report, Does.Contain(firstChanceExceptions[0].ToString()));
        Assert.That(report, Does.Contain(firstChanceExceptions[1].ToString()));
        Assert.That(report, Does.Contain($"Unhandled exception observed at {timestamp:O}:"));
        Assert.That(report, Does.Contain($"First-chance exception observed at {timestamp.AddSeconds(-2):O}:"));
        Assert.That(report, Does.Contain($"First-chance exception observed at {timestamp.AddSeconds(-1):O}:"));
        Assert.That(report.IndexOf("First", StringComparison.Ordinal), Is.LessThan(report.IndexOf("Second", StringComparison.Ordinal)));
        Assert.That(File.Exists(secondFile), Is.True);
    }

    [TestCase(0)]
    [TestCase(3)]
    [TestCase(10)]
    [TestCase(12)]
    public async Task HandleException_Prepends_Only_The_Last_Ten_Log_Entries(int entryCount)
    {
        var timestamp = new DateTimeOffset(2026, 12, 3, 10, 11, 12, TimeSpan.Zero);
        var entries = Enumerable.Range(0, entryCount).Select(index => new LogEntry
        {
            DateTime = timestamp.AddSeconds(index),
            LogLevel = LogLevel.Warning,
            Category = "CrashReportTest",
            Message = $"Log entry {index}"
        }).ToArray();
        foreach (var entry in entries)
        {
            _inMemoryLoggingContainer.Add(entry);
        }

        await HandleExceptionAsync(new Exception("Unhandled exception"));

        var file = Directory.GetFiles(Path.Combine(_directory, "log"), $"{LogFilePrefixes.CrashReport}-*.log").Single();
        var report = await File.ReadAllTextAsync(file);
        var logSection = report.Substring(0, report.IndexOf("Unhandled exception observed at", StringComparison.Ordinal));
        var lines = logSection.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        var expectedLines = entries.TakeLast(10).Select(entry => $"{entry.DateTime:O} [{entry.LogLevel}] {entry.Category}: {entry.Message}");
        Assert.That(lines[0], Is.EqualTo("Recent log entries (up to 10):"));
        Assert.That(lines.Skip(1), Is.EqualTo(expectedLines));
    }

    [Test]
    public async Task HandleException_Writes_Only_One_Report_For_The_Same_Exception()
    {
        var exception = new Exception("Unhandled exception");

        await HandleExceptionAsync(exception);
        await HandleExceptionAsync(exception);

        Assert.That(Directory.GetFiles(Path.Combine(_directory, "log"), $"{LogFilePrefixes.CrashReport}-*.log"), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task HandleException_Writes_Separate_Reports_For_Distinct_Exceptions_With_The_Same_Message()
    {
        await HandleExceptionAsync(new Exception("Unhandled exception"));
        await HandleExceptionAsync(new Exception("Unhandled exception"));

        Assert.That(Directory.GetFiles(Path.Combine(_directory, "log"), $"{LogFilePrefixes.CrashReport}-*.log"), Has.Length.EqualTo(2));
    }

    [Test]
    public async Task HandleException_Does_Not_Write_A_Duplicate_Report_While_The_First_Is_In_Progress()
    {
        using var writingStarted = new ManualResetEventSlim();
        using var continueWriting = new ManualResetEventSlim();
        _directoryService.Setup(x => x.Create(It.IsAny<string>())).Callback<string>(directory =>
        {
            writingStarted.Set();
            if (!continueWriting.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("Timed out waiting to finish writing the crash report.");
            }

            Directory.CreateDirectory(directory);
        });
        var exception = new Exception("Unhandled exception");
#pragma warning disable IDISP013 // Awaited in finally before the synchronization events are disposed.
        var firstHandling = Task.Run(() => HandleExceptionAsync(exception));
#pragma warning restore IDISP013

        try
        {
            Assert.That(writingStarted.Wait(TimeSpan.FromSeconds(10)), Is.True);
            Assert.That(await HandleExceptionAsync(exception), Is.True);
            _directoryService.Verify(x => x.Create(It.IsAny<string>()), Times.Once);
        }
        finally
        {
            continueWriting.Set();
            await firstHandling;
        }

        Assert.That(Directory.GetFiles(Path.Combine(_directory, "log"), $"{LogFilePrefixes.CrashReport}-*.log"), Has.Length.EqualTo(1));
    }

    [Test]
    public void Initialize_Deletes_Only_Crash_Reports_Older_Than_One_Calendar_Month()
    {
        var directory = Path.Combine(_directory, "log");
        Directory.CreateDirectory(directory);
        var cutoff = _timeProvider.Object.GetUtcNow().AddMonths(-1).UtcDateTime;
        var oldReport = Path.Combine(directory, $"{LogFilePrefixes.CrashReport}-old.log");
        var boundaryReport = Path.Combine(directory, $"{LogFilePrefixes.CrashReport}-boundary.log");
        var recentReport = Path.Combine(directory, $"{LogFilePrefixes.CrashReport}-recent.log");
        var applicationLog = Path.Combine(directory, "Application-old.log");
        foreach (var file in new[] { oldReport, boundaryReport, recentReport, applicationLog })
        {
            File.WriteAllText(file, "test log");
        }

        File.SetLastWriteTimeUtc(oldReport, cutoff.AddDays(-1));
        File.SetLastWriteTimeUtc(boundaryReport, cutoff);
        File.SetLastWriteTimeUtc(recentReport, cutoff.AddDays(1));
        File.SetLastWriteTimeUtc(applicationLog, cutoff.AddDays(-1));

        _helper.Initialize();

        Assert.That(File.Exists(oldReport), Is.False);
        Assert.That(File.Exists(boundaryReport), Is.True);
        Assert.That(File.Exists(recentReport), Is.True);
        Assert.That(File.Exists(applicationLog), Is.True);
    }

    [Test]
    public void Cleanup_Continues_When_Deleting_An_Expired_Report_Fails()
    {
        var directory = Path.Combine(_directory, "log");
        Directory.CreateDirectory(directory);
        var lockedReport = Path.Combine(directory, $"{LogFilePrefixes.CrashReport}-locked.log");
        var oldReport = Path.Combine(directory, $"{LogFilePrefixes.CrashReport}-old.log");
        foreach (var file in new[] { lockedReport, oldReport })
        {
            File.WriteAllText(file, "test log");
            File.SetLastWriteTimeUtc(file, _timeProvider.Object.GetUtcNow().AddMonths(-2).UtcDateTime);
        }

        _directoryService.Setup(x => x.GetFiles(directory, $"{LogFilePrefixes.CrashReport}*.log", SearchOption.TopDirectoryOnly))
            .Returns(new[] { lockedReport, oldReport });
        _fileService.Setup(x => x.Delete(lockedReport)).Throws(new IOException("Report is locked"));

        _helper.Initialize();

        Assert.That(File.Exists(lockedReport), Is.True);
        Assert.That(File.Exists(oldReport), Is.False);
    }

    private async Task<bool> HandleExceptionAsync(Exception exception, Exception? firstChanceException = null)
    {
        Assert.That(_helper, Is.InstanceOf<IConstructAtStartup>());
        Assert.That(_serviceProvider.GetRequiredService<CrashReportLogger>(), Is.SameAs(_helper));
        if (firstChanceException is not null)
        {
            var firstChanceMethod = typeof(CrashReportLogger).GetMethod("OnAppDomainFirstChanceException", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(firstChanceMethod, Is.Not.Null);
            firstChanceMethod!.Invoke(_helper, new object?[] { null, new FirstChanceExceptionEventArgs(firstChanceException) });
            firstChanceMethod.Invoke(_helper, new object?[] { null, new FirstChanceExceptionEventArgs(firstChanceException) });
        }

        var method = typeof(CrashReportLogger).GetMethod("HandleExceptionAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(method, Is.Not.Null);
        var task = (Task<bool>)method!.Invoke(_helper, new object[] { exception })!;
        return await task;
    }
}
