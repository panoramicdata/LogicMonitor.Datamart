using LogicMonitor.Api;
using LogicMonitor.Datamart.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

namespace LogicMonitor.Datamart.Test;

/// <summary>
/// MS-30131 runs the low-resolution sync against a disposable PostgreSQL and reads the planner statistics back.
/// </summary>
/// <remarks>
/// Needs Docker with Linux containers, which the CI coverage runner does not have, hence the Integration trait.
/// </remarks>
[Trait("Category", "Integration")]
public sealed class PlannerStatisticsPostgresTests : IAsyncLifetime
{
	private const string NewestMonth = "2026-12-01";
	private const int RowsPerMonth = 40_000;

	// 2.5% of three months, the share a monthly load adds to a mature AU table.
	private const int NewMonthRows = 3_000;

	private static readonly string[] SyncTables =
	[
		"TimeSeriesDataAggregations",
		"DeviceDataSourceInstanceDataPoints",
		"DeviceDataSourceInstances",
		"DeviceDataSources",
		"Devices",
	];

	private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18.1").Build();

	/// <inheritdoc />
	public async ValueTask InitializeAsync() => await _postgres.StartAsync(TestContext.Current.CancellationToken);

	/// <inheritdoc />
	public async ValueTask DisposeAsync() => await _postgres.DisposeAsync();

	/// <summary>
	/// After a sync, last_analyze is later than the sync's start and pg_stats for PeriodStart includes the month just loaded (MUST 1).
	/// </summary>
	[Fact]
	public async Task Sync_AnalyzesTheSyncTables_SoTheNewestMonthReachesThePlanner()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		var logger = new RecordingLogger();
		var configuration = CreateConfiguration(aggregationReset: false);
		using var client = await CreateMigratedClientAsync(configuration, logger, cancellationToken);
		await using var connection = await OpenAsync(cancellationToken);

		foreach (var month in new[] { "2026-09-01", "2026-10-01", "2026-11-01" })
		{
			await InsertAggregationsAsync(connection, month, RowsPerMonth, cancellationToken);
		}

		(await ModifiedSinceAnalyzeAsync(connection, 3 * RowsPerMonth, cancellationToken)).Should().Be(3 * RowsPerMonth);
		await AnalyzeAggregationsAsync(connection, cancellationToken);
		await InsertAggregationsAsync(connection, NewestMonth, NewMonthRows, cancellationToken);

		// Control: the state AU was in, with the new month loaded but not in the statistics.
		(await PeriodStartStatisticsIncludeAsync(connection, NewestMonth, cancellationToken)).Should().BeFalse();
		(await ModifiedSinceAnalyzeAsync(connection, NewMonthRows, cancellationToken)).Should().Be(NewMonthRows);

		var syncStart = await DatabaseNowAsync(connection, cancellationToken);
		await new LowResolutionDataSync(client, configuration, logger, null, new TimeProviderService()).ExecuteAsync(cancellationToken);
		NpgsqlConnection.ClearAllPools();
		logger.Entries.Select(e => e.Message).Should().Contain(m => m.StartsWith("Planner statistics: ANALYZE completed on 5 tables", StringComparison.Ordinal));

		foreach (var table in SyncTables)
		{
			(await LastAnalyzeAsync(connection, table, syncStart, cancellationToken))
				.Should().BeAfter(syncStart, "the sync analyses {0}", table);
		}

		(await PeriodStartStatisticsIncludeAsync(connection, NewestMonth, cancellationToken)).Should().BeTrue();
		(await ModifiedSinceAnalyzeAsync(connection, 0, cancellationToken)).Should().Be(0);
		logger.Entries.Should().NotContain(e => e.Level == LogLevel.Warning && e.Message.Contains("Planner statistics", StringComparison.Ordinal));
	}

	/// <summary>
	/// After an aggregation reset, the table is analysed after the TRUNCATE in the same run (MUST 2).
	/// </summary>
	[Fact]
	public async Task AggregationReset_AnalyzesAfterTheTruncate()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		var logger = new RecordingLogger();
		var configuration = CreateConfiguration(aggregationReset: true);
		using var client = await CreateMigratedClientAsync(configuration, logger, cancellationToken);
		await using var connection = await OpenAsync(cancellationToken);

		await InsertAggregationsAsync(connection, "2026-11-01", RowsPerMonth, cancellationToken);
		await AnalyzeAggregationsAsync(connection, cancellationToken);
		(await EstimatedRowsAsync(connection, cancellationToken)).Should().Be(RowsPerMonth);

		var syncStart = await DatabaseNowAsync(connection, cancellationToken);
		await new LowResolutionDataSync(client, configuration, logger, null, new TimeProviderService()).ExecuteAsync(cancellationToken);

		NpgsqlConnection.ClearAllPools();
		(await LastAnalyzeAsync(connection, "TimeSeriesDataAggregations", syncStart, cancellationToken)).Should().BeAfter(syncStart);
		(await EstimatedRowsAsync(connection, cancellationToken))
			.Should().Be(0, "the ANALYZE ran after the reset's TRUNCATE, so it saw the reloaded (here empty) table");
	}

	/// <summary>
	/// The ANALYZE runs with the 15 minute timeout on the sync's own PostgreSQL context, not Npgsql's 30 second default.
	/// </summary>
	[Fact]
	public async Task Refresh_UsesTheLongCommandTimeout_OnTheSyncContext()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		var logger = new RecordingLogger();
		using var client = await CreateMigratedClientAsync(CreateConfiguration(aggregationReset: false), logger, cancellationToken);
		using var context = client.GetContext();

		var analysed = await PlannerStatistics.RefreshLowResolutionSyncTablesAsync(context, logger, cancellationToken);

		analysed.Should().Be(5);
		context.Database.GetCommandTimeout().Should().Be((int)PlannerStatistics.AnalyzeCommandTimeout.TotalSeconds);
	}

	/// <summary>
	/// A role that may not analyse the tables gets PostgreSQL's skip notice logged as a warning, and the sync is not failed (MUST 4).
	/// </summary>
	[Fact]
	public async Task Refresh_WithoutPrivilege_LogsPostgresSkipAsWarning()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		var ownerConfiguration = CreateConfiguration(aggregationReset: false);
		using (await CreateMigratedClientAsync(ownerConfiguration, new RecordingLogger(), cancellationToken))
		{
			await using var connection = await OpenAsync(cancellationToken);
			await CreateReportingRoleAsync(connection, cancellationToken);
		}

		var readerConfiguration = CreateConfiguration(aggregationReset: false);
		readerConfiguration.DatabaseUsername = "reporting";
		readerConfiguration.DatabasePassword = "reporting";
		var logger = new RecordingLogger();
		using var client = new DatamartClient(readerConfiguration, logger);
		using var context = client.GetContext();

		await PlannerStatistics.RefreshLowResolutionSyncTablesAsync(context, logger, cancellationToken);

		logger.Entries
			.Where(e => e.Level == LogLevel.Warning)
			.Select(e => e.Message)
			.Should().Contain(m => m.Contains("TimeSeriesDataAggregations", StringComparison.Ordinal) && m.Contains("skipping", StringComparison.Ordinal));
	}

	private Configuration CreateConfiguration(bool aggregationReset)
	{
		var builder = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString());
		return new Configuration
		{
			Name = "MS-30131",
			StartDateTimeUtc = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero),
			DatabaseType = DatabaseType.Postgres,
			DatabaseServerName = builder.Host!,
			DatabaseServerPort = builder.Port,
			DatabaseName = builder.Database!,
			DatabaseUsername = builder.Username!,
			DatabasePassword = builder.Password!,
			AggregationReset = aggregationReset,
			LogicMonitorClientOptions = new LogicMonitorClientOptions
			{
				Account = "unused",
				AccessId = "unused",
				AccessKey = "unused",
			},
		};
	}

	private static async Task<DatamartClient> CreateMigratedClientAsync(Configuration configuration, RecordingLogger logger, CancellationToken cancellationToken)
	{
		var client = new DatamartClient(configuration, logger);
		await client.EnsureDatabaseCreatedAndSchemaUpdatedAsync(cancellationToken);
		return client;
	}

	private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
	{
		var connection = new NpgsqlConnection(_postgres.GetConnectionString() + ";Timezone=UTC");
		await connection.OpenAsync(cancellationToken);
		return connection;
	}

	// session_replication_role skips the foreign key triggers, so aggregations need no device rows.
	private static async Task InsertAggregationsAsync(NpgsqlConnection connection, string month, int count, CancellationToken cancellationToken)
	{
		await using var command = new NpgsqlCommand(
			"""
			SET session_replication_role = replica;
			INSERT INTO "TimeSeriesDataAggregations"
				("Id", "DeviceDataSourceInstanceDataPointId", "PeriodStart", "PeriodEnd", "Sum", "SumSquared", "DataCount", "NoDataCount")
			SELECT gen_random_uuid(), gen_random_uuid(), @month, @month + INTERVAL '1 month', 1, 1, 1, 0
			FROM generate_series(1, @count);
			SET session_replication_role = origin;
			""",
			connection);
		command.Parameters.AddWithValue("month", DateTime.SpecifyKind(DateTime.Parse(month, CultureInfo.InvariantCulture), DateTimeKind.Utc));
		command.Parameters.AddWithValue("count", count);
		await command.ExecuteNonQueryAsync(cancellationToken);
	}

	private static async Task AnalyzeAggregationsAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
	{
		await using var command = new NpgsqlCommand("ANALYZE \"TimeSeriesDataAggregations\";", connection);
		await command.ExecuteNonQueryAsync(cancellationToken);
	}

	private static async Task CreateReportingRoleAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
	{
		await using var command = new NpgsqlCommand("CREATE ROLE reporting LOGIN PASSWORD 'reporting'; GRANT USAGE ON SCHEMA public TO reporting;", connection);
		await command.ExecuteNonQueryAsync(cancellationToken);
	}

	private static async Task ClearStatisticsSnapshotAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
	{
		await using var command = new NpgsqlCommand("SELECT pg_stat_clear_snapshot();", connection);
		await command.ExecuteNonQueryAsync(cancellationToken);
	}

	private static async Task<DateTime> DatabaseNowAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
	{
		await using var command = new NpgsqlCommand("SELECT clock_timestamp();", connection);
		return (DateTime)(await command.ExecuteScalarAsync(cancellationToken))!;
	}

	// Activity counters reach shared memory up to about ten seconds after a backend goes idle, so poll for them.
	private static async Task<T> PollStatisticAsync<T>(NpgsqlConnection connection, Func<Task<T>> read, Func<T, bool> isSettled, CancellationToken cancellationToken)
	{
		var deadline = DateTime.UtcNow.AddSeconds(30);
		while (true)
		{
			await ClearStatisticsSnapshotAsync(connection, cancellationToken);
			var value = await read();
			if (isSettled(value) || DateTime.UtcNow > deadline)
			{
				return value;
			}

			await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
		}
	}

	private static Task<DateTime?> LastAnalyzeAsync(NpgsqlConnection connection, string table, DateTime after, CancellationToken cancellationToken)
		=> PollStatisticAsync(
			connection,
			async () =>
			{
				await using var command = new NpgsqlCommand("SELECT last_analyze FROM pg_stat_user_tables WHERE relname = @table;", connection);
				command.Parameters.AddWithValue("table", table);
				return await command.ExecuteScalarAsync(cancellationToken) as DateTime?;
			},
			value => value > after,
			cancellationToken);

	private static Task<long> ModifiedSinceAnalyzeAsync(NpgsqlConnection connection, long expected, CancellationToken cancellationToken)
		=> PollStatisticAsync(
			connection,
			async () =>
			{
				await using var command = new NpgsqlCommand("SELECT n_mod_since_analyze FROM pg_stat_user_tables WHERE relname = 'TimeSeriesDataAggregations';", connection);
				return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
			},
			value => value == expected,
			cancellationToken);

	private static async Task<long> EstimatedRowsAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
	{
		await using var command = new NpgsqlCommand("SELECT reltuples FROM pg_class WHERE relname = 'TimeSeriesDataAggregations';", connection);
		return (long)(float)(await command.ExecuteScalarAsync(cancellationToken))!;
	}

	private static async Task<bool> PeriodStartStatisticsIncludeAsync(NpgsqlConnection connection, string month, CancellationToken cancellationToken)
	{
		await using var command = new NpgsqlCommand(
			"""
			SELECT COALESCE(bool_or(most_common_vals::text LIKE '%' || @month || '%' OR histogram_bounds::text LIKE '%' || @month || '%'), false)
			FROM pg_stats WHERE tablename = 'TimeSeriesDataAggregations' AND attname = 'PeriodStart';
			""",
			connection);
		command.Parameters.AddWithValue("month", month);
		return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
	}
}
