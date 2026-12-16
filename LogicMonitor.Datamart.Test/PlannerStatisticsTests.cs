using Microsoft.EntityFrameworkCore;

namespace LogicMonitor.Datamart.Test;

/// <summary>
/// MS-30131 offline tests of the post-sync ANALYZE: which tables, on which provider, and how failures are handled.
/// </summary>
public class PlannerStatisticsTests
{
	private static readonly string[] ExpectedTables =
	[
		"TimeSeriesDataAggregations",
		"DeviceDataSourceInstanceDataPoints",
		"DeviceDataSourceInstances",
		"DeviceDataSources",
		"Devices",
	];

	/// <summary>
	/// The five tables the low-resolution sync writes are analysed, TimeSeriesDataAggregations first.
	/// </summary>
	[Fact]
	public void Steps_AreTheFiveSyncTables_InOrder()
		=> PlannerStatistics.LowResolutionSyncSteps.Select(step => step.TableName).Should().Equal(ExpectedTables);

	/// <summary>
	/// Each written-out table name is the one the PostgreSQL model maps the entity to, so a rename cannot leave a table unanalysed.
	/// </summary>
	[Fact]
	public void Steps_MatchThePostgresModel()
	{
		using var context = new NpgsqlContext(new DbContextOptionsBuilder<Context>()
			.UseNpgsql("Host=unused.invalid;Database=Datamart")
			.Options);

		foreach (var step in PlannerStatistics.LowResolutionSyncSteps)
		{
			var entityType = context.Model.FindEntityType(step.EntityClrType);
			entityType.Should().NotBeNull();
			entityType!.GetTableName().Should().Be(step.TableName);
			entityType.GetSchema().Should().BeNull("the ANALYZE statements are written without a schema");
		}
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

		var analysed = await PlannerStatistics.RefreshLowResolutionSyncTablesAsync(context, logger, TestContext.Current.CancellationToken);

		analysed.Should().Be(0);
		logger.Entries.Should().BeEmpty("no statement was attempted, so nothing succeeded or failed");
	}

	/// <summary>
	/// The in-memory provider used by tests runs no ANALYZE statement.
	/// </summary>
	[Fact]
	public async Task InMemory_RunsNoAnalyzeStatement()
	{
		using var context = new InMemoryContext(new DbContextOptionsBuilder<Context>()
			.UseInMemoryDatabase(Guid.NewGuid().ToString())
			.Options);
		var logger = new RecordingLogger();

		var analysed = await PlannerStatistics.RefreshLowResolutionSyncTablesAsync(context, logger, TestContext.Current.CancellationToken);

		analysed.Should().Be(0);
		logger.Entries.Should().BeEmpty();
	}

	/// <summary>
	/// A failed ANALYZE is logged as a warning naming the table, is not thrown, and the other tables are still analysed (MUST 4).
	/// </summary>
	[Fact]
	public async Task FailedAnalyze_IsLoggedAsWarning_AndTheRestStillRun()
	{
		var logger = new RecordingLogger();
		var executed = new List<string>();

		var succeeded = await PlannerStatistics.RunAsync(
			Steps(table =>
			{
				executed.Add(table);
				return table == ExpectedTables[0]
					? throw new InvalidOperationException("permission denied for table TimeSeriesDataAggregations")
					: Task.CompletedTask;
			}),
			logger,
			TestContext.Current.CancellationToken);

		succeeded.Should().Be(4);
		executed.Should().Equal(ExpectedTables);
		var warning = logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning).Subject;
		warning.Message.Should().Contain(ExpectedTables[0]).And.Contain("permission denied");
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
			Steps(_ => throw new TimeoutException("command timed out")),
			logger,
			TestContext.Current.CancellationToken);

		succeeded.Should().Be(0);
		logger.Entries.Where(e => e.Level == LogLevel.Warning).Should().HaveCount(ExpectedTables.Length);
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
			Steps(_ =>
			{
				cancellationTokenSource.Cancel();
				cancellationTokenSource.Token.ThrowIfCancellationRequested();
				return Task.CompletedTask;
			}),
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

	private static List<(string TableName, Func<CancellationToken, Task> AnalyzeAsync)> Steps(Func<string, Task> analyze)
		=> [.. ExpectedTables.Select(table => (table, (Func<CancellationToken, Task>)(_ => analyze(table))))];
}
