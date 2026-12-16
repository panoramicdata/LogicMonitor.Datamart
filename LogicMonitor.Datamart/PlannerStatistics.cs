using Npgsql;

namespace LogicMonitor.Datamart;

/// <summary>
/// Refreshes PostgreSQL planner statistics on the tables the low-resolution sync writes (MS-30131).
/// </summary>
internal static class PlannerStatistics
{
	// MS-30131 A monthly load is about 2.5% of a mature table, below autovacuum's 10% analyse threshold.
	internal static readonly TimeSpan AnalyzeCommandTimeout = TimeSpan.FromMinutes(15);

	/// <summary>
	/// One literal ANALYZE per table, TimeSeriesDataAggregations first: its stale statistics are the ones that broke reports.
	/// </summary>
	internal static readonly IReadOnlyList<AnalyzeStep> LowResolutionSyncSteps =
	[
		new(typeof(TimeSeriesDataAggregationStoreItem), "TimeSeriesDataAggregations", (database, token) => database.ExecuteSqlAsync($"ANALYZE \"TimeSeriesDataAggregations\";", token)),
		new(typeof(ResourceDataSourceInstanceDataPointStoreItem), "DeviceDataSourceInstanceDataPoints", (database, token) => database.ExecuteSqlAsync($"ANALYZE \"DeviceDataSourceInstanceDataPoints\";", token)),
		new(typeof(ResourceDataSourceInstanceStoreItem), "DeviceDataSourceInstances", (database, token) => database.ExecuteSqlAsync($"ANALYZE \"DeviceDataSourceInstances\";", token)),
		new(typeof(ResourceDataSourceStoreItem), "DeviceDataSources", (database, token) => database.ExecuteSqlAsync($"ANALYZE \"DeviceDataSources\";", token)),
		new(typeof(ResourceStoreItem), "Devices", (database, token) => database.ExecuteSqlAsync($"ANALYZE \"Devices\";", token)),
	];

	/// <summary>
	/// Runs ANALYZE on the low-resolution sync's tables on PostgreSQL. A failure is logged as a warning and never thrown.
	/// </summary>
	/// <returns>The number of tables analysed; 0 when the provider is not PostgreSQL.</returns>
	internal static async Task<int> RefreshLowResolutionSyncTablesAsync(
		Context context,
		ILogger logger,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(logger);

		if (!context.Database.IsNpgsql())
		{
			return 0;
		}

		context.Database.SetCommandTimeout(AnalyzeCommandTimeout);

		// PostgreSQL skips a table it may not analyse with only a WARNING notice, not an error.
		void OnNotice(object? sender, NpgsqlNoticeEventArgs e)
			=> logger.LogWarning(
				"Planner statistics refresh: PostgreSQL reported {Severity}: {Message}",
				e.Notice.Severity,
				e.Notice.MessageText);

		var connection = (NpgsqlConnection)context.Database.GetDbConnection();
		connection.Notice += OnNotice;
		try
		{
			return await RunAsync(
				[.. LowResolutionSyncSteps.Select(step => (step.TableName, (Func<CancellationToken, Task>)(token => step.AnalyzeAsync(context.Database, token))))],
				logger,
				cancellationToken)
				.ConfigureAwait(false);
		}
		finally
		{
			connection.Notice -= OnNotice;
		}
	}

	/// <summary>
	/// Runs each table's ANALYZE in turn, logging a failure as a warning and carrying on with the next.
	/// </summary>
	/// <returns>The number of tables whose ANALYZE succeeded.</returns>
	internal static async Task<int> RunAsync(
		IReadOnlyList<(string TableName, Func<CancellationToken, Task> AnalyzeAsync)> steps,
		ILogger logger,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(steps);
		ArgumentNullException.ThrowIfNull(logger);

		var succeeded = 0;
		foreach (var (tableName, analyzeAsync) in steps)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var stopwatch = Stopwatch.StartNew();
			try
			{
				await analyzeAsync(cancellationToken).ConfigureAwait(false);
				succeeded++;
				logger.LogInformation(
					"Planner statistics: ANALYZE {TableName} completed in {DurationMs}ms.",
					tableName,
					stopwatch.ElapsedMilliseconds);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				logger.LogWarning(
					ex,
					"Planner statistics refresh failed after {DurationMs}ms; the sync continues: ANALYZE {TableName}: {Message}",
					stopwatch.ElapsedMilliseconds,
					tableName,
					ex.Message);
			}
		}

		return succeeded;
	}

	/// <summary>
	/// A table the low-resolution sync writes, and its ANALYZE.
	/// </summary>
	internal sealed record AnalyzeStep(
		Type EntityClrType,
		string TableName,
		Func<DatabaseFacade, CancellationToken, Task<int>> AnalyzeAsync);
}
