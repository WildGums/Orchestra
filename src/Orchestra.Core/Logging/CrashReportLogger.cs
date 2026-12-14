namespace Orchestra;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Catel;
using Catel.IoC;
using Catel.Logging;
using Microsoft.Extensions.Logging;
using Orc.FileSystem;
using Orchestra.Logging;

/// <summary>
/// Writes crash reports for unhandled application, dispatcher, and unobserved task exceptions.
/// </summary>
public class CrashReportLogger : IConstructAtStartup
{
    private readonly ILogger<CrashReportLogger> _logger;
    private readonly LogDirectoryProvider _logDirectoryProvider;
    private readonly ITimeProvider _timeProvider;
    private readonly IDirectoryService _directoryService;
    private readonly IFileService _fileService;
    private readonly IInMemoryLoggingContainer _inMemoryLoggingContainer;
    private readonly Queue<ExceptionInfo> _lastFirstChanceExceptions = new Queue<ExceptionInfo>();
    private readonly HashSet<Exception> _handledExceptions = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Dispatcher> _attachedDispatchers = new HashSet<Dispatcher>();

    private bool _isAppDomainInitialized;
    private Application? _application;
    private bool _handledException;


    public CrashReportLogger(ILogger<CrashReportLogger> logger, LogDirectoryProvider logDirectoryProvider, 
        ITimeProvider timeProvider, IDirectoryService directoryService, IFileService fileService,
        IInMemoryLoggingContainer inMemoryLoggingContainer)
    {
        _logger = logger;
        _logDirectoryProvider = logDirectoryProvider;
        _timeProvider = timeProvider;
        _directoryService = directoryService;
        _fileService = fileService;
        _inMemoryLoggingContainer = inMemoryLoggingContainer;

        Initialize();
    }

    /// <summary>
    /// Initializes crash reporting.
    /// </summary>
    public virtual void Initialize()
    {
        if (CatelEnvironment.IsInDesignMode)
        {
            return;
        }

        Cleanup();
        Attach();
    }

    /// <summary>
    /// Deletes crash reports last modified more than one calendar month ago.
    /// </summary>
    protected virtual void Cleanup()
    {
        try
        {
            var directory = _logDirectoryProvider.ProvideDirectory();
            if (!_directoryService.Exists(directory))
            {
                return;
            }

            var cutoff = _timeProvider.GetUtcNow().AddMonths(-1).UtcDateTime;
            var files = _directoryService.GetFiles(directory, $"{LogFilePrefixes.CrashReport}*.log", SearchOption.TopDirectoryOnly);
            foreach (var file in files)
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        _fileService.Delete(file);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
                {
                    _logger.LogError(exception, "Failed to delete expired crash report '{FileName}'", file);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            _logger.LogError(exception, "Failed to clean up expired crash reports");
        }
    }

    /// <summary>
    /// Subscribes to application-wide exceptions and exceptions on the calling thread's dispatcher.
    /// Call this on each additional UI thread to include its dispatcher.
    /// </summary>
    public virtual void Attach()
    {
        lock (_attachedDispatchers)
        {
            AttachToAppDomain();
            AttachToApplication();
        }
    }

    /// <summary>
    /// Unsubscribes from all exception events and attached dispatchers.
    /// </summary>
    public virtual void Detach()
    {
        lock (_attachedDispatchers)
        {
            DetachFromAppDomain();
            DetachFromApplication();
        }
    }

    protected virtual void AttachToAppDomain()
    {
        if (CatelEnvironment.IsInDesignMode)
        {
            return;
        }

        if (_isAppDomainInitialized)
        {
            return;
        }

        _logger.LogDebug("Attaching from AppDomain");

        _isAppDomainInitialized = true;

        var appDomain = AppDomain.CurrentDomain;
        appDomain.UnhandledException += OnAppDomainUnhandledException;
        appDomain.FirstChanceException += OnAppDomainFirstChanceException;
        TaskScheduler.UnobservedTaskException += OnTaskSchedulerUnobservedTaskException;
    }

    protected virtual void DetachFromAppDomain()
    {
        if (!_isAppDomainInitialized)
        {
            return;
        }

        _logger.LogDebug("Detaching from AppDomain");

        var appDomain = AppDomain.CurrentDomain;
        appDomain.UnhandledException -= OnAppDomainUnhandledException;
        appDomain.FirstChanceException -= OnAppDomainFirstChanceException;
        TaskScheduler.UnobservedTaskException -= OnTaskSchedulerUnobservedTaskException;

        _isAppDomainInitialized = false;
    }

    protected virtual void AttachToApplication()
    {
        if (CatelEnvironment.IsInDesignMode)
        {
            return;
        }

        var application = Application.Current;
        if (_application is null && application is not null)
        {
            _logger.LogDebug("Attaching to Application");

            application.DispatcherUnhandledException += OnDispatcherUnhandledException;
            _application = application;
        }

        var dispatcher = Dispatcher.CurrentDispatcher;
        if (dispatcher == _application?.Dispatcher)
        {
            return;
        }

        lock (_attachedDispatchers)
        {
            if (_attachedDispatchers.Add(dispatcher))
            {
                dispatcher.UnhandledException += OnDispatcherUnhandledException;
            }
        }
    }

    protected virtual void DetachFromApplication()
    {
        lock (_attachedDispatchers)
        {
            foreach (var dispatcher in _attachedDispatchers)
            {
                dispatcher.UnhandledException -= OnDispatcherUnhandledException;
            }

            _attachedDispatchers.Clear();
        }

        var application = _application;
        if (application is not null)
        {
            _logger.LogDebug("Detaching from Application");

            application.DispatcherUnhandledException -= OnDispatcherUnhandledException;
            _application = null;
        }
    }

    private void OnAppDomainUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        _logger.LogDebug("AppDomain unhandled exception");

        if (_handledException)
        {
            _logger.LogDebug("Already handled an unhandled exception");
            return;
        }

        if (!HandleException((Exception)e.ExceptionObject))
        {
            _handledException = true;
            Process.GetCurrentProcess().Kill();
        }
    }

    private void OnAppDomainFirstChanceException(object? sender, FirstChanceExceptionEventArgs e)
    {
        var exceptionInfo = new ExceptionInfo(e.Exception, DateTimeOffset.UtcNow);

        lock (_lastFirstChanceExceptions)
        {
            if (!_lastFirstChanceExceptions.Any(x => Equals(x.Exception, e.Exception)))
            {
                _lastFirstChanceExceptions.Enqueue(exceptionInfo);
            }

            while (_lastFirstChanceExceptions.Count > 5)
            {
                _lastFirstChanceExceptions.Dequeue();
            }
        }
    }

    private void OnDispatcherUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger.LogDebug("Dispatcher unhandled exception");

        if (_handledException)
        {
            _logger.LogDebug("Already handled an unhandled exception");
            return;
        }

        if (!HandleException(e.Exception))
        {
            _handledException = true;
            Process.GetCurrentProcess().Kill();
        }
    }

    private void OnTaskSchedulerUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        _logger.LogDebug("TaskScheduler unobserved task exception");

        HandleException(e.Exception);
    }

    private bool HandleException(Exception ex)
    {
        bool alreadyHandled;

        lock (_handledExceptions)
        {
            alreadyHandled = !_handledExceptions.Add(ex);
        }

        if (alreadyHandled)
        {
            _logger.LogDebug("Already handled this unhandled exception");
            return true;
        }

        var unhandledException = new ExceptionInfo(ex, DateTimeOffset.UtcNow);
        ExceptionInfo[] firstChanceExceptions;
        lock (_lastFirstChanceExceptions)
        {
            firstChanceExceptions = _lastFirstChanceExceptions.ToArray();
        }

        try
        {
            var directory = _logDirectoryProvider.ProvideDirectory();

            var fileName = WriteCrashReport(directory, unhandledException, firstChanceExceptions);
            _logger.LogError(ex, "An unhandled exception occurred. Crash report written to '{FileName}'", fileName);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            _logger.LogError(exception, "Failed to write a crash report for an unhandled exception");
            Trace.TraceError("Failed to write a crash report for an unhandled exception: {0}", exception);
            _logger.LogError(ex, "An unhandled exception occurred");
        }

        _logger.LogInformation("An unhandled exception occurred, checking if it is a known KB issue: {ExceptionMessage}", ex.Message);

        var fileLoadException = ex as FileLoadException;
        if (fileLoadException is not null)
        {
            if (fileLoadException.Message.Contains("System, Version=2.0.5.0") ||
                fileLoadException.Message.Contains("System.Core, Version=2.0.5.0"))
            {
                // KB2468871
                const string message = "Unfortunately the application stopped working. It looks like a system update is not installed. Please make sure to update Windows or to download the patch manually from http://support.microsoft.com/kb/2468871";

                ShowMessage(message);

                return false;
            }
        }

        _logger.LogInformation("Below is a list of the last first chance exceptions that occurred. It might provide more information to the issue.");

        lock (_lastFirstChanceExceptions)
        {
            while (_lastFirstChanceExceptions.Count > 0)
            {
                var firstChanceException = _lastFirstChanceExceptions.Dequeue();

                _logger.LogInformation("================================================================================================");
                _logger.LogInformation(string.Empty);
                _logger.LogInformation(firstChanceException.Exception, "First-chance exception observed at {Timestamp}", firstChanceException.Timestamp);
                _logger.LogInformation(string.Empty);
            }
        }

        return true;
    }

    private string WriteCrashReport(string directory, ExceptionInfo exception, ExceptionInfo[] firstChanceExceptions)
    {
        var logEntries = _inMemoryLoggingContainer.LogEntries.TakeLast(10).ToArray();

        _directoryService.Create(directory);

        var fileName = Path.Combine(directory, $"{LogFilePrefixes.CrashReport}-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.log");
        
        using (var stream = new FileStream(fileName, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        using (var writer = new StreamWriter(stream))
        {
            writer.WriteLine("Recent log entries (up to 10):");
            foreach (var logEntry in logEntries)
            {
                writer.WriteLine($"{logEntry.DateTime:O} [{logEntry.LogLevel}] {logEntry.Category}: {logEntry.Message}");
            }

            writer.WriteLine();
            writer.WriteLine($"Unhandled exception observed at {exception.Timestamp:O}:");
            writer.WriteLine(exception.Exception);
            writer.WriteLine();
            writer.WriteLine("Recent first-chance exceptions:");

            foreach (var firstChanceException in firstChanceExceptions)
            {
                writer.WriteLine("================================================================================================");
                writer.WriteLine($"First-chance exception observed at {firstChanceException.Timestamp:O}:");
                writer.WriteLine(firstChanceException.Exception);
            }
        }

        return fileName;
    }

    private sealed class ExceptionInfo
    {
        public ExceptionInfo(Exception exception, DateTimeOffset timestamp)
        {
            Exception = exception;
            Timestamp = timestamp;
        }

        public Exception Exception { get; }

        public DateTimeOffset Timestamp { get; }
    }

    private void ShowMessage(string content)
    {
        _logger.LogError(content);

        var finalMessage = $"{content}\n\nNote: you can use CTRL + C to copy this message into the clipboard";

        MessageBox.Show(finalMessage);
    }
}
