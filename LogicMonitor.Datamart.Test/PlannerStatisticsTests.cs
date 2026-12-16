using Microsoft.EntityFrameworkCore;

namespace LogicMonitor.Datamart.Test;

/// <summary>
/// MS-30131 offline tests of the post-sync ANALYZE: which statements run, on which provider, and how failures are handled.
/// </summary>
public class PlannerStatisticsTests
{
	private static readonly string[] ExpectedPostgresStatements =
	[
		"ANALYZE \"TimeSeriesDataAggregations\";",
		"ANALYZE \"DeviceDataSourceInstanceDataPoints\";",
		"ANALYZE \"DeviceDataSourceInstances\";",
		"ANALYZE \"DeviceDataSources\";",
		"ANALYZE \"Devices\";",
	];

	/// <summary>
	/// On PostgreSQL the five tables the low-resolution sync writes are analysed, TimeSeriesDataAggregations first.
	/// </summary>
	[Fact]
	public void Postgres_AnalyzesTheFiveSyncTables_InOrder()
	{
		using var context = new NpgsqlContext(new DbContextOptionsBuilder<Context>()
			.UseNpgsql("Host=unused.invalid;Database=Datamart")
			.Options);

		PlannerStatistics.GetLowResolutionSyncAnalyzeStatements(context)
			.Should().Equal(ExpectedPostgresStatements);
	}

	/// <summary>
	/// SQL Server datamarts run no ANALYZE statement (MUST 3).
	/// </summary>
	[Fact]
	public async Task SqlServer_RunsNoAnalyzeStatement()
	{
		using var context = new SqlServerContext(new DbContextOptionsBuilder<Context>()
			.UseSqlServer("Server=unused.invalid;Database=Datamart")
			.Options);
		var logger = new RecordingLogger();

		PlannerStatistics.GetLowResolutionSyncAnalyzeStatements(context).Should().BeEmpty();
		var analysed = await PlannerStatistics.RefreshLowResolutionSyncTablesAsync(context, logger, TestContext.Current.CancellationToken);

		analysed.Should().Be(0);
		logger.Entries.Should().BeEmpty("no statement was attempted, so nothing succeeded or failed");
	}

	/// <summary>
	/// The in-memory provider used by tests runs no ANALYZE statement.
	/// </summary>
	[Fact]
	public void InMemory_RunsNoAnalyzeStatement()
	{
		using var context = new InMemoryContext(new DbContextOptionsBuilder<Context>()
			.UseInMemoryDatabase(Guid.NewGuid().ToString())
			.Options);

		PlannerStatistics.GetLowResolutionSyncAnalyzeStatements(context).Should().BeEmpty();
	}

	/// <summary>
	/// A failed ANALYZE is logged as a warning naming the statement, is not thrown, and the other tables are still analysed (MUST 4).
	/// </summary>
	[Fact]
	public async Task FailedAnalyze_IsLoggedAsWarning_AndTheRestStillRun()
	{
		var logger = new RecordingLogger();
		var executed = new List<string>();

		var succeeded = await PlannerStatistics.RunAsync(
			ExpectedPostgresStatements,
			(sql, _) =>
			{
				executed.Add(sql);
				return sql == ExpectedPostgresStatements[0]
					? throw new InvalidOperationException("permission denied for table TimeSeriesDataAggregations")
					: Task.CompletedTask;
			},
			logger,
			TestContext.Current.CancellationToken);

		succeeded.Should().Be(4);
		executed.Should().Equal(ExpectedPostgresStatements);
		var warning = logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning).Subject;
		warning.Message.Should().Contain(ExpectedPostgresStatements[0]).And.Contain("permission denied");
		logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Error);
	}

	/// <summary>
	/// Every ANALYZE failing still does not throw.
	/// </summary>
	[Fact]
	public async Task EveryAnalyzeFailing_DoesNotThrow()
	{
		var logger = new RecordingLogger();

		var succeeded = await PlannerStatistics.RunAsync(
			ExpectedPostgresStatements,
			(_, _) => throw new TimeoutException("command timed out"),
			logger,
			TestContext.Current.CancellationToken);

		succeeded.Should().Be(0);
		logger.Entries.Where(e => e.Level == LogLevel.Warning).Should().HaveCount(ExpectedPostgresStatements.Length);
	}

	/// <summary>
	/// Cancellation of the sync is not swallowed as a warning.
	/// </summary>
	[Fact]
	public async Task Cancellation_IsRethrown()
	{
		using var cancellationTokenSource = new CancellationTokenSource();
		var logger = new RecordingLogger();

		var act = () => PlannerStatistics.RunAsync(
			ExpectedPostgresStatements,
			(_, token) =>
			{
				cancellationTokenSource.Cancel();
				token.ThrowIfCancellationRequested();
				return Task.CompletedTask;
			},
			logger,
			cancellationTokenSource.Token);

		await act.Should().ThrowAsync<OperationCanceledException>();
		logger.Entries.Should().NotContain(e => e.Level == LogLevel.Warning);
	}

	/// <summary>
	/// The ANALYZE timeout is longer than Npgsql's 30 second default, which AU's largest tables approach.
	/// </summary>
	[Fact]
	public void AnalyzeTimeout_ExceedsTheNpgsqlDefault()
		=> PlannerStatistics.AnalyzeCommandTimeout.Should().BeGreaterThan(TimeSpan.FromSeconds(30));
}
