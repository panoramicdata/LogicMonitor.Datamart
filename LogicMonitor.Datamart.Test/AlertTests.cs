namespace LogicMonitor.Datamart.Test;

/// <summary>
/// Exercises alert-related Datamart synchronization and cached retrieval scenarios.
/// </summary>
/// <param name="iTestOutputHelper">xUnit output helper used for logging.</param>
public class AlertTests(ITestOutputHelper iTestOutputHelper) : TestWithOutput(iTestOutputHelper)
{
	/// <summary>
	/// Updates device entities required by downstream alert synchronization flows.
	/// </summary>
	[Fact]
	public async Task UpdateDevices()
	{
		await DatamartClient
			.AddOrUpdate<Resource, ResourceStoreItem>(
				context => context.Devices,
				true,
				LoggerFactory.CreateLogger(nameof(AlertTests)),
				TestNotificationReceiver,
				TestContext.Current.CancellationToken)
			.ConfigureAwait(true);
	}

	/// <summary>
	/// Synchronizes alert data for the previous 24-hour window and validates a result is returned.
	/// </summary>
	[Fact]
	public async Task Get24HoursOfAlerts()
	{
		var startDateTimeUtc = DateTime.UtcNow.AddHours(-24);

		var updatedAlertStats = await new AlertSync(
				DatamartClient,
				startDateTimeUtc,
				LoggerFactory)
			.DifferentialLoopTaskAsync(TestContext.Current.CancellationToken)
			.ConfigureAwait(true);

		updatedAlertStats.Should().NotBeNull();
	}

	/// <summary>
	/// Retrieves cached alerts for a historical range using explicit filter arguments.
	/// </summary>
	[Fact]
	public async Task GetCachedAlertsAsync()
	{
		var startDateTimeUtc = DateTimeOffset.UtcNow.AddDays(-10);
		var endDateTimeUtc = DateTimeOffset.UtcNow.AddDays(-5);
		var result = await DatamartClient.GetCachedAlertsAsync(new CachedAlertQuery
		{
			StartSeconds = startDateTimeUtc.ToUnixTimeSeconds(),
			EndSeconds = endDateTimeUtc.ToUnixTimeSeconds(),
			IncludeInactive = true,
			Skip = null,
			Take = null,
			Id = null,
			AckFilter = new AckFilter(),
			MonitorObjectGroups = ["PDL"],
			MonitorObjectName = null,
			MonitorObjectId = null,
			AlertTypes = null,
			ResourceTemplateDisplayName = null,
			ResourceTemplateId = null,
			InstanceName = null,
			DataPointName = null,
			AlertLevels = null,
			OrderBy = null,
			OrderDirection = Api.Filters.OrderDirection.Asc,
			SdtFilter = new SdtFilter(),
			ProblemSignature = null,
			IsPercentageAvailability = true,
		}).ConfigureAwait(true);
		result.Should().NotBeNull();
	}

	/// <summary>
	/// Retrieves cached alerts with no device group filter, expressed both ways.
	/// </summary>
	/// <remarks>
	/// Issue #44: monitorObjectGroups is optional - it is the "no device group filter" case - and used
	/// to be declared non-nullable, so a caller passing null (which is what the parameter means when it
	/// has no group to filter on) got a compiler warning it could not honestly silence. An empty
	/// collection now means the same thing, where First() previously threw for it.
	/// </remarks>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task GetCachedAlertsAsync_WithNoMonitorObjectGroups_Succeeds(bool useEmptyCollectionRatherThanNull)
	{
		var startDateTimeUtc = DateTimeOffset.UtcNow.AddDays(-10);
		var endDateTimeUtc = DateTimeOffset.UtcNow.AddDays(-5);
		var result = await DatamartClient.GetCachedAlertsAsync(new CachedAlertQuery
		{
			StartSeconds = startDateTimeUtc.ToUnixTimeSeconds(),
			EndSeconds = endDateTimeUtc.ToUnixTimeSeconds(),
			IncludeInactive = true,
			Skip = null,
			Take = null,
			Id = null,
			AckFilter = new AckFilter(),
			MonitorObjectGroups = useEmptyCollectionRatherThanNull ? [] : null,
			MonitorObjectName = null,
			MonitorObjectId = null,
			AlertTypes = null,
			ResourceTemplateDisplayName = null,
			ResourceTemplateId = null,
			InstanceName = null,
			DataPointName = null,
			AlertLevels = null,
			OrderBy = null,
			OrderDirection = Api.Filters.OrderDirection.Asc,
			SdtFilter = new SdtFilter(),
			ProblemSignature = null,
			IsPercentageAvailability = true,
		}).ConfigureAwait(true);
		result.Should().NotBeNull();
	}
}
