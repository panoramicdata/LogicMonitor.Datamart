using System.Collections.Concurrent;

namespace LogicMonitor.Datamart.Test;

/// <summary>
/// A logger that keeps every entry, for asserting on levels and messages.
/// </summary>
internal sealed class RecordingLogger : ILogger, ILoggerFactory
{
	private readonly ConcurrentQueue<(LogLevel Level, EventId EventId, string Message)> _entries = new();

	public IReadOnlyList<(LogLevel Level, EventId EventId, string Message)> Entries => [.. _entries];

	public IDisposable? BeginScope<TState>(TState state) where TState : notnull
	{
		ArgumentNullException.ThrowIfNull(state);
		return null;
	}

	public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

	public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
	{
		ArgumentNullException.ThrowIfNull(formatter);
		_entries.Enqueue((logLevel, eventId, formatter(state, exception)));
	}

	public ILogger CreateLogger(string categoryName)
	{
		ArgumentException.ThrowIfNullOrEmpty(categoryName);
		return this;
	}

	public void AddProvider(ILoggerProvider provider) => ArgumentNullException.ThrowIfNull(provider);

	public void Dispose()
	{
		// Nothing to release.
	}
}
