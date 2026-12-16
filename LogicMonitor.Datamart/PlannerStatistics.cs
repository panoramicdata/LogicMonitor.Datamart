using Npgsql;

namespace LogicMonitor.Datamart;

/// <summary>
/// Refreshes PostgreSQL planner statistics on the tables the low-resolution sync writes (MS-30131).
/// </summary>
internal static class PlannerStatistics
{
	// MS-30131 A monthly load is about 2.5% of a mature table, below autovacuum's 10% analyse threshold.
	internal static readonly TimeSpan AnalyzeCommandTimeout = TimeSpan.FromMinutes(15);

	// TimeSeriesDataAggregations first: it is the table whose stale statistics broke reports.
	internal static readonly Type[] LowResolutionSyncEntityTypes =
	[
		typeof(TimeSeriesDataAggregationStoreItem),
		typeof(ResourceDataSourceInstanceDataPointStoreItem),
		typeof(ResourceDataSourceInstanceStoreItem),
		typeof(ResourceDataSourceStoreItem),
		typeof(ResourceStoreItem),
	];

	/// <summary>
	/// Returns the ANALYZE statements for the low-resolution sync's tables, or none when the provider is not PostgreSQL.
	/// </summary>
	internal static IReadOnlyList<string> GetLowResolutionSyncAnalyzeStatements(Context context)
	{
		ArgumentNullException.ThrowIfNull(context);

		if (!context.Database.IsNpgsql())
		{
			return [];
		}

		var sqlGenerationHelper = context.GetService<ISqlGenerationHelper>();
		return [.. LowResolutionSyncEntityTypes.Select(type => BuildAnalyzeStatement(context.Model, sqlGenerationHelper, type))];
	}

	/// <summary>
	/// Runs ANALYZE on the low-resolution sync's tables on PostgreSQL. A failure is logged as a warning and never thrown.
	/// </summary>
	/// <returns>The number of tables analysed.</returns>
	internal static async Task<int> RefreshLowResolutionSyncTablesAsync(
		Context context,
		ILogger logger,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(logger);

		var statements = GetLowResolutionSyncAnalyzeStatements(context);
		if (statements.Count == 0)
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
				statements,
				(sql, token) => context.Database.ExecuteSqlRawAsync(sql, token),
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
	/// Runs each statement in turn, logging a failure as a warning and carrying on with the next.
	/// </summary>
	/// <returns>The number of statements that succeeded.</returns>
	internal static async Task<int> RunAsync(
		IReadOnlyList<string> statements,
		Func<string, CancellationToken, Task> executeAsync,
		ILogger logger,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(statements);
		ArgumentNullException.ThrowIfNull(executeAsync);
		ArgumentNullException.ThrowIfNull(logger);

		var succeeded = 0;
		foreach (var statement in statements)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var stopwatch = Stopwatch.StartNew();
			try
			{
				await executeAsync(statement, cancellationToken).ConfigureAwait(false);
				succeeded++;
				logger.LogInformation(
					"Planner statistics: {Statement} completed in {DurationMs}ms.",
					statement,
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
					"Planner statistics refresh failed after {DurationMs}ms; the sync continues: {Statement}: {Message}",
					stopwatch.ElapsedMilliseconds,
					statement,
					ex.Message);
			}
		}

		return succeeded;
	}

	private static string BuildAnalyzeStatement(IModel model, ISqlGenerationHelper sqlGenerationHelper, Type entityClrType)
	{
		var entityType = model.FindEntityType(entityClrType)
			?? throw new InvalidOperationException($"Entity type {entityClrType.Name} is not in the model.");
		var tableName = entityType.GetTableName()
			?? throw new InvalidOperationException($"Entity type {entityClrType.Name} is not mapped to a table.");
		return $"ANALYZE {sqlGenerationHelper.DelimitIdentifier(tableName, entityType.GetSchema())};";
	}
}
