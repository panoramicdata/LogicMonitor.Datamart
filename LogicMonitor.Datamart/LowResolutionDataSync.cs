using LogicMonitor.Api.Data;
using LogicMonitor.Api.ScheduledDownTimes;
using LogicMonitor.Api.Time;
using LogicMonitor.Datamart.Interfaces;
using LogicMonitor.Datamart.Notifications;
using PanoramicData.NCalcExtensions;
using System.Globalization;

namespace LogicMonitor.Datamart;

internal class LowResolutionDataSync(
	DatamartClient datamartClient,
	Configuration configuration,
	ILoggerFactory loggerFactory,
	INotificationReceiver? notificationReceiver,
	ITimeProviderService timeProviderService) : LoopInterval(nameof(LowResolutionDataSync), loggerFactory)
{
	private const int DeviceDownTimeWindowSeconds = 3000;

	/// <summary>
	/// Expected data points per day for hourly resolution (3600s step).
	/// Used for logging context only.
	/// </summary>
	private const int ExpectedPointsPerDayHourly = 24;

	/// <summary>
	/// Expected step size in seconds for hourly resolution.
	/// </summary>
	private const long ExpectedHourlyStepSeconds = 3600;

	/// <summary>
	/// Maximum acceptable step size in seconds before considering it throttled.
	/// Set to 4500s (1.25 hours) to allow for minor variations in timing.
	/// 
	/// Note: We use step size as the PRIMARY throttling indicator because:
	/// - Throttled data has larger step sizes (e.g., 7200s for 2-hour aggregation)
	/// - Sparse data (device offline) still has hourly step sizes between available points
	/// - Points-per-day can be misleading when device was legitimately offline
	/// </summary>
	private const long MaxAcceptableStepSeconds = 4500;

	private readonly DatamartClient _datamartClient = datamartClient;
	private readonly Configuration _configuration = configuration;
	private readonly ITimeProviderService _timeProviderService = timeProviderService;
	private readonly INotificationReceiver _notificationReceiver = notificationReceiver ?? new NullNotificationReceiver();

	public override async Task ExecuteAsync(CancellationToken cancellationToken)
	{
		Logger.LogInformation("Data sync started for {DatabaseName}...", _configuration.DatabaseName);

		if (_configuration.AggregationReset == true)
		{
			await AggregationResetAsync(cancellationToken)
				.ConfigureAwait(false);
		}

		List<DataSourceStoreItem> matchingDatabaseDataSourcesNotTracked;
		Dictionary<int, ResourceStoreItem> allDatabaseDevicesByLogicMonitorIdNotTracked;

		using (var contextForReferenceDataNotTracked = _datamartClient.GetContext())
		{
			// Use the database as a reference for what should be loaded in to ensure referential integrity between the data and the DeviceDataSourceInstance
			// Get the configured DataSource names
			Logger.LogInformation(
				"Getting reference data for {DatabaseName}: DataSources...",
				_configuration.DatabaseName);

			var configurationDataSourceNames = _configuration.DataSources.ConvertAll(ds => ds.Name);

			// Get the database DataSources for those that are configured
			matchingDatabaseDataSourcesNotTracked = await contextForReferenceDataNotTracked
				.DataSources
				.AsNoTracking()
				.Where(ds => configurationDataSourceNames.Contains(ds.Name))
				.ToListAsync(cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			Logger.LogInformation(
				"Getting reference data for {DatabaseName}: DataSources found {DatabaseDataSourceCount} in db",
				_configuration.DatabaseName,
				matchingDatabaseDataSourcesNotTracked.Count);

			// Get a list of devices
			allDatabaseDevicesByLogicMonitorIdNotTracked = await contextForReferenceDataNotTracked
				.Devices
				.AsNoTracking()
				.ToDictionaryAsync(
					d => d.LogicMonitorId,
					cancellationToken: cancellationToken)
				.ConfigureAwait(false);
		}

		// Clear out the PortalClient Cache, otherwise we remember all the data values for no reason
		_datamartClient.ClearCache();
		var oldCacheState = _datamartClient.UseCache;
		_datamartClient.UseCache = false;
		try
		{
			// Get the LogicMonitor Ids for those DataSources
			var dataSourceCount = matchingDatabaseDataSourcesNotTracked.Count;
			var dataSourceIndex = 0;
			var dataSourceStopwatch = new Stopwatch();
			var deviceStopwatch = new Stopwatch();
			var notificationStopwatch = Stopwatch.StartNew();
			var totalDurationMsByDeviceLogicMonitorId = new Dictionary<int, long>();
			var overallCacheStats = new CacheStats("Overall");

			foreach (var matchingDatabaseDataSourceNotTracked in matchingDatabaseDataSourcesNotTracked)
			{
				try
				{
					using var dataSourceScope = Logger.BeginScope(
						"Syncing DataSource {DataSourceName} ({DataSourceIndex}/{DataSourceCount})... ",
						matchingDatabaseDataSourceNotTracked.Name,
						dataSourceIndex + 1,
						dataSourceCount
					);

					// Log the start of the sync
					await _notificationReceiver
						.SetStageNameAsync($"Syncing DataSource {matchingDatabaseDataSourceNotTracked.Name}", cancellationToken)
						.ConfigureAwait(false);

					Logger.LogInformation(
						"Getting DeviceDataSourceInstanceDataPoints for {DatabaseName}: DataSource {DataSourceName} ({DataSourceIndex}/{DataSourceCount})... ",
						_configuration.DatabaseName,
						matchingDatabaseDataSourceNotTracked.Name,
						dataSourceIndex + 1,
						dataSourceCount
					);

					var dataSourceCacheStats = new CacheStats($"DataSource {matchingDatabaseDataSourceNotTracked.Name}");
					dataSourceIndex++;
					await ProcessDataSourceAsync(
						allDatabaseDevicesByLogicMonitorIdNotTracked,
						dataSourceIndex,
						dataSourceCount,
						dataSourceStopwatch,
						deviceStopwatch,
						notificationStopwatch,
						totalDurationMsByDeviceLogicMonitorId,
						matchingDatabaseDataSourceNotTracked,
						dataSourceCacheStats,
						cancellationToken)
						.ConfigureAwait(false);

					// Update the overall cache stats
					overallCacheStats.Add(dataSourceCacheStats);
				}
				catch (Exception e)
				{
					Logger.LogError(
						e,
						"An error occurred syncing data for DataSource {DataSourceName} ({DataSourceIndex}/{DataSourceCount}): {Message}.",
						matchingDatabaseDataSourceNotTracked.Name,
						dataSourceIndex + 1,
						dataSourceCount,
						e.Message
					);
				}
			}

			overallCacheStats.Log(Logger);

			await CompleteSyncAsync(
				totalDurationMsByDeviceLogicMonitorId,
				cancellationToken)
				.ConfigureAwait(false);
		}
		finally
		{
			_datamartClient.UseCache = oldCacheState;
		}
	}

	private async Task CompleteSyncAsync(Dictionary<int, long> totalDurationMsByDeviceLogicMonitorId, CancellationToken cancellationToken)
	{
		try
		{
			await UpdateDeviceSyncDuration(
				totalDurationMsByDeviceLogicMonitorId,
				cancellationToken)
				.ConfigureAwait(false);
		}
		finally
		{
			// MS-30131 Runs even if the duration update fails, so the loaded months always reach the planner.
			if (!cancellationToken.IsCancellationRequested)
			{
				await RefreshPlannerStatisticsAsync(cancellationToken).ConfigureAwait(false);
			}
		}
	}

	private async Task RefreshPlannerStatisticsAsync(CancellationToken cancellationToken)
	{
		try
		{
			using var context = _datamartClient.GetContext();
			var analysedCount = await PlannerStatistics
				.RefreshLowResolutionSyncTablesAsync(context, Logger, cancellationToken)
				.ConfigureAwait(false);
			Logger.LogInformation(
				"Planner statistics: ANALYZE completed on {AnalysedCount} tables in {DatabaseName}.",
				analysedCount,
				_configuration.DatabaseName);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			Logger.LogWarning(ex, "Planner statistics refresh failed in {DatabaseName}; the sync continues: {Message}", _configuration.DatabaseName, ex.Message);
		}
	}

	private async Task AggregationResetAsync(CancellationToken cancellationToken)
	{
		using var context = _datamartClient.GetContext();

		// Do the equivalent of a TRUNCATE TABLE for TimeSeriesDataAggregations.  This is a postgres database
		Logger.LogInformation("Aggregation reset: Truncating TimeSeriesDataAggregations table...");
		await context
			.Database
			.ExecuteSqlRawAsync("TRUNCATE TABLE \"TimeSeriesDataAggregations\";", cancellationToken)
			.ConfigureAwait(false);

		// Set DeviceDataSourceInstanceDataPointStoreItem.DataCompleteTo to null for all DeviceDataSourceInstanceDataPointStoreItems
		Logger.LogInformation("Aggregation reset: Setting DeviceDataSourceInstanceDataPoints.DataCompleteTo to null...");
		await context
			.Database
			.ExecuteSqlRawAsync("UPDATE \"DeviceDataSourceInstanceDataPoints\" SET \"DataCompleteTo\" = NULL;", cancellationToken)
			.ConfigureAwait(false);

		Logger.LogInformation("Aggregation reset: Complete.");
	}

	private async Task ProcessDataSourceAsync(
		Dictionary<int, ResourceStoreItem> allDatabaseDevicesByLogicMonitorIdNotTracked,
		int dataSourceIndex,
		int dataSourceCount,
		Stopwatch dataSourceStopwatch,
		Stopwatch deviceStopwatch,
		Stopwatch notificationStopwatch,
		Dictionary<int, long> totalDurationMsByDeviceLogicMonitorId,
		DataSourceStoreItem matchingDatabaseDataSourceNotTracked,
		CacheStats dataSourceCacheStats,
		CancellationToken cancellationToken)
	{
		dataSourceStopwatch.Restart();

		var dataSourceLogicMonitorId = matchingDatabaseDataSourceNotTracked.LogicMonitorId;
		var dataSourceName = matchingDatabaseDataSourceNotTracked.Name;
		try
		{
			var failedDeviceDisplayNames = new List<string>();

			await _notificationReceiver
				.SetStageNameAsync($"Syncing TimeSeriesDataAggregations for {dataSourceName} ({dataSourceIndex}/{dataSourceCount})", cancellationToken)
				.ConfigureAwait(false);

			var configDataSource = _configuration.DataSources
				.First(dsci => dsci.Name == dataSourceName);

			// Only sync the requested devices
			// If no devices are specified in the configuration, sync all devices using the AppliesTo on the DataSource
			var appliesTo = string.IsNullOrWhiteSpace(configDataSource.AppliesTo)
				? matchingDatabaseDataSourceNotTracked.AppliesTo
				: configDataSource.AppliesTo;

			var appliesToMatches = await _datamartClient
				.GetAppliesToAsync(appliesTo, cancellationToken)
				.ConfigureAwait(false);
			var appliesToDeviceIds = appliesToMatches.Select(a => a.Id).ToHashSet();

			// Filter the devices to only those that match the AppliesTo
			var databaseDevicesThatMatchTheAppliesToNotTracked = allDatabaseDevicesByLogicMonitorIdNotTracked
				.Where(kvp => appliesToDeviceIds.Contains(kvp.Key))
				.Select(kvp => kvp.Value)
				.ToList();

			var deviceCount = databaseDevicesThatMatchTheAppliesToNotTracked.Count;
			await _notificationReceiver
				.SetItemCountAsync(deviceCount, cancellationToken)
				.ConfigureAwait(false);

			var deviceIndex = 0;
			foreach (var databaseDeviceNotTracked in databaseDevicesThatMatchTheAppliesToNotTracked)
			{
				deviceIndex++;

				if (notificationStopwatch.Elapsed.TotalSeconds > 5)
				{
					Logger.LogInformation(
						"Getting DeviceDataSourceInstanceDataPoints for {DatabaseName}: DataSource {DataSourceName} ({DataSourceIndex}/{DataSourceCount}): Device {DeviceIndex}/{DeviceCount}...",
						_configuration.DatabaseName,
						dataSourceName,
						dataSourceIndex,
						dataSourceCount,
						deviceIndex,
						deviceCount
					);

					await _notificationReceiver
						.SetItemIndexAsync(deviceIndex + 1, cancellationToken)
						.ConfigureAwait(false);

					notificationStopwatch.Restart();
				}

				var deviceCacheStats = new CacheStats($"Device {databaseDeviceNotTracked.DisplayName}");
				await ProcessDeviceAsync(
					deviceStopwatch,
					totalDurationMsByDeviceLogicMonitorId,
					dataSourceLogicMonitorId,
					failedDeviceDisplayNames,
					deviceIndex,
					deviceCount,
					databaseDeviceNotTracked,
					deviceCacheStats,
					cancellationToken)
				.ConfigureAwait(false);

				// Update the dataSource cache stats
				dataSourceCacheStats.Add(deviceCacheStats);
			}

			LogDeviceFailures(dataSourceName, failedDeviceDisplayNames);
			dataSourceCacheStats.Log(Logger);
		}
		finally
		{
			Logger.LogInformation(
				"Aggregations written for {DatabaseName}: DataSource {DataSourceName} in ({DataSourceDuration}ms).",
					_configuration.DatabaseName,
					dataSourceName,
					dataSourceStopwatch.ElapsedMilliseconds
			);

			// Update the DataSource's LastTimeSeriesDataSyncDurationMs
			using var context = _datamartClient.GetContext();
			// Use ExecuteUpdate to efficiently update this DataSource's LastTimeSeriesDataSyncDurationMs
			await context.DataSources
				.Where(ds => ds.Id == matchingDatabaseDataSourceNotTracked.Id)
				.ExecuteUpdateAsync(
					setters => setters.SetProperty(ds => ds.LastTimeSeriesDataSyncDurationMs, dataSourceStopwatch.ElapsedMilliseconds),
					cancellationToken);
		}
	}

	private void LogDeviceFailures(string dataSourceName, List<string> failedDeviceDisplayNames)
	{
		if (failedDeviceDisplayNames.Count == 0)
		{
			Logger.LogInformation(
				"Aggregations written for {DatabaseName}: {DataSourceName} ({ErrorCount} failed devices).",
				_configuration.DatabaseName,
				dataSourceName,
				failedDeviceDisplayNames.Count
			);
		}
		else
		{
			Logger.LogError(
				"Aggregations written for {DatabaseName}: {DataSourceName} ({ErrorCount} failed devices). Failed devices (up to 10): {FailedDeviceDisplayNames}",
				_configuration.DatabaseName,
				dataSourceName,
				failedDeviceDisplayNames.Count,
				failedDeviceDisplayNames.Count == 1
					? failedDeviceDisplayNames[0]
					: string.Join(", ", failedDeviceDisplayNames.Take(10))
			);
		}
	}

	private async Task ProcessDeviceAsync(
		Stopwatch deviceStopwatch,
		Dictionary<int, long> totalDurationMsByDeviceLogicMonitorId,
		int dataSourceLogicMonitorId,
		List<string> failedDeviceDisplayNames,
		int deviceIndex,
		int deviceCount,
		ResourceStoreItem databaseDeviceNotTracked,
		CacheStats deviceCacheStats,
		CancellationToken cancellationToken)
	{
		deviceStopwatch.Restart();

		// Use a fresh context for each device to avoid tracking too many objects unnecessarily
		using (var context = _datamartClient.GetContext())
		{
			// Get the list of DeviceDataSourceInstanceDataPoints
			var databaseDeviceDataSourceInstanceDataPoints =
				await context
					.DeviceDataSourceInstanceDataPoints
					.Include(ddsidp => ddsidp.DeviceDataSourceInstance!.DeviceDataSource!.DataSource)
					.Include(ddsidp => ddsidp.DeviceDataSourceInstance!.DeviceDataSource!.Device)
					.Include(ddsidp => ddsidp.DataSourceDataPoint)
					.Where(ddsi =>
						ddsi.DeviceDataSourceInstance!.DeviceDataSource!.DeviceId == databaseDeviceNotTracked.Id
						&& ddsi.DeviceDataSourceInstance!.LastWentMissing == null
						&& ddsi.DeviceDataSourceInstance!.DeviceDataSource!.DataSource!.LogicMonitorId == dataSourceLogicMonitorId
					)
					// To make debugging a little more deterministic, order by the Device and then its instances
					.OrderBy(ddsi => ddsi.DeviceDataSourceInstance!.DeviceDataSourceId)
					.ThenBy(ddsi => ddsi.LogicMonitorId)
					.ToListAsync(cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			var databaseDeviceDataSourceInstanceDataPointsCount = databaseDeviceDataSourceInstanceDataPoints.Count;

			// Continue if there aren't any
			if (databaseDeviceDataSourceInstanceDataPointsCount == 0)
			{
				Logger.LogInformation(
					"No Device DataSource Instance DataPoints found in the database for Device {DeviceId}. Continuing.",
					databaseDeviceNotTracked.Id.ToString());

				return;
			}
			// We have the database deviceDataSourceInstances for the configured DataSources

			try
			{
				await GetAndWriteAggregationsAsync(
					_datamartClient,
					context,
					_configuration,
					Logger,
					databaseDeviceNotTracked,
					databaseDeviceDataSourceInstanceDataPoints,
					deviceCacheStats,
					cancellationToken)
				.ConfigureAwait(false);

				Logger.LogDebug(
					"Writing aggregations for {DatabaseName}: {DeviceName} ({DeviceIndex}/{DeviceCount}) complete.",
					_configuration.DatabaseName,
					databaseDeviceNotTracked.DisplayName,
					deviceIndex,
					deviceCount
					);
			}
			catch (Exception ex)
			{
				// This can happen if the device has been deleted from LogicMonitor
				Logger.LogInformation(
					ex,
					"Writing aggregations for {DatabaseName}: {DeviceName} ({DeviceIndex}/{DeviceCount}) failed: '{Message}' ||| {StackTrace}",
					_configuration.DatabaseName,
					databaseDeviceNotTracked.DisplayName,
					deviceIndex,
					deviceCount,
					ex.Message,
					ex.StackTrace
				);
				failedDeviceDisplayNames.Add(databaseDeviceNotTracked.DisplayName);
			}
		}

		// Update the total duration for this device across all DataSources
		if (totalDurationMsByDeviceLogicMonitorId.ContainsKey(databaseDeviceNotTracked.LogicMonitorId))
		{
			totalDurationMsByDeviceLogicMonitorId[databaseDeviceNotTracked.LogicMonitorId] += deviceStopwatch.ElapsedMilliseconds;
		}
		else
		{
			totalDurationMsByDeviceLogicMonitorId[databaseDeviceNotTracked.LogicMonitorId] = deviceStopwatch.ElapsedMilliseconds;
		}
	}

	/// <summary>
	/// Update all the Device LastTimeSeriesDataSyncDurationMs values from the Dictionary
	/// </summary>
	private async Task UpdateDeviceSyncDuration(Dictionary<int, long> totalDurationMsByDeviceLogicMonitorId, CancellationToken cancellationToken)
	{
		Logger.LogInformation(
				"Updating total Device sync durations in the database {DatabaseName}",
				_configuration.DatabaseName
			);

		// Get all the devices tracked on the context
		using var context = _datamartClient.GetContext();
		var allDevicesByLogicMonitorId = await context
			.Devices
			.ToDictionaryAsync(d => d.LogicMonitorId, cancellationToken)
			.ConfigureAwait(false);

		// Update the Device in the context to set its LastTimeSeriesDataSyncDurationMs to the overall time spent on this device for all DataSources.
		foreach (var kvp in totalDurationMsByDeviceLogicMonitorId)
		{
			allDevicesByLogicMonitorId[kvp.Key].LastTimeSeriesDataSyncDurationMs = kvp.Value;
		}

		// All Devices have been updated, save changes
		await context
			.SaveChangesAsync(cancellationToken)
			.ConfigureAwait(false);

		Logger.LogInformation(
			"Updating total Device sync durations in the database {DatabaseName} - Complete",
			_configuration.DatabaseName
			);
	}

	public static double? CalculatePercentile(double[] values, int n)
	{
		// return null if the list is empty
		if (values.Length == 0)
		{
			return null;
		}

		// calculate the index of the value at the nth percentile
		var index = n / 100.0 * (values.Length - 1);

		// check if the index is an integer
		if (Math.Abs(index % 1) < double.Epsilon)
		{
			// if the index is an integer, return the corresponding value
			return values[(int)index];
		}
		else
		{
			// if the index is not an integer, interpolate between the two closest values
			var floorIndex = (int)Math.Floor(index);
			var ceilIndex = (int)Math.Ceiling(index);

			var floorValue = values[floorIndex];
			var ceilValue = values[ceilIndex];

			return floorValue + ((index - floorIndex) * (ceilValue - floorValue));
		}
	}

	private async Task GetAndWriteAggregationsAsync(
		DatamartClient datamartClient,
		Context context,
		Configuration configuration,
		ILogger logger,
		ResourceStoreItem deviceNotTracked,
		List<ResourceDataSourceInstanceDataPointStoreItem> databaseDeviceDataSourceInstanceDataPoints,
		CacheStats cacheStats,
		CancellationToken cancellationToken)
	{
		// To ignore a period of uncertainty whether the Collector has been
		// able to publish its measurement data to the LogicMonitor API,
		// we consider "now" to be X hours ago.
		// This is "B" in the diagram below.
		var utcNow = _timeProviderService.UtcOffsetNow;

		var aggregationsToWrite = new List<TimeSeriesDataAggregationStoreItem>();

		var dataSourceDataPointStoreItemsNotTracked = await context
			.DataSourceDataPoints
			.Include(dsdp => dsdp.DataSource)
			.AsNoTracking()
			.ToListAsync(cancellationToken)
			.ConfigureAwait(false);

		await ResetForResyncAsync(
			context,
			logger,
			databaseDeviceDataSourceInstanceDataPoints,
			dataSourceDataPointStoreItemsNotTracked,
			cancellationToken)
			.ConfigureAwait(false);

		// Disable caching
		var oldCacheState = datamartClient.UseCache;
		datamartClient.UseCache = false;

		foreach (var databaseDeviceDataSourceInstanceDataPointGroup in
			databaseDeviceDataSourceInstanceDataPoints
			.GroupBy(ddsidp => ddsidp.DeviceDataSourceInstance!.LogicMonitorId))
		{
			try
			{
				var graphDataCache = new Dictionary<string, GraphData>();

				// MS-21395: Cache for Device and DeviceGroup SDTs to reduce API calls
				// Key format: "Device_{deviceId}" or "DeviceGroup_{groupId}"
				// Typical size: 1 device + 1-5 device groups = 2-6 entries
				var sdtCache = new Dictionary<string, List<ScheduledDownTimeHistory>>(capacity: 8);

				foreach (var databaseDeviceDataSourceInstanceDataPoint in databaseDeviceDataSourceInstanceDataPointGroup)
				{
					try
					{
						var lastAggregationHourWrittenUtc =
							(databaseDeviceDataSourceInstanceDataPoint.DataCompleteTo is null
								? configuration.StartDateTimeUtc
								: databaseDeviceDataSourceInstanceDataPoint.DataCompleteTo.Value)
							.ToUniversalTime();

						// Ensure that this is on a month boundary
						lastAggregationHourWrittenUtc = new DateTimeOffset(
							lastAggregationHourWrittenUtc.Year,
							lastAggregationHourWrittenUtc.Month,
							1, 0, 0, 0,
							TimeSpan.Zero);

						var startDateTimeUtc = lastAggregationHourWrittenUtc;
						var endDateTimeUtc = lastAggregationHourWrittenUtc.AddMonths(1);
						var endDateTimePlusOffset = endDateTimeUtc.AddMinutes(configuration.MinutesOffset);

						if (endDateTimePlusOffset >= utcNow)
						{
							Logger.LogInformation(
								"Skipped writing aggregations because the end date time + minutes offset ({EndDateTimePlusOffset}) (from configuration) was greater than UTC now ({UtcNow}). " +
								"Start date UTC: {StartDateUtc}. " +
								"End date UTC: {EndDateUtc}. " +
								"Minutes Offset: {MinutesOffset}. " +
								"End date UTC with offset: {EndDateUtcWithOffset}. " +
								"Database: {DatabaseName}. " +
								"DeviceDataSourceInstanceDataPointId: {DeviceDataSourceInstanceDataPointId}. " +
								"DataSourceDataPointId: {DataSourceDataPointId}. " +
								"DeviceDataSourceInstanceId: {DeviceDataSourceInstanceId}.",
								endDateTimePlusOffset,
								utcNow,
								startDateTimeUtc,
								endDateTimeUtc,
								configuration.MinutesOffset,
								endDateTimeUtc.AddMinutes(configuration.MinutesOffset),
								configuration.DatabaseName,
								databaseDeviceDataSourceInstanceDataPoint?.Id,
								databaseDeviceDataSourceInstanceDataPoint?.DataSourceDataPointId,
								databaseDeviceDataSourceInstanceDataPoint?.DeviceDataSourceInstanceId);

							continue;
						}

						var dataSourceName = databaseDeviceDataSourceInstanceDataPoint
							.DeviceDataSourceInstance!
							.DeviceDataSource!
							.DataSource!
							.Name;

						var dataPointName = databaseDeviceDataSourceInstanceDataPoint.DataSourceDataPoint!.Name;

						// Get the configuration for this DataSourceName
						var dataSourceConfigurationItem = configuration
							.DataSources
							.SingleOrDefault(dsci => dsci.Name == dataSourceName)
							?? throw new InvalidOperationException($"Could not find configuration for DataSource {dataSourceName}.");

						var dataSourceDataPointStoreItemNotTracked = dataSourceDataPointStoreItemsNotTracked
							.SingleOrDefault(dp =>
								dp.Name == dataPointName
								&& dp.DataSource!.Name == dataSourceConfigurationItem.Name
							)
							?? throw new InvalidOperationException($"Could not find DataPoint {dataPointName} for DataSource {dataSourceName}.");

						// Build up the aggregations to write
						while (endDateTimeUtc.AddMinutes(configuration.MinutesOffset) < utcNow)
						{
							// RM-16049 Add an offset from the start and end times
							var startDateTimeUtcWithOffset = startDateTimeUtc.AddMinutes(configuration.MinutesOffset);
							var endDateTimeUtcWithOffset = endDateTimeUtc.AddMinutes(configuration.MinutesOffset);

							var deviceDataSourceInstanceId = databaseDeviceDataSourceInstanceDataPoint.DeviceDataSourceInstance!.LogicMonitorId;
							var cacheKey = deviceDataSourceInstanceId + "_" + startDateTimeUtcWithOffset.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) + "_" + endDateTimeUtcWithOffset.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
							if (!graphDataCache.TryGetValue(cacheKey, out var graphData))
							{
								graphData = graphDataCache[cacheKey] = await GetGraphDataWithAutoChunkingAsync(
									datamartClient,
									deviceDataSourceInstanceId,
									startDateTimeUtcWithOffset,
									endDateTimeUtcWithOffset,
									configuration.EnableAutoChunking,
									configuration.AutoChunkSizeDays,
									logger,
									cancellationToken);

								cacheStats.AddMiss();
							}
							else
							{
								logger.LogDebug(
									"Using cached data for DeviceDataSourceInstance {DeviceDataSourceInstanceId} ({Start:yyyy-MM-dd HH:mm:ss} .. {End:yyyy-MM-dd HH:mm:ss})...",
									deviceDataSourceInstanceId,
									startDateTimeUtcWithOffset,
									endDateTimeUtcWithOffset);

								cacheStats.AddHit();
							}

							var bulkWriteModel =
								await GetTimeSeriesDataAggregationStoreItem(
									datamartClient,
									deviceNotTracked,
									databaseDeviceDataSourceInstanceDataPoint,
									dataPointName,
									dataSourceDataPointStoreItemNotTracked,
									startDateTimeUtc,
									endDateTimeUtc,
									graphData,
									configuration.ExcludeSdtPeriods,
									sdtCache,
									Logger,
									cancellationToken)
								.ConfigureAwait(false);

							if (bulkWriteModel is null)
							{
								continue;
							}

							aggregationsToWrite.Add(bulkWriteModel);

							databaseDeviceDataSourceInstanceDataPoint.DataCompleteTo = endDateTimeUtc;
							startDateTimeUtc = startDateTimeUtc.AddMonths(1);
							endDateTimeUtc = endDateTimeUtc.AddMonths(1);
						}

						// Write out the aggregations

						await context
							.BulkInsertAsync(
								aggregationsToWrite,
								_datamartClient.DatabaseType,
								logger,
								cancellationToken
							).ConfigureAwait(false);

						await context
							.SaveChangesAsync(cancellationToken)
							.ConfigureAwait(false);

						aggregationsToWrite.Clear();
					}
					catch (Exception ex)
					{
						logger.LogError(ex, "Error syncing data for instance datapoint with id {DeviceDataSourceInstanceDataPointId}: {Message}.", databaseDeviceDataSourceInstanceDataPoint.Id, ex.Message);
					}
				}
			}
			catch (Exception exception)
			{
				logger.LogError(
					exception,
					"An exception occurred syncing data for a database Device Data Source Instance. " +
					"Database GUID: {DatabaseGuid}. " +
					"Device DataSource Instance Name: {DeviceDataSourceInstanceName}. " +
					"DataSource DataPoint Name: {DataSourceDataPointName}. " +
					"Device DataSourceInstance LogicMonitor ID: {DataSourceInstanceLogicMonitorId}. " +
					"The exception was: {Message}",
					databaseDeviceDataSourceInstanceDataPointGroup.FirstOrDefault()?.Id.ToString() ?? string.Empty,
					databaseDeviceDataSourceInstanceDataPointGroup.FirstOrDefault()?.DeviceDataSourceInstance?.Name ?? string.Empty,
					databaseDeviceDataSourceInstanceDataPointGroup.FirstOrDefault()?.DataSourceDataPoint?.Name ?? string.Empty,
					databaseDeviceDataSourceInstanceDataPointGroup.FirstOrDefault()?.DeviceDataSourceInstance?.LogicMonitorId.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
					exception.Message);

				// Go to the next group
			}
		}

	// Re-enable caching
		datamartClient.UseCache = oldCacheState;
	}

	/// <summary>
	/// Detects if the graph data response has lower-than-expected resolution.
	/// This can occur due to:
	/// - LogicMonitor's adaptive aggregation for large date ranges (expected for >42 days)
	/// - Server-side throttling due to load (unexpected, can affect any request)
	/// 
	/// Either way, the solution is the same: chunk the requests into smaller periods.
	/// 
	/// Detection strategy:
	/// - Primary indicator: Step size between data points (most reliable)
	/// - Secondary indicator: Points per day (only used when step size is borderline)
	/// 
	/// Important: Sparse data (device offline) is NOT throttling. If step size is hourly (3600s),
	/// we accept the data even if there are few points - this is legitimate missing data.
	/// </summary>
	internal static bool IsThrottled(
		GraphData graphData,
		double daysInPeriod,
		out long actualStepSeconds,
		out double actualPointsPerDay)
	{
		actualStepSeconds = 0;
		actualPointsPerDay = 0;

		var timestampCount = graphData.TimeStamps.Count;
		if (timestampCount < 2)
		{
			// Not enough data to determine throttling - could be device offline
			// This is NOT throttling, just no data
			return false;
		}

		// Calculate actual step size (primary throttling indicator)
		var firstTimestamp = graphData.TimeStamps[0];
		var secondTimestamp = graphData.TimeStamps[1];
		var stepMs = secondTimestamp - firstTimestamp;
		actualStepSeconds = stepMs / 1000;

		// Calculate actual points per day (informational)
		actualPointsPerDay = timestampCount / daysInPeriod;

		// Primary check: Step size is the reliable indicator of throttling/aggregation
		// If step size is hourly or better, the data is NOT throttled (may just be sparse)
		if (actualStepSeconds <= MaxAcceptableStepSeconds)
		{
			// Step size is acceptable (hourly or better)
			// Even if points-per-day is low, this is legitimate sparse data, not throttling
			return false;
		}

		// Step size is too large - this is definitely throttled/aggregated data
		// The points-per-day check is now just additional context for logging
		return true;
	}

	/// <summary>
	/// Adaptive chunk sizes to try when throttling is detected.
	/// These are ordered from largest to smallest, with 31 days being optimal for hourly resolution
	/// and covering all calendar months (28-31 days).
	/// - 31 days: Gives hourly (24 pts/day) - ideal, covers all months
	/// - 14 days: Gives 21-min resolution (69 pts/day) - acceptable fallback
	/// - 7 days: Gives 11-min resolution (131 pts/day) - last resort, more granular than needed
	/// We don't go below 6 days as 1-5 days gives weird behaviour (only start/end points).
	/// </summary>
	private static readonly int[] _adaptiveChunkSizes = [31, 14, 7];

	/// <summary>
	/// Delay between retry attempts when throttling is detected (milliseconds).
	/// This gives the server time to recover from load.
	/// </summary>
	private const int ThrottlingRetryDelayMs = 500;

	#region Auto-Chunking (Opt-in Feature)

	// ============================================================================
	// AUTO-CHUNKING FEATURE
	// ============================================================================
	// This feature is OPT-IN via Configuration.EnableAutoChunking (default: false).
	// When disabled (default), these methods still work but return data unchanged.
	// 
	// Purpose: Work around LogicMonitor API throttling/adaptive aggregation that
	// can reduce data resolution from hourly to multi-hour intervals.
	// 
	// Behaviour when EnableAutoChunking = false:
	//   - GetGraphDataWithAutoChunkingAsync() fetches data normally
	//   - If throttling detected, logs a warning but returns data as-is
	//   - NO chunking, NO retries, NO behaviour change from previous versions
	// 
	// Behaviour when EnableAutoChunking = true:
	//   - If throttling detected, splits request into smaller chunks
	//   - Merges results to restore hourly resolution
	//   - Uses adaptive fallback: 31 days -> 14 days -> 7 days
	// ============================================================================

	/// <summary>
	/// Fetches graph data with automatic chunking if throttling is detected.
	/// 
	/// This is the main entry point for the auto-chunking feature.
	/// When enableAutoChunking is FALSE (default), this method:
	/// - Fetches data normally via GetGraphDataAsync
	/// - Logs a warning if throttling is detected
	/// - Returns the data unchanged (NO regression from previous behaviour)
	/// 
	/// When enableAutoChunking is TRUE:
	/// - Detects throttling and retries with smaller chunks
	/// - Merges chunk results to restore hourly resolution
	/// </summary>
	internal static async Task<GraphData> GetGraphDataWithAutoChunkingAsync(
		DatamartClient datamartClient,
		int resourceDataSourceInstanceId,
		DateTimeOffset startDateTimeOffset,
		DateTimeOffset endDateTimeOffset,
		bool enableAutoChunking,
		int chunkSizeDays,
		ILogger logger,
		CancellationToken cancellationToken)
	{
		var daysInPeriod = (endDateTimeOffset - startDateTimeOffset).TotalDays;

		// First attempt: try the full period
		var graphData = await GetGraphDataAsync(
			datamartClient,
			resourceDataSourceInstanceId,
			startDateTimeOffset,
			endDateTimeOffset,
			logger,
			cancellationToken)
			.ConfigureAwait(false);

		// Check for throttling
		if (!IsThrottled(graphData, daysInPeriod, out var actualStepSeconds, out var actualPointsPerDay))
		{
			// Not throttled, return the data
			logger.LogDebug(
				"Graph data for DeviceDataSourceInstance {DeviceDataSourceInstanceId} received with {PointsPerDay:F1} points/day, step {StepSeconds}s - OK",
				resourceDataSourceInstanceId,
				actualPointsPerDay,
				actualStepSeconds);

			return graphData;
		}

		// Aggregation/throttling detected
		logger.LogWarning(
			"LogicMonitor API returned aggregated data for DeviceDataSourceInstance {DeviceDataSourceInstanceId}. " +
			"Expected ~{ExpectedPointsPerDay} points/day with {ExpectedStep}s step, " +
			"but received {ActualPointsPerDay:F1} points/day with {ActualStep}s step. " +
			"Date range: {Start:yyyy-MM-dd} to {End:yyyy-MM-dd} ({Days:F0} days). " +
			"This is expected for >42 days, or may indicate server load throttling.",
			resourceDataSourceInstanceId,
			ExpectedPointsPerDayHourly,
			ExpectedHourlyStepSeconds,
			actualPointsPerDay,
			actualStepSeconds,
			startDateTimeOffset,
			endDateTimeOffset,
			daysInPeriod);

		if (!enableAutoChunking)
		{
			logger.LogInformation(
				"Auto-chunking is disabled. Using throttled data for DeviceDataSourceInstance {DeviceDataSourceInstanceId}.",
				resourceDataSourceInstanceId);

			return graphData;
		}

		// Auto-chunking enabled - try adaptive chunk sizes
		logger.LogInformation(
			"Auto-chunking enabled. Attempting adaptive chunking for DeviceDataSourceInstance {DeviceDataSourceInstanceId}...",
			resourceDataSourceInstanceId);

		return await GetGraphDataAdaptiveChunkedAsync(
			datamartClient,
			resourceDataSourceInstanceId,
			startDateTimeOffset,
			endDateTimeOffset,
			chunkSizeDays,
			logger,
			cancellationToken)
			.ConfigureAwait(false);
	}

	/// <summary>
	/// Fetches graph data using adaptive chunking with progressive fallback.
	/// Tries the configured chunk size first, then falls back to smaller chunks if still throttled.
	/// Tracks granularity consistency across chunks and logs warnings for mixed resolutions.
	/// </summary>
	internal static async Task<GraphData> GetGraphDataAdaptiveChunkedAsync(
		DatamartClient datamartClient,
		int resourceDataSourceInstanceId,
		DateTimeOffset startDateTimeOffset,
		DateTimeOffset endDateTimeOffset,
		int preferredChunkSizeDays,
		ILogger logger,
		CancellationToken cancellationToken)
	{
		// Build list of chunk sizes to try, starting with preferred
		var chunkSizesToTry = new List<int> { preferredChunkSizeDays };
		foreach (var size in _adaptiveChunkSizes)
		{
			if (size < preferredChunkSizeDays && !chunkSizesToTry.Contains(size))
			{
				chunkSizesToTry.Add(size);
			}
		}

		var allTimestamps = new List<long>();
		var allLineData = new Dictionary<string, List<double?>>();
		var chunkGranularities = new List<(DateTimeOffset Start, DateTimeOffset End, long StepSeconds, double PointsPerDay)>();

		var currentStart = startDateTimeOffset;
		var chunkCount = 0;
		var currentChunkSizeIndex = 0;
		var currentChunkSize = chunkSizesToTry[0];

		while (currentStart < endDateTimeOffset)
		{
			var currentEnd = currentStart.AddDays(currentChunkSize);
			if (currentEnd > endDateTimeOffset)
			{
				currentEnd = endDateTimeOffset;
			}

			var chunkDays = (currentEnd - currentStart).TotalDays;

			// Skip very small chunks (< 1 day) as they give weird results
			if (chunkDays < 1)
			{
				currentStart = currentEnd;
				continue;
			}

			chunkCount++;
			logger.LogDebug(
				"Fetching chunk {ChunkNumber} ({ChunkSize} days) for DeviceDataSourceInstance {DeviceDataSourceInstanceId} ({Start:yyyy-MM-dd} .. {End:yyyy-MM-dd})...",
				chunkCount,
				currentChunkSize,
				resourceDataSourceInstanceId,
				currentStart,
				currentEnd);

			// Add small delay between chunks to reduce server load
			if (chunkCount > 1)
			{
				await Task.Delay(ThrottlingRetryDelayMs, cancellationToken).ConfigureAwait(false);
			}

			var chunkData = await GetGraphDataAsync(
				datamartClient,
				resourceDataSourceInstanceId,
				currentStart,
				currentEnd,
				logger,
				cancellationToken)
				.ConfigureAwait(false);

			// Check if this chunk is throttled
			if (IsThrottled(chunkData, chunkDays, out var chunkStepSeconds, out var chunkPointsPerDay))
			{
				// Chunk is still throttled - try smaller chunk size if available
				if (currentChunkSizeIndex < chunkSizesToTry.Count - 1)
				{
					currentChunkSizeIndex++;
					currentChunkSize = chunkSizesToTry[currentChunkSizeIndex];

					logger.LogWarning(
						"Chunk {ChunkNumber} still throttled ({PointsPerDay:F1} pts/day, {StepSeconds}s step). " +
						"Reducing chunk size to {NewChunkSize} days and retrying...",
						chunkCount,
						chunkPointsPerDay,
						chunkStepSeconds,
						currentChunkSize);

					// Don't advance currentStart - retry this period with smaller chunks
					chunkCount--; // Adjust count since we're retrying
					continue;
				}
				else
				{
					// Already at smallest chunk size - log warning and use what we got
					logger.LogWarning(
						"Chunk {ChunkNumber} throttled even at {ChunkSize}-day size ({PointsPerDay:F1} pts/day). " +
						"Using available data. Data quality may be reduced.",
						chunkCount,
						currentChunkSize,
						chunkPointsPerDay);
				}
			}

			// Track granularity for consistency checking
			chunkGranularities.Add((currentStart, currentEnd, chunkStepSeconds, chunkPointsPerDay));

			// Merge timestamps
			allTimestamps.AddRange(chunkData.TimeStamps);

			// Merge line data
			foreach (var line in chunkData.Lines)
			{
				if (!allLineData.TryGetValue(line.Legend, out var lineValues))
				{
					lineValues = [];
					allLineData[line.Legend] = lineValues;
				}

				lineValues.AddRange(line.Data);
			}

			currentStart = currentEnd;
		}

		// Check for granularity consistency
		LogGranularityConsistency(chunkGranularities, resourceDataSourceInstanceId, logger);

		var totalDays = (endDateTimeOffset - startDateTimeOffset).TotalDays;

		// Merge all chunks into a single GraphData with sorted, deduplicated timestamps
		var mergedGraphData = MergeGraphDataChunks(
			allTimestamps,
			allLineData,
			logger,
			resourceDataSourceInstanceId);

		logger.LogInformation(
			"Adaptive chunked fetch complete for DeviceDataSourceInstance {DeviceDataSourceInstanceId}: " +
			"{ChunkCount} chunks, {TotalPoints} total points ({PointsPerDay:F1} points/day)",
			resourceDataSourceInstanceId,
			chunkCount,
			mergedGraphData.TimeStamps.Count,
			mergedGraphData.TimeStamps.Count / totalDays);

		return mergedGraphData;
	}

	/// <summary>
	/// Logs warnings if chunks have inconsistent granularity (mixed resolutions).
	/// </summary>
	private static void LogGranularityConsistency(
		List<(DateTimeOffset Start, DateTimeOffset End, long StepSeconds, double PointsPerDay)> chunkGranularities,
		int resourceDataSourceInstanceId,
		ILogger logger)
	{
		if (chunkGranularities.Count < 2)
		{
			return;
		}

		var stepSizes = chunkGranularities.Select(c => c.StepSeconds).Distinct().ToList();
		if (stepSizes.Count > 1)
		{
			var minStep = stepSizes.Min();
			var maxStep = stepSizes.Max();
			var variance = (double)maxStep / minStep;

			if (variance > 1.5) // More than 50% variance
			{
				logger.LogWarning(
					"Mixed granularity detected for DeviceDataSourceInstance {DeviceDataSourceInstanceId}. " +
					"Step sizes range from {MinStep}s to {MaxStep}s ({Variance:F1}x variance). " +
					"Data quality may be inconsistent across the period. Chunk details: {ChunkDetails}",
					resourceDataSourceInstanceId,
					minStep,
					maxStep,
					variance,
					string.Join(", ", chunkGranularities.Select(c => $"{c.Start:MM-dd}:{c.StepSeconds}s")));
			}
			else
			{
				logger.LogDebug(
					"Minor granularity variation for DeviceDataSourceInstance {DeviceDataSourceInstanceId}: " +
					"{MinStep}s to {MaxStep}s (within acceptable {Variance:F1}x variance)",
					resourceDataSourceInstanceId,
					minStep,
					maxStep,
					variance);
			}
		}
	}

	/// <summary>
	/// Fetches graph data by splitting the date range into smaller chunks and merging the results.
	/// This ensures hourly resolution even when the API would otherwise apply adaptive aggregation.
	/// </summary>
	internal static async Task<GraphData> GetGraphDataChunkedAsync(
		DatamartClient datamartClient,
		int resourceDataSourceInstanceId,
		DateTimeOffset startDateTimeOffset,
		DateTimeOffset endDateTimeOffset,
		int chunkSizeDays,
		ILogger logger,
		CancellationToken cancellationToken)
	{
		var allTimestamps = new List<long>();
		var allLineData = new Dictionary<string, List<double?>>();

		var currentStart = startDateTimeOffset;
		var chunkCount = 0;

		while (currentStart < endDateTimeOffset)
		{
			var currentEnd = currentStart.AddDays(chunkSizeDays);
			if (currentEnd > endDateTimeOffset)
			{
				currentEnd = endDateTimeOffset;
			}

			chunkCount++;
			logger.LogDebug(
				"Fetching chunk {ChunkNumber} for DeviceDataSourceInstance {DeviceDataSourceInstanceId} ({Start:yyyy-MM-dd} .. {End:yyyy-MM-dd})...",
				chunkCount,
				resourceDataSourceInstanceId,
				currentStart,
				currentEnd);

			var chunkData = await GetGraphDataAsync(
				datamartClient,
				resourceDataSourceInstanceId,
				currentStart,
				currentEnd,
				logger,
				cancellationToken)
				.ConfigureAwait(false);

			// Merge timestamps
			allTimestamps.AddRange(chunkData.TimeStamps);

			// Merge line data
			foreach (var line in chunkData.Lines)
			{
				if (!allLineData.TryGetValue(line.Legend, out var lineValues))
				{
					lineValues = [];
					allLineData[line.Legend] = lineValues;
				}

				lineValues.AddRange(line.Data);
			}

			currentStart = currentEnd;
		}

		logger.LogInformation(
			"Chunked fetch complete for DeviceDataSourceInstance {DeviceDataSourceInstanceId}: {ChunkCount} chunks, {TotalPoints} total points ({PointsPerDay:F1} points/day)",
			resourceDataSourceInstanceId,
			chunkCount,
			allTimestamps.Count,
			allTimestamps.Count / (endDateTimeOffset - startDateTimeOffset).TotalDays);

		// Build merged GraphData by creating Line objects
		var mergedLines = new List<Line>();
		foreach (var kvp in allLineData)
		{
			var line = new Line
			{
				Legend = kvp.Key,
				Data = [.. kvp.Value]
			};
			mergedLines.Add(line);
		}

		var mergedGraphData = new GraphData
		{
			TimeStamps = [.. allTimestamps],
			Lines = mergedLines
		};

		return mergedGraphData;
	}

	#endregion

	internal static async Task<GraphData> GetGraphDataAsync(
		DatamartClient datamartClient,
		int resourceDataSourceInstanceId,
		DateTimeOffset startDateTimeOffset,
		DateTimeOffset endDateTimeOffset,
		ILogger logger,
		CancellationToken cancellationToken
	)
	{
		logger.LogDebug(
			"Getting graph data for DeviceDataSourceInstance {DeviceDataSourceInstanceId} ({Start:yyyy-MM-dd HH:mm:ss} .. {End:yyyy-MM-dd HH:mm:ss})...",
			resourceDataSourceInstanceId,
			startDateTimeOffset,
			endDateTimeOffset);

		try
		{
			return await datamartClient
				.GetGraphDataAsync(
					new ResourceDataSourceInstanceGraphDataRequest
					{
						ResourceDataSourceInstanceId = resourceDataSourceInstanceId,
						StartDateTime = startDateTimeOffset.UtcDateTime,
						EndDateTime = endDateTimeOffset.UtcDateTime,
						TimePeriod = TimePeriod.Zoom,
						DataSourceGraphId = -1,
					},
					cancellationToken)
				.ConfigureAwait(false);
		}
		catch (Exception exception)
		{
			logger.LogError(
				exception,
				"Error getting graph data for DeviceDataSourceInstance {DeviceDataSourceInstanceId} ({Start:yyyy-MM-dd HH:mm:ss} .. {End:yyyy-MM-dd HH:mm:ss})...",
				resourceDataSourceInstanceId,
				startDateTimeOffset,
				endDateTimeOffset);

			throw;
		}
	}

	/// <summary>
	/// Creates a TimeSeriesDataAggregationStoreItem from graph data.
	/// MS-22557: When excludeSdtPeriods is true, retrieves SDT data and populates:
	/// - Main aggregation columns use ALL data points
	/// - ExcludingSdt columns use data points excluding SDT periods
	/// - SDT count columns (NormalOrSdtCount, WarningSdtCount, etc.)
	/// When excludeSdtPeriods is false, SDT API calls are skipped for performance.
	/// </summary>
	internal static async Task<TimeSeriesDataAggregationStoreItem?> GetTimeSeriesDataAggregationStoreItem(
		DatamartClient datamartClient,
		ResourceStoreItem deviceNotTracked,
		ResourceDataSourceInstanceDataPointStoreItem databaseDeviceDataSourceInstanceDataPoint,
		string dataPointName,
		DataSourceDataPointStoreItem dataPointStoreItemNotTracked,
		DateTimeOffset startDateTimeUtc,
		DateTimeOffset endDateTimeUtc,
		GraphData graphData,
		bool excludeStdPeriods,
		Dictionary<string, List<ScheduledDownTimeHistory>> sdtCache,
		ILogger logger,
		CancellationToken cancellationToken)
	{
		try
		{
			// Remove all DataPoint values before the device was added to LogicMonitor
			foreach (var graphDataLine in graphData.Lines)
			{
				graphDataLine.Data =
					[.. graphDataLine.Data
						.Where((_, index) =>
						{
							return graphData.TimeStamps[index] >= deviceNotTracked.CreatedOnSeconds * 1000;
						})
					];
			}

			graphData.TimeStamps = [.. graphData.TimeStamps.Where(ts => ts >= deviceNotTracked.CreatedOnSeconds * 1000)];

			// MS-21395: Create paired timestamp/value data to ensure synchronization
			List<(long timestamp, double? value)> pairedData;

			if (string.IsNullOrWhiteSpace(databaseDeviceDataSourceInstanceDataPoint.DataSourceDataPoint!.Calculation))
			{
				// No calculation - get data directly from the graph
				var line = graphData
					.Lines
					.SingleOrDefault(dp => dp.Legend == dataPointName);

				if (line is null || dataPointStoreItemNotTracked is null)
				{
					throw new FormatException($"Could not find DataPoint '{dataPointName}' for DataSource '{databaseDeviceDataSourceInstanceDataPoint.DataSourceDataPoint.DataSource.Name}'");
				}

				// Pair timestamps with values
				pairedData = [.. graphData.TimeStamps.Select((ts, index) => (ts, line.Data[index]))];
			}
			else
			{
				// Calculation exists - evaluate expression for each timestamp
				var expression = new ExtendedExpression(databaseDeviceDataSourceInstanceDataPoint.DataSourceDataPoint.Calculation);

				pairedData = [.. graphData.TimeStamps
					.Select((ts, index) =>
					{
						expression.Parameters.Clear();
						foreach (var line in graphData.Lines)
						{
							expression.Parameters.Add(line.Legend, line.Data[index]);
						}

						var calculatedValue = expression.Evaluate() as double?;

						// MS-22318 Prevent infinite and NaN values from being included
						if (calculatedValue.HasValue && (double.IsInfinity(calculatedValue.Value) || double.IsNaN(calculatedValue.Value)))
						{
							calculatedValue = null;
						}

						return (ts, calculatedValue);
					})];
			}

			// MS-22557: Only get SDT data when excludeSdtPeriods is true (for performance)
			// When false, skip SDT API calls entirely to reduce sync time
			List<(long StartTimestampMs, long EndTimestampMs)>? sdtPeriods = null;

			if (excludeStdPeriods)
			{
				logger.LogDebug(
					"Retrieving SDT periods for DeviceDataSourceInstanceDataPointId {DeviceDataSourceInstanceDataPointId} ({Start:yyyy-MM-dd HH:mm:ss} .. {End:yyyy-MM-dd HH:mm:ss})...",
					databaseDeviceDataSourceInstanceDataPoint.Id,
					startDateTimeUtc,
					endDateTimeUtc);

				sdtPeriods =
					await GetHistoricalSdtPeriodsAsync(
						datamartClient,
						deviceNotTracked,
						databaseDeviceDataSourceInstanceDataPoint.DeviceDataSourceInstance,
						startDateTimeUtc,
						endDateTimeUtc,
						sdtCache,
						logger,
						cancellationToken)
					.ConfigureAwait(false);

				if (sdtPeriods == null)
				{
					logger.LogWarning(
						"SDT retrieval failed for DeviceDataSourceInstanceDataPointId {DeviceDataSourceInstanceDataPointId}. " +
						"ExcludingSdt columns will be set to null.",
						databaseDeviceDataSourceInstanceDataPoint.Id);
				}
			}
			else
			{
				logger.LogDebug(
					"Skipping SDT retrieval for DeviceDataSourceInstanceDataPointId {DeviceDataSourceInstanceDataPointId} " +
					"because ExcludeSdtPeriods is false (performance optimization).",
					databaseDeviceDataSourceInstanceDataPoint.Id);
			}

			// MS-22557: Build timeSeriesDataPoints with SDT information (only when SDT data is available)
			var timeSeriesDataPoints = new List<TimeSeriesDataPoint>();

			foreach (var (timestamp, value) in pairedData)
			{
				// Check if timestamp falls within any SDT period (only if we have SDT data)
				var isInSdt = sdtPeriods?.Any(sdt =>
					timestamp >= sdt.StartTimestampMs &&
					timestamp <= sdt.EndTimestampMs) ?? false;

				timeSeriesDataPoints.Add(new TimeSeriesDataPoint
				{
					IsInSdt = isInSdt,
					Timestamp = timestamp,
					Value = value
				});
			}

			// MS-22557: All data points (for main aggregations - always use all data)
			var allValues = timeSeriesDataPoints.Select(dp => dp.Value).ToList();

			// Calculate and sort non-null values for percentile calculations (using all data)
			var sortedNonNullValues = allValues
				.Where(v => v.HasValue)
				.Select(v => v!.Value)
				.OrderBy(v => v)
				.ToArray();

			// MS-22557: Filtered data points excluding SDT periods (only when SDT data is available)
			List<double?>? excludingSdtValues = null;
			double[]? sortedNonNullValuesExcludingSdt = null;

			if (sdtPeriods != null)
			{
				var excludingSdtDataPoints = timeSeriesDataPoints.Where(dp => !dp.IsInSdt).ToList();
				excludingSdtValues = [.. excludingSdtDataPoints.Select(dp => dp.Value)];

				sortedNonNullValuesExcludingSdt =
				[.. excludingSdtValues
					.Where(v => v.HasValue)
					.Select(v => v!.Value)
					.OrderBy(v => v)
				];
			}

			var bulkWriteModel = new TimeSeriesDataAggregationStoreItem
			{
				Id = Guid.NewGuid(),
				DeviceDataSourceInstanceDataPointId = databaseDeviceDataSourceInstanceDataPoint.Id,
				PeriodStart = startDateTimeUtc.UtcDateTime,
				PeriodEnd = endDateTimeUtc.UtcDateTime,

				// MS-22557: Main aggregation columns use ALL data points
				DataCount = allValues.Count(d => d.HasValue),
				NoDataCount = allValues.Count(d => !d.HasValue),
				Sum = allValues.Sum(d => d ?? 0),
				SumSquared = allValues.Sum(d => d.HasValue ? d.Value * d.Value : 0),
				Max = allValues.Where(d => d != null).DefaultIfEmpty(null).Max(),
				Min = allValues.Where(d => d != null).DefaultIfEmpty(null).Min(),
				First = allValues.DefaultIfEmpty(null).First(),
				Last = allValues.DefaultIfEmpty(null).Last(),
				FirstWithData = allValues.Where(d => d != null).DefaultIfEmpty(null).First(),
				LastWithData = allValues.Where(d => d != null).DefaultIfEmpty(null).Last(),
				Centile05 = CalculatePercentile(sortedNonNullValues, 5),
				Centile10 = CalculatePercentile(sortedNonNullValues, 10),
				Centile25 = CalculatePercentile(sortedNonNullValues, 25),
				Centile50 = CalculatePercentile(sortedNonNullValues, 50),
				Centile75 = CalculatePercentile(sortedNonNullValues, 75),
				Centile90 = CalculatePercentile(sortedNonNullValues, 90),
				Centile95 = CalculatePercentile(sortedNonNullValues, 95),
				NormalCount = CountAtAlertLevel(
					allValues,
					dataPointStoreItemNotTracked.GlobalAlertExpression,
					CountAlertLevel.Normal
				),
				WarningCount = CountAtAlertLevel(
					allValues,
					dataPointStoreItemNotTracked.GlobalAlertExpression,
					CountAlertLevel.Warning
				),
				ErrorCount = CountAtAlertLevel(
					allValues,
					dataPointStoreItemNotTracked.GlobalAlertExpression,
					CountAlertLevel.Error
				),
				CriticalCount = CountAtAlertLevel(
					allValues,
					dataPointStoreItemNotTracked.GlobalAlertExpression,
					CountAlertLevel.Critical
				),
				AvailabilityPercent2 = CalculatePercentageAvailabilityNew(
					allValues,
					dataPointStoreItemNotTracked.PercentageAvailabilityCalculation
				),

				// MS-22557: SDT count columns (only populated when ExcludeSdtPeriods = true and SDT data available)
				NormalOrSdtCount = sdtPeriods == null ? null : CountAtAlertLevelUseSdt(
					timeSeriesDataPoints,
					dataPointStoreItemNotTracked.GlobalAlertExpression,
					CountAlertLevel.Normal),
				WarningSdtCount = sdtPeriods == null ? null : CountAtAlertLevelUseSdt(
					timeSeriesDataPoints,
					dataPointStoreItemNotTracked.GlobalAlertExpression,
					CountAlertLevel.Warning),
				ErrorSdtCount = sdtPeriods == null ? null : CountAtAlertLevelUseSdt(
					timeSeriesDataPoints,
					dataPointStoreItemNotTracked.GlobalAlertExpression,
					CountAlertLevel.Error),
				CriticalSdtCount = sdtPeriods == null ? null : CountAtAlertLevelUseSdt(
					timeSeriesDataPoints,
					dataPointStoreItemNotTracked.GlobalAlertExpression,
					CountAlertLevel.Critical),

				// MS-22557: ExcludingSdt columns (only populated when ExcludeSdtPeriods = true and SDT data available)
				DataCountExcludingSdt = excludingSdtValues?.Count(d => d.HasValue),
				NoDataCountExcludingSdt = excludingSdtValues?.Count(d => !d.HasValue),
				SumExcludingSdt = excludingSdtValues?.Sum(d => d ?? 0),
				SumSquaredExcludingSdt = excludingSdtValues?.Sum(d => d.HasValue ? d.Value * d.Value : 0),
				MaxExcludingSdt = excludingSdtValues?.Where(d => d != null).DefaultIfEmpty(null).Max(),
				MinExcludingSdt = excludingSdtValues?.Where(d => d != null).DefaultIfEmpty(null).Min(),
				FirstExcludingSdt = excludingSdtValues?.DefaultIfEmpty(null).First(),
				LastExcludingSdt = excludingSdtValues?.DefaultIfEmpty(null).Last(),
				FirstWithDataExcludingSdt = excludingSdtValues?.Where(d => d != null).DefaultIfEmpty(null).First(),
				LastWithDataExcludingSdt = excludingSdtValues?.Where(d => d != null).DefaultIfEmpty(null).Last(),
				Centile05ExcludingSdt = sortedNonNullValuesExcludingSdt == null ? null : CalculatePercentile(sortedNonNullValuesExcludingSdt, 5),
				Centile10ExcludingSdt = sortedNonNullValuesExcludingSdt == null ? null : CalculatePercentile(sortedNonNullValuesExcludingSdt, 10),
				Centile25ExcludingSdt = sortedNonNullValuesExcludingSdt == null ? null : CalculatePercentile(sortedNonNullValuesExcludingSdt, 25),
				Centile50ExcludingSdt = sortedNonNullValuesExcludingSdt == null ? null : CalculatePercentile(sortedNonNullValuesExcludingSdt, 50),
				Centile75ExcludingSdt = sortedNonNullValuesExcludingSdt == null ? null : CalculatePercentile(sortedNonNullValuesExcludingSdt, 75),
				Centile90ExcludingSdt = sortedNonNullValuesExcludingSdt == null ? null : CalculatePercentile(sortedNonNullValuesExcludingSdt, 90),
				Centile95ExcludingSdt = sortedNonNullValuesExcludingSdt == null ? null : CalculatePercentile(sortedNonNullValuesExcludingSdt, 95),
				AvailabilityPercent2ExcludingSdt = excludingSdtValues == null ? null : CalculatePercentageAvailabilityNew(
					excludingSdtValues,
					dataPointStoreItemNotTracked.PercentageAvailabilityCalculation
				),
				AvailabilityPercentExcludingSdt = excludingSdtValues == null ? null : CalculatePercentageAvailability(
					excludingSdtValues,
					dataPointStoreItemNotTracked.PercentageAvailabilityCalculation
				),

				// IMPORTANT! This must be calculated last as this process can reverse the array.
				AvailabilityPercent = CalculatePercentageAvailability(
					allValues,
					dataPointStoreItemNotTracked.PercentageAvailabilityCalculation
				)
			};

			return bulkWriteModel;
		}
		catch (Exception exception)
		{
			logger.LogError(
				exception,
				"An error occurred getting time series data aggregations. " +
				"Data point name: {DataPointName}. " +
				"DataSourceDataPointStoreItem Id: {DataSourceDataPointStoreItemId}. " +
				"The error was due to: {Message}",
				dataPointStoreItemNotTracked.Id.ToString(),
				dataPointName,
				exception.Message);

			throw;
		}
	}

	private static async Task ResetForResyncAsync(
		Context context,
		ILogger logger,
		List<ResourceDataSourceInstanceDataPointStoreItem> databaseDeviceDataSourceInstanceDataPoints,
		List<DataSourceDataPointStoreItem> dataPointStoreItemsNotTracked,
		CancellationToken cancellationToken
	)
	{
		if (databaseDeviceDataSourceInstanceDataPoints.Count == 0)
		{
			return;
		}

		var firstDeviceDataSourceInstanceDataPointStoreItem = databaseDeviceDataSourceInstanceDataPoints[0];

		// Get the list of DataSourceDataPoints that we're re-syncing
		var resyncDataPointStoreItemsNotTracked = dataPointStoreItemsNotTracked
			.Where(dsdp => dsdp.ResyncTimeSeriesData)
			.ToList();

		if (resyncDataPointStoreItemsNotTracked.Count == 0)
		{
			return;
		}

		logger.LogInformation(
			"Re-syncing {ResyncDataPointStoreItemCount} DataPoints for Device: {Device} / DataSource: {DataSourceName}...",
			resyncDataPointStoreItemsNotTracked.Count,
			firstDeviceDataSourceInstanceDataPointStoreItem.DeviceDataSourceInstance?.DeviceDataSource?.Device?.DisplayName ?? "Unknown",
			firstDeviceDataSourceInstanceDataPointStoreItem.DataSourceDataPoint?.DataSource?.Name ?? "Unknown"
		);

		var databaseDeviceDataSourceInstanceDataPointsToResync = databaseDeviceDataSourceInstanceDataPoints
			.Where(ddsidp => resyncDataPointStoreItemsNotTracked.Any(dsdp => dsdp.Id == ddsidp.DataSourceDataPointId))
			.ToList();

		// Reset their Time cursor
		foreach (var databaseDeviceDataSourceInstanceDataPoint in databaseDeviceDataSourceInstanceDataPointsToResync)
		{
			databaseDeviceDataSourceInstanceDataPoint.DataCompleteTo = null;

			// Remove any related aggregations
			_ = await context
				.TimeSeriesDataAggregations
				.Where(tsda => tsda.DeviceDataSourceInstanceDataPointId == databaseDeviceDataSourceInstanceDataPoint.Id)
				.ExecuteDeleteAsync(cancellationToken)
				.ConfigureAwait(false);
		}

		// Save Changes
		await context
			.SaveChangesAsync(cancellationToken)
			.ConfigureAwait(false);
	}

	public static double? CalculatePercentageAvailability(
		List<double?> values,
		string percentageAvailabilityCalculation
	)
	{
		if (string.IsNullOrWhiteSpace(percentageAvailabilityCalculation))
		{
			return null;
		}

		if (percentageAvailabilityCalculation != "PercentUpTime")
		{
			return null;
		}

		if (values.Count == 0)
		{
			return null;
		}

		var reversedValues = values.ToArray();
		Array.Reverse(reversedValues);
		var previousDoubleValue = double.NaN;
		var upTimeCount = 0;
		var downTimeCount = 0;
		var ambiguousCount = 0;
		var isAmbiguous = true;
		foreach (var value in reversedValues)
		{
			if (value is double doubleValue)
			{
				previousDoubleValue = doubleValue;
				upTimeCount += ambiguousCount;
				ambiguousCount = 0;
				upTimeCount++;
				isAmbiguous = false;
			}
			else
			{
				if (
					double.IsNaN(previousDoubleValue)
					|| previousDoubleValue < DeviceDownTimeWindowSeconds
					//|| projectedValue < DeviceDownTimeWindowSeconds
					)
				{
					if (isAmbiguous)
					{
						ambiguousCount++;
					}
					else
					{
						downTimeCount++;
					}
				}
				else
				{
					upTimeCount++;
				}
			}
		}

		if (upTimeCount + downTimeCount == 0)
		{
			// If there aren't any values, return null.
			return null;
		}

		return 100d * upTimeCount / (upTimeCount + downTimeCount);
	}

	// MS-21394 DataMagic: PercentUpTime availability calculation should calculate downtime based on up-time after no data
	public static double? CalculatePercentageAvailabilityNew(
		List<double?> values,
		string percentageAvailabilityCalculation
	)
	{
		if (string.IsNullOrWhiteSpace(percentageAvailabilityCalculation))
		{
			return null;
		}

		if (percentageAvailabilityCalculation != "PercentUpTime")
		{
			return null;
		}

		if (values.Count == 0 || values.All(v => v is null))
		{
			return null;
		}

		var doubleValues = values.Select(v => v as double?).ToList();
		var gradient = CalculatePercentUptimeGradient(doubleValues);

		if (Math.Abs(gradient) < 1e-6)
		{
			return null;
		}

		var (totalDowntime, totalExpectedDataPoints) = CalculateDowntime(doubleValues, gradient);
		var totalTime = totalExpectedDataPoints;
		var uptime = totalTime - totalDowntime;

		if (totalTime == 0)
		{
			return 0d;
		}

		return 100d * uptime / totalTime;
	}

	public static double? CalculatePercentageAvailabilityOld(
		double?[] values,
		string percentageAvailabilityCalculation
	)
	{
		if (string.IsNullOrWhiteSpace(percentageAvailabilityCalculation))
		{
			return null;
		}

		if (percentageAvailabilityCalculation != "PercentUpTime")
		{
			return null;
		}

		// Reverse the array to process from oldest to newest
		Array.Reverse(values);

		var previousDoubleValue = double.NaN;
		var upTimeCount = 0;
		var downTimeCount = 0;
		foreach (var value in values)
		{
			if (value is double doubleValue)
			{
				previousDoubleValue = doubleValue;
				upTimeCount++;
			}
			else
			{
				if (double.IsNaN(previousDoubleValue) || previousDoubleValue < DeviceDownTimeWindowSeconds)
				{
					downTimeCount++;
				}
				else
				{
					upTimeCount++;
				}
			}
		}

		var totalCount = upTimeCount + downTimeCount;

		if (totalCount == 0)
		{
			// If there aren't any values, return 100%.
			return 100;
		}

		return 100d * upTimeCount / (upTimeCount + downTimeCount);
	}

	/// <summary>
	/// Counts the number of data points at a specific alert level, considering SDT periods.
	/// </summary>
	/// <param name="timeSeriesDataPoints">The time series data points including SDT information.</param>
	/// <param name="effectiveAlertExpression">The effective alert expression.</param>
	/// <param name="countAtAlertLevel">The alert level to count.</param>
	/// <returns>The count of data points at the specified alert level.</returns>
	/// <exception cref="ArgumentException">Thrown when the alert expression is invalid.</exception>
	private static int? CountAtAlertLevelUseSdt(
		List<TimeSeriesDataPoint> timeSeriesDataPoints,
		string effectiveAlertExpression,
		CountAlertLevel countAtAlertLevel)
	{
		// Handle empty or null alert expression
		if (string.IsNullOrEmpty(effectiveAlertExpression))
		{
			// For Normal: count all points with values OR in SDT
			// For other levels: return 0 (no thresholds defined)
			return countAtAlertLevel == CountAlertLevel.Normal
				? timeSeriesDataPoints.Count(dp => dp.Value.HasValue || dp.IsInSdt)
				: 0;
		}

		// Parse the alert expression - same format as CountAtAlertLevel
		// Format: "> 1 2 3" where operator, warning, error (optional), critical (optional)
		var parts = effectiveAlertExpression.Split(' ');
		if (parts.Length == 0)
		{
			return countAtAlertLevel == CountAlertLevel.Normal
				? timeSeriesDataPoints.Count(dp => dp.Value.HasValue || dp.IsInSdt)
				: 0;
		}

		var symbol = parts[0];

		var alertLevels = parts
			.Skip(1)
			.Where(x => double.TryParse(x, out var _))
			.Select(double.Parse)
			.ToArray();

		// Extract threshold levels
		var criticalLevel = alertLevels.Length == 3 ? alertLevels[2] : (double?)null;
		var errorLevel = alertLevels.Length >= 2 ? alertLevels[1] : (double?)null;
		var warningLevel = alertLevels.Length >= 1 ? alertLevels[0] : (double?)null;

		// Count based on alert level
		switch (countAtAlertLevel)
		{
			case CountAlertLevel.Critical:
				// Count points that are at Critical level AND in SDT
				if (criticalLevel == null)
				{
					return 0;
				}

				return symbol switch
				{
					">" => timeSeriesDataPoints.Count(dp => dp.Value.HasValue && dp.IsInSdt && dp.Value.Value > criticalLevel),
					">=" => timeSeriesDataPoints.Count(dp => dp.Value.HasValue && dp.IsInSdt && dp.Value.Value >= criticalLevel),
					"<" => timeSeriesDataPoints.Count(dp => dp.Value.HasValue && dp.IsInSdt && dp.Value.Value < criticalLevel),
					"<=" => timeSeriesDataPoints.Count(dp => dp.Value.HasValue && dp.IsInSdt && dp.Value.Value <= criticalLevel),
					"=" => timeSeriesDataPoints.Count(dp => dp.Value.HasValue && dp.IsInSdt && dp.Value.Value == criticalLevel),
					"!=" => timeSeriesDataPoints.Count(dp => dp.Value.HasValue && dp.IsInSdt && dp.Value.Value != criticalLevel),
					_ => null,
				};

			case CountAlertLevel.Error:
				// Count points that are at Error level (not Critical) AND in SDT
				if (errorLevel == null)
				{
					return 0;
				}

				return symbol switch
				{
					">" => timeSeriesDataPoints.Count(dp =>
						dp.Value.HasValue &&
						dp.IsInSdt &&
						(criticalLevel == null || dp.Value.Value <= criticalLevel) &&
						dp.Value.Value > errorLevel),
					">=" => timeSeriesDataPoints.Count(dp =>
						dp.Value.HasValue &&
						dp.IsInSdt &&
						(criticalLevel == null || dp.Value.Value < criticalLevel) &&
						dp.Value.Value >= errorLevel),
					"<" => timeSeriesDataPoints.Count(dp =>
						dp.Value.HasValue &&
						dp.IsInSdt &&
						(criticalLevel == null || dp.Value.Value >= criticalLevel) &&
						dp.Value.Value < errorLevel),
					"<=" => timeSeriesDataPoints.Count(dp =>
						dp.Value.HasValue &&
						dp.IsInSdt &&
						(criticalLevel == null || dp.Value.Value > criticalLevel) &&
						dp.Value.Value <= errorLevel),
					"=" => timeSeriesDataPoints.Count(dp =>
						dp.Value.HasValue &&
						dp.IsInSdt &&
						(criticalLevel == null || dp.Value.Value != criticalLevel) &&
						dp.Value.Value == errorLevel),
					"!=" => timeSeriesDataPoints.Count(dp =>
						dp.Value.HasValue &&
						dp.IsInSdt &&
						(criticalLevel == null || dp.Value.Value == criticalLevel) &&
						dp.Value.Value != errorLevel),
					_ => null,
				};
			case CountAlertLevel.Warning:
				// Count points that are at Warning level (not Error or Critical) AND in SDT
				if (warningLevel == null)
				{
					return 0;
				}

				return symbol switch
				{
					">" => timeSeriesDataPoints.Count(dp =>
						dp.Value.HasValue &&
						dp.IsInSdt &&
						(criticalLevel == null || dp.Value.Value <= criticalLevel) &&
						(errorLevel == null || dp.Value.Value <= errorLevel) &&
						dp.Value.Value > warningLevel),
					">=" => timeSeriesDataPoints.Count(dp =>
						dp.Value.HasValue &&
						dp.IsInSdt &&
						(criticalLevel == null || dp.Value.Value < criticalLevel) &&
						(errorLevel == null || dp.Value.Value < errorLevel) &&
						dp.Value.Value >= warningLevel),
					"<" => timeSeriesDataPoints.Count(dp =>
						dp.Value.HasValue &&
						dp.IsInSdt &&
						(criticalLevel == null || dp.Value.Value >= criticalLevel) &&
						(errorLevel == null || dp.Value.Value >= errorLevel) &&
						dp.Value.Value < warningLevel),
					"<=" => timeSeriesDataPoints.Count(dp =>
						dp.Value.HasValue &&
						dp.IsInSdt &&
						(criticalLevel == null || dp.Value.Value > criticalLevel) &&
						(errorLevel == null || dp.Value.Value > errorLevel) &&
						dp.Value.Value <= warningLevel),
					"=" => timeSeriesDataPoints.Count(dp =>
						dp.Value.HasValue &&
						dp.IsInSdt &&
						(criticalLevel == null || dp.Value.Value != criticalLevel) &&
						(errorLevel == null || dp.Value.Value != errorLevel) &&
						dp.Value.Value == warningLevel),
					"!=" => timeSeriesDataPoints.Count(dp =>
						dp.Value.HasValue &&
						dp.IsInSdt &&
						(criticalLevel == null || dp.Value.Value == criticalLevel) &&
						(errorLevel == null || dp.Value.Value == errorLevel) &&
						dp.Value.Value != warningLevel),
					_ => null,
				};

			case CountAlertLevel.Normal:
				// Special case: Count points that are Normal (not alerting) OR in SDT
				// This provides a "healthy or maintained" count
				if (alertLevels.Length == 0)
				{
					// No thresholds defined - all points with values or in SDT are considered normal
					return timeSeriesDataPoints.Count(dp => dp.Value.HasValue || dp.IsInSdt);
				}

				return symbol switch
				{
					">" => timeSeriesDataPoints.Count(dp =>
						// Point is in SDT (regardless of value) OR is Normal (has value and not alerting)
						dp.IsInSdt ||
						(dp.Value.HasValue &&
						 (criticalLevel == null || dp.Value.Value <= criticalLevel) &&
						 (errorLevel == null || dp.Value.Value <= errorLevel) &&
						 (warningLevel == null || dp.Value.Value <= warningLevel))),
					">=" => timeSeriesDataPoints.Count(dp =>
						dp.IsInSdt ||
						(dp.Value.HasValue &&
						 (criticalLevel == null || dp.Value.Value < criticalLevel) &&
						 (errorLevel == null || dp.Value.Value < errorLevel) &&
						 (warningLevel == null || dp.Value.Value < warningLevel))),
					"<" => timeSeriesDataPoints.Count(dp =>
						dp.IsInSdt ||
						(dp.Value.HasValue &&
						 (criticalLevel == null || dp.Value.Value >= criticalLevel) &&
						 (errorLevel == null || dp.Value.Value >= errorLevel) &&
						 (warningLevel == null || dp.Value.Value >= warningLevel))),
					"<=" => timeSeriesDataPoints.Count(dp =>
						dp.IsInSdt ||
						(dp.Value.HasValue &&
						 (criticalLevel == null || dp.Value.Value > criticalLevel) &&
						 (errorLevel == null || dp.Value.Value > errorLevel) &&
						 (warningLevel == null || dp.Value.Value > warningLevel))),
					"=" => timeSeriesDataPoints.Count(dp =>
						dp.IsInSdt ||
						(dp.Value.HasValue &&
						 (criticalLevel == null || dp.Value.Value != criticalLevel) &&
						 (errorLevel == null || dp.Value.Value != errorLevel) &&
						 (warningLevel == null || dp.Value.Value != warningLevel))),
					"!=" => timeSeriesDataPoints.Count(dp =>
						dp.IsInSdt ||
						(dp.Value.HasValue &&
						 (criticalLevel == null || dp.Value.Value == criticalLevel) &&
						 (errorLevel == null || dp.Value.Value == errorLevel) &&
						 (warningLevel == null || dp.Value.Value == warningLevel))),
					_ => null,
				};

			default:
				throw new ArgumentException($"Unexpected {nameof(CountAlertLevel)} '{countAtAlertLevel}'");
		}
	}

	/// <summary>
	/// TODO - implement this
	/// </summary>
	/// <param name="data"></param>
	/// <param name="effectiveAlertExpression"></param>
	/// <param name="countAlertLevel"></param>
	/// <returns></returns>
	private static int? CountAtAlertLevel(
		List<double?> data,
		string effectiveAlertExpression,
		CountAlertLevel countAlertLevel
	)
	{
		if (string.IsNullOrEmpty(effectiveAlertExpression))
		{
			return countAlertLevel == CountAlertLevel.Normal ? data.Count(d => d.HasValue) : 0;
		}

		// The alert expression is in the form "> 1 2 3", where the first symbol represents the
		// type of the inequality, the first value represents the warning level, the optional next value
		// represents the error level, and the optional next value represents the critical level.
		// Count the data values that meet the expression at the count alert level

		var symbol = effectiveAlertExpression.Split(' ')[0];

		var alertLevels = effectiveAlertExpression
			.Split(' ')
			.Skip(1)
			.Where(x => double.TryParse(x, out var _))
			.Select(double.Parse)
			.ToArray();

		var criticalLevel = alertLevels.Length == 3 ? alertLevels[2] : (double?)null;
		var errorLevel = alertLevels.Length >= 2 ? alertLevels[1] : (double?)null;
		var warningLevel = alertLevels.Length >= 1 ? alertLevels[0] : (double?)null;

		switch (countAlertLevel)
		{
			case CountAlertLevel.Critical:
				if (criticalLevel == null)
				{
					return 0;
				}

				return symbol switch
				{
					">" => data.Count(d => d.HasValue && d.Value > criticalLevel),
					">=" => data.Count(d => d.HasValue && d.Value >= criticalLevel),
					"<" => data.Count(d => d.HasValue && d.Value < criticalLevel),
					"<=" => data.Count(d => d.HasValue && d.Value <= criticalLevel),
					"=" => data.Count(d => d.HasValue && d.Value == criticalLevel),
					"!=" => data.Count(d => d.HasValue && d.Value != criticalLevel),
					_ => null,
				};
			case CountAlertLevel.Error:
				return symbol switch
				{
					">" => data.Count(d => d.HasValue && (criticalLevel == null || d.Value <= criticalLevel) && d.Value > errorLevel),
					">=" => data.Count(d => d.HasValue && (criticalLevel == null || d.Value < criticalLevel) && d.Value >= errorLevel),
					"<" => data.Count(d => d.HasValue && (criticalLevel == null || d.Value >= criticalLevel) && d.Value < errorLevel),
					"<=" => data.Count(d => d.HasValue && (criticalLevel == null || d.Value > criticalLevel) && d.Value <= errorLevel),
					"=" => data.Count(d => d.HasValue && (criticalLevel == null || d.Value != criticalLevel) && d.Value == errorLevel),
					"!=" => data.Count(d => d.HasValue && (criticalLevel == null || d.Value == criticalLevel) && d.Value != errorLevel),
					_ => null,
				};
			case CountAlertLevel.Warning:
				if (alertLevels.Length == 0)
				{
					return 0;
				}

				return symbol switch
				{
					">" => data.Count(d => d.HasValue && (criticalLevel == null || d.Value <= criticalLevel) && (errorLevel == null || d.Value <= errorLevel) && d.Value > warningLevel),
					">=" => data.Count(d => d.HasValue && (criticalLevel == null || d.Value < criticalLevel) && (errorLevel == null || d.Value < errorLevel) && d.Value >= warningLevel),
					"<" => data.Count(d => d.HasValue && (criticalLevel == null || d.Value >= criticalLevel) && (errorLevel == null || d.Value >= errorLevel) && d.Value < warningLevel),
					"<=" => data.Count(d => d.HasValue && (criticalLevel == null || d.Value > criticalLevel) && (errorLevel == null || d.Value > errorLevel) && d.Value <= warningLevel),
					"=" => data.Count(d => d.HasValue && (criticalLevel == null || d.Value != criticalLevel) && (errorLevel == null || d.Value != errorLevel) && d.Value == warningLevel),
					"!=" => data.Count(d => d.HasValue && (criticalLevel == null || d.Value == criticalLevel) && (errorLevel == null || d.Value == errorLevel) && d.Value != warningLevel),
					_ => null,
				};
			case CountAlertLevel.Normal:
				if (alertLevels.Length == 0)
				{
					return data.Count(d => d.HasValue);
				}

				return symbol switch
				{
					">" => data.Count(d => d.HasValue && (criticalLevel == null || d.Value <= criticalLevel) && (errorLevel == null || d.Value <= errorLevel) && (warningLevel == null || d.Value <= warningLevel)),
					">=" => data.Count(d => d.HasValue && (criticalLevel == null || d.Value < criticalLevel) && (errorLevel == null || d.Value < errorLevel) && (errorLevel == null || d.Value < warningLevel)),
					"<" => data.Count(d => d.HasValue && (criticalLevel == null || d.Value >= criticalLevel) && (errorLevel == null || d.Value >= errorLevel) && (errorLevel == null || d.Value >= warningLevel)),
					"<=" => data.Count(d => d.HasValue && (criticalLevel == null || d.Value > criticalLevel) && (errorLevel == null || d.Value > errorLevel) && (errorLevel == null || d.Value > warningLevel)),
					"=" => data.Count(d => d.HasValue && (criticalLevel == null || d.Value != criticalLevel) && (errorLevel == null || d.Value != errorLevel) && (errorLevel == null || d.Value != warningLevel)),
					"!=" => data.Count(d => d.HasValue && (criticalLevel == null || d.Value == criticalLevel) && (errorLevel == null || d.Value == errorLevel) && (errorLevel == null || d.Value == warningLevel)),
					_ => null,
				};
			default:
				throw new ArgumentException($"Unexpected {nameof(CountAlertLevel)} '{countAlertLevel}'");
		}
	}

	private static double CalculatePercentUptimeGradient(List<double?> values)
	{
		double gradientSum = 0;
		var gradientCount = 0;
		double? prev = null;
		for (var i = 0; i < values.Count; i++)
		{
			if (values[i] is double v)
			{
				if (prev.HasValue && v > prev.Value)
				{
					gradientSum += v - prev.Value;
					gradientCount++;
				}

				prev = v;
			}
		}

		return gradientCount > 0 ? gradientSum / gradientCount : 0;
	}

	private static (int totalDowntime, int totalExpectedDataPoints) CalculateDowntime(List<double?> values, double gradient)
	{
		var totalDowntime = 0;
		var totalExpectedDataPoints = 0;
		double? previousValue = null;

		for (var i = 0; i < values.Count; i++)
		{
			var value = values[i];
			if (value is double doubleValue)
			{
				if (previousValue.HasValue)
				{
					// Explicitly handle counter resets
					if (doubleValue < previousValue.Value)
					{
						// Counter reset detected, skip gap/downtime calculation for this pair
						previousValue = doubleValue;
						continue;
					}

					var expectedNext = previousValue.Value + gradient;
					// Use a tolerance for floating-point comparison
					if (doubleValue > previousValue.Value && Math.Abs(doubleValue - expectedNext) > gradient * 1.1)
					{
						var gap = (int)Math.Round((doubleValue - previousValue.Value) / gradient) - 1;
						if (gap > 0)
						{
							var projectedStart = doubleValue - gap * gradient - gradient;
							var downtimeForGap = gap + (int)Math.Round((previousValue.Value - projectedStart) / gradient);
							totalDowntime += downtimeForGap;
							totalExpectedDataPoints += gap;
						}
					}
				}

				previousValue = doubleValue;
			}
			else
			{
				totalDowntime++;
				totalExpectedDataPoints++;
			}
		}
		// Add actual data points to total expected
		totalExpectedDataPoints += values.Count(v => v is double);
		return (totalDowntime, totalExpectedDataPoints);
	}

	/// <summary>
	/// Merges multiple GraphData objects into a single GraphData, handling:
	/// - Duplicate timestamps (takes first value)
	/// - Out-of-order timestamps (sorts chronologically)
	/// - Line data synchronization (keeps values aligned with timestamps)
	/// </summary>
	/// <param name="allTimestamps">All timestamps from merged chunks (may contain duplicates)</param>
	/// <param name="allLineData">All line data from merged chunks, keyed by legend</param>
	/// <param name="logger">Logger for diagnostics</param>
	/// <param name="resourceDataSourceInstanceId">Instance ID for logging</param>
	/// <returns>Merged GraphData with sorted, deduplicated timestamps and synchronized line data</returns>
	internal static GraphData MergeGraphDataChunks(
		List<long> allTimestamps,
		Dictionary<string, List<double?>> allLineData,
		ILogger logger,
		int resourceDataSourceInstanceId)
	{
		if (allTimestamps.Count == 0)
		{
			return new GraphData
			{
				TimeStamps = [],
				Lines = []
			};
		}

		// Sort and deduplicate timestamps
		var sortedTimestamps = allTimestamps.Distinct().OrderBy(t => t).ToList();

		if (sortedTimestamps.Count != allTimestamps.Count)
		{
			logger.LogWarning(
				"Removed {DuplicateCount} duplicate timestamps for DeviceDataSourceInstance {DeviceDataSourceInstanceId}. " +
				"Original: {OriginalCount}, Deduplicated: {DeduplicatedCount}",
				allTimestamps.Count - sortedTimestamps.Count,
				resourceDataSourceInstanceId,
				allTimestamps.Count,
				sortedTimestamps.Count);
		}

		// Build index map: for each unique timestamp, find the first index where it appeared
		var timestampIndexMap = allTimestamps
			.Select((ts, idx) => (ts, idx))
			.GroupBy(x => x.ts)
			.ToDictionary(g => g.Key, g => g.First().idx);

		// Build merged lines with reordered data
		var mergedLines = new List<Line>();
		foreach (var kvp in allLineData)
		{
			// Reorder line data to match sorted timestamps, taking first value for duplicates
			var reorderedData = sortedTimestamps
				.Select(ts => kvp.Value[timestampIndexMap[ts]])
				.ToList();

			var line = new Line
			{
				Legend = kvp.Key,
				Data = [.. reorderedData]
			};
			mergedLines.Add(line);
		}

		return new GraphData
		{
			TimeStamps = [.. sortedTimestamps],
			Lines = mergedLines
		};
	}

	#region SDT Handling

	/// <summary>
	/// Merges overlapping or adjacent SDT periods into a flattened list.
	/// MS-21395: Ensures that SDT periods from different levels (instance, data source, device, groups) are combined correctly.
	/// For example, if we have Device level: 00:00-08:00 and DataSource level: 07:55-09:00,
	/// they will be merged into a single period: 00:00-09:00.
	/// </summary>
	/// <param name="sdtPeriods">List of SDT periods that may overlap</param>
	/// <param name="logger">Logger for diagnostics</param>
	/// <returns>Flattened list of non-overlapping SDT periods</returns>
	internal static List<(long StartTimestampMs, long EndTimestampMs)> MergeSdtPeriods(
		List<(long StartTimestampMs, long EndTimestampMs)> sdtPeriods,
		ILogger logger)
	{
		if (sdtPeriods.Count <= 1)
		{
			return sdtPeriods;
		}

		var originalCount = sdtPeriods.Count;

		// Sort by start time
		var sorted = sdtPeriods.OrderBy(p => p.StartTimestampMs).ToList();
		var merged = new List<(long StartTimestampMs, long EndTimestampMs)>();

		var current = sorted[0];

		for (var i = 1; i < sorted.Count; i++)
		{
			var next = sorted[i];

			// Check if periods overlap or are adjacent
			if (next.StartTimestampMs <= current.EndTimestampMs)
			{
				// Merge: extend the current period's end time to the maximum of both
				current = (current.StartTimestampMs, Math.Max(current.EndTimestampMs, next.EndTimestampMs));
			}
			else
			{
				// No overlap: add current to result and move to next
				merged.Add(current);
				current = next;
			}
		}

		// Add the last period
		merged.Add(current);

		logger.LogDebug(
			"Merged {OriginalCount} SDT periods into {MergedCount} non-overlapping periods",
			originalCount,
			merged.Count);

		return merged;
	}

	/// <summary>
	/// Gets the SDT (Scheduled Down Time) periods for a device data source instance within the specified time range.
	/// MS-21395: This method retrieves ScheduledDownTimeHistory from the LogicMonitor API at multiple levels:
	/// - Device Data Source Instance level
	/// - Device Data Source level
	/// - Device level (cached)
	/// - All Device Group levels up to the root (cached)
	/// </summary>
	/// <param name="datamartClient">The datamart client for API calls.</param>
	/// <param name="deviceNotTracked">The device to get SDT periods for</param>
	/// <param name="resourceDataSourceInstanceStoreItem">The device data source instance</param>
	/// <param name="startDateTimeUtc">Start of the time range</param>
	/// <param name="endDateTimeUtc">End of the time range</param>
	/// <param name="sdtCache">Cache for Device and DeviceGroup SDTs</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="cancellationToken">Cancellation token</param>
	/// <returns>List of merged, non-overlapping SDT periods as (start timestamp in ms, end timestamp in ms) tuples</returns>
	private async static Task<List<(long StartTimestampMs, long EndTimestampMs)>?> GetHistoricalSdtPeriodsAsync(
		DatamartClient datamartClient,
		ResourceStoreItem deviceNotTracked,
		ResourceDataSourceInstanceStoreItem? resourceDataSourceInstanceStoreItem,
		DateTimeOffset startDateTimeUtc,
		DateTimeOffset endDateTimeUtc,
		Dictionary<string, List<ScheduledDownTimeHistory>> sdtCache,
		ILogger logger,
		CancellationToken cancellationToken)
	{
		logger.LogDebug(
			"Getting historical SDTs for Device ID {DeviceId} ({Start:yyyy-MM-dd HH:mm:ss} .. {End:yyyy-MM-dd HH:mm:ss})...",
			deviceNotTracked.LogicMonitorId,
			startDateTimeUtc,
			endDateTimeUtc);

		// MS-21395 - Retrieve all historical SDT periods that overlap with the time range
		var allSdtHistories = new List<ScheduledDownTimeHistory>();
		var deviceId = deviceNotTracked.LogicMonitorId;

		try
		{
			using var context = datamartClient.GetContext();

			if (resourceDataSourceInstanceStoreItem is null)
			{
				// Log a warning to help with logging / issues...
				logger.LogWarning(
					"ResourceDataSourceInstance (DeviceDataSourceInstance) is null for Device ID {DeviceId}. Skipping SDT retrieval.",
					deviceId);

				return [];
			}

			// Find the ResourceDataSourceStoreItem (DeviceDataSource)
			if (await context.
					DeviceDataSources.
					SingleOrDefaultAsync(dds => dds.Id == resourceDataSourceInstanceStoreItem.DeviceDataSourceId, cancellationToken)
				.ConfigureAwait(false)
				is not ResourceDataSourceStoreItem resourceDataSource)
			{
				// Log a warning to help with logging / issues...
				logger.LogWarning(
					"Could not find ResourceDataSource (DeviceDataSource) for DeviceDataSourceInstance ID {DeviceDataSourceInstanceId}. Skipping SDT retrieval.",
					resourceDataSourceInstanceStoreItem.Id);

				return [];
			}

			var resourceDataSourceInstanceLmId = resourceDataSourceInstanceStoreItem.LogicMonitorId;
			var resourceDataSourceLmId = resourceDataSource.LogicMonitorId;

			// Device Data Source Instance historical SDTs (not cached - instance-specific)
			var deviceDataSourceInstanceSdts =
				await GetHistoricSdtsForDeviceDataSourceInstance(
					datamartClient,
					deviceId,
					resourceDataSourceLmId,
					resourceDataSourceInstanceLmId,
					cancellationToken)
				.ConfigureAwait(false);

			// Add them
			allSdtHistories.AddRange(deviceDataSourceInstanceSdts);

			// Device Data Source historical SDTs (not cached - data source-specific)
			var deviceDataSourceSdts =
				await GetHistoricSdtsForDeviceDataSource(
					datamartClient,
					deviceId,
					resourceDataSourceLmId,
					cancellationToken)
				.ConfigureAwait(false);

			// Add them
			allSdtHistories.AddRange(deviceDataSourceSdts);

			// Device historical SDTs (cached)
			var deviceCacheKey = $"Device_{deviceId}";
			if (!sdtCache.TryGetValue(deviceCacheKey, out var deviceSdts))
			{
				deviceSdts = await datamartClient
					.GetResourceHistorySdtsAsync(
						deviceId,
						cancellationToken)
					.ConfigureAwait(false);

				sdtCache[deviceCacheKey] = deviceSdts;

				logger.LogDebug(
					"Retrieved and cached Device SDTs for Device ID {DeviceId} (cache miss)",
					deviceId);
			}
			else
			{
				logger.LogDebug(
					"Using cached Device SDTs for Device ID {DeviceId} (cache hit)",
					deviceId);
			}

			// Add them
			allSdtHistories.AddRange(deviceSdts);

			// Device Group level SDTs (up to root) - cached
			if (!string.IsNullOrWhiteSpace(deviceNotTracked.DeviceGroupIdsString))
			{
				var deviceGroupIds = deviceNotTracked.DeviceGroupIdsString
					.Split(',')
					.Select(id => int.TryParse(id, out var parsed) ? parsed : 0)
					.Where(id => id > 0);

				foreach (var deviceGroupId in deviceGroupIds)
				{
					var groupSdts =
						await GetHistoricSdtsForDeviceGroupToRootAsync(
							datamartClient,
							deviceGroupId,
							sdtCache,
							logger,
							cancellationToken)
						.ConfigureAwait(false);

					// Add them
					allSdtHistories.AddRange(groupSdts);
				}
			}

			// Processing - convert SDT histories to timestamp tuples, filtering by date range
			var sEpochSeconds = startDateTimeUtc.ToUnixTimeSeconds();
			var eEpochSeconds = endDateTimeUtc.ToUnixTimeSeconds();

			var sdtPeriods = allSdtHistories
				.Where(sdt =>
					// SDT overlaps with our time range
					sdt.ApproximateStartEpoch < eEpochSeconds &&
					sdt.ApproximateEndEpoch > sEpochSeconds)
				.Select(sdt => (
					StartTimestampMs: sdt.ApproximateStartEpoch * 1000L,
					EndTimestampMs: sdt.ApproximateEndEpoch * 1000L
				))
				.Distinct()
				.ToList();

			// MS-21395: Merge overlapping SDT periods from different levels
			var mergedSdtPeriods = MergeSdtPeriods(sdtPeriods, logger);

			logger.LogDebug(
				"Retrieved {OriginalCount} SDT periods for Device ID {DeviceId}, merged into {MergedCount} non-overlapping periods",
				sdtPeriods.Count,
				deviceId,
				mergedSdtPeriods.Count);

			return mergedSdtPeriods;
		}
		catch (LogicMonitorApiException ex)
		{
			logger.LogError(
				ex,
				"LogicMonitor API error retrieving SDTs for device ID {DeviceId}. Returning null. Failure: {Message}",
				deviceId,
				ex.Message);

			return null;    // Indicates failure
		}
		catch (TimeoutException ex)
		{
			logger.LogError(
				ex,
				"Timeout error retrieving SDTs for device ID {DeviceId}. Returning null. Failure: {Message}",
				deviceId,
				ex.Message);

			return null;    // Indicates failure
		}
		catch (Exception ex)
		{
			logger.LogError(
				ex,
				"Error retrieving SDTs for device ID {DeviceId}. Returning null. Failure: {Message}",
				deviceId,
				ex.Message);

			return null;    // Indicates failure
		}
	}

	/// <summary>
	/// Gets historical SDTs for a device group and all parent groups up to root.
	/// MS-21395: Helper method to traverse the device group hierarchy with caching.
	/// </summary>
	/// <param name="datamartClient">The datamart client for API calls.</param>
	/// <param name="deviceGroupId">The device group ID to start from</param>
	/// <param name="sdtCache">Cache for DeviceGroup SDTs</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="cancellationToken">Cancellation token</param>
	/// <returns>List of SDT histories for the group and all parent groups</returns>
	private async static Task<List<ScheduledDownTimeHistory>> GetHistoricSdtsForDeviceGroupToRootAsync(
		DatamartClient datamartClient,
		int deviceGroupId,
		Dictionary<string, List<ScheduledDownTimeHistory>> sdtCache,
		ILogger logger,
		CancellationToken cancellationToken)
	{
		var sdts = new List<ScheduledDownTimeHistory>();

		// Get SDTs for current group (cached)
		var groupCacheKey = $"DeviceGroup_{deviceGroupId}";
		if (!sdtCache.TryGetValue(groupCacheKey, out var groupSdts))
		{
			groupSdts = await datamartClient
				.GetResourceGroupHistorySdtsAsync(
					deviceGroupId,
					cancellationToken)
				.ConfigureAwait(false);

			sdtCache[groupCacheKey] = groupSdts;

			logger.LogDebug(
				"Retrieved and cached DeviceGroup SDTs for DeviceGroup ID {DeviceGroupId} (cache miss)",
				deviceGroupId);
		}
		else
		{
			logger.LogDebug(
				"Using cached DeviceGroup SDTs for DeviceGroup ID {DeviceGroupId} (cache hit)",
				deviceGroupId);
		}

		sdts.AddRange(groupSdts);

		// Traverse up to root (parentId = 1)
		while (deviceGroupId != 1)
		{
			// Fetch the device group to get parent ID
			var deviceGroup =
				await datamartClient
					.GetAsync<ResourceGroup>(
					deviceGroupId,
					cancellationToken)
				.ConfigureAwait(false);

			if (deviceGroup == null || deviceGroup.ParentId == deviceGroupId)
			{
				break; // Avoid infinite loop
			}

			deviceGroupId = deviceGroup.ParentId;

			// Get parent group SDTs (cached)
			var parentGroupCacheKey = $"DeviceGroup_{deviceGroupId}";
			if (!sdtCache.TryGetValue(parentGroupCacheKey, out var parentSdts))
			{
				parentSdts = await datamartClient
					.GetResourceGroupHistorySdtsAsync(
						deviceGroupId,
						cancellationToken)
					.ConfigureAwait(false);

				sdtCache[parentGroupCacheKey] = parentSdts;

				logger.LogDebug(
					"Retrieved and cached DeviceGroup SDTs for parent DeviceGroup ID {DeviceGroupId} (cache miss)",
					deviceGroupId);
			}
			else
			{
				logger.LogDebug(
					"Using cached DeviceGroup SDTs for parent DeviceGroup ID {DeviceGroupId} (cache hit)",
					deviceGroupId);
			}

			sdts.AddRange(parentSdts);
		}

		return sdts;
	}

	private async static Task<List<ScheduledDownTimeHistory>> GetHistoricSdtsForDeviceDataSource(
		DatamartClient datamartClient,
		int deviceId,
		int deviceDataSourceId,
		CancellationToken cancellationToken)
		=> await datamartClient
			.GetResourceDataSourceHistorySdtsAsync(
				deviceId,
				deviceDataSourceId,
				cancellationToken)
			.ConfigureAwait(false);

	private async static Task<List<ScheduledDownTimeHistory>> GetHistoricSdtsForDeviceDataSourceInstance(
		DatamartClient datamartClient,
		int deviceId,
		int deviceDataSourceId,
		int deviceDataSourceInstanceId,
		CancellationToken cancellationToken)
		=> await datamartClient
			.GetResourceDataSourceInstanceHistorySdtsAsync(
				deviceId,
				deviceDataSourceId,
				deviceDataSourceInstanceId,
				cancellationToken)
			.ConfigureAwait(false);

	#endregion
}