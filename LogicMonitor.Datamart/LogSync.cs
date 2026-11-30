using LogicMonitor.Api.Extensions;

namespace LogicMonitor.Datamart;

internal class LogSync(
	DatamartClient datamartClient,
	DateTimeOffset startDateTimeUtc,
	ILoggerFactory loggerFactory) : LoopInterval(nameof(LogSync), loggerFactory)
{
	private const int PageSize = 300;

	public override async Task ExecuteAsync(CancellationToken cancellationToken)
	{
		Logger.LogInformation("Loading LogItems...");

		var nowSecondsSinceEpoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

		var mostRecentTimestamp = await GetMostRecentTimestampAsync(cancellationToken).ConfigureAwait(false);

		// Only go as far back as the configured StartDateTimeUtc
		var timeCursor = Math.Max(mostRecentTimestamp, startDateTimeUtc.ToUnixTimeSeconds());
		var totalLogEntriesStored = 0;
		while (timeCursor <= nowSecondsSinceEpoch)
		{
			var (storedCount, nextTimeCursor) = await StoreNextPageAsync(timeCursor, cancellationToken).ConfigureAwait(false);
			if (storedCount == 0)
			{
				// Nothing (more) to do
				break;
			}

			totalLogEntriesStored += storedCount;
			timeCursor = nextTimeCursor;
		}

		Logger.LogInformation(
			"Finished storing {TotalLogEntriesStored} Log entries for {LogicMonitorAccountName}",
			totalLogEntriesStored,
			datamartClient.AccountName);
	}

	private async Task<long> GetMostRecentTimestampAsync(CancellationToken cancellationToken)
	{
		// Get the latest timestamp from the database
		using var context = new Context(datamartClient.DbContextOptions);
		return (await context
			.LogItems
			.OrderByDescending(l => l.HappenedOnTimeStampUtc)
			.FirstOrDefaultAsync(cancellationToken: cancellationToken)
			.ConfigureAwait(false))
			?.HappenedOnTimeStampUtc
			?? 0;
	}

	private static Filter<LogItem> BuildPageFilter(long timeCursor)
		=> new()
		{
			FilterItems =
			[
				new Ge<LogItem>(nameof(LogItem.HappenedOnTimeStampUtc), timeCursor),
			],
			Order = new Order<LogItem>
			{
				Property = nameof(LogItem.HappenedOnTimeStampUtc),
				Direction = OrderDirection.Asc
			},
			Take = PageSize
		};

	private async Task<(int StoredCount, long NextTimeCursor)> StoreNextPageAsync(long timeCursor, CancellationToken cancellationToken)
	{
		using var context = new Context(datamartClient.DbContextOptions);
		var apiEntriesThisTime = await datamartClient
			.GetAllAsync(BuildPageFilter(timeCursor), cancellationToken)
			.ConfigureAwait(false);

		if (apiEntriesThisTime.Count == 0)
		{
			// Nothing to do
			return (0, timeCursor);
		}

		// Check the ones on the time boundary to see whether we already have them
		var existingOnBoundary = await context
			.LogItems
			.Where(l => l.HappenedOnTimeStampUtc == timeCursor)
			.Select(l => l.LogicMonitorId)
			.ToListAsync(cancellationToken: cancellationToken)
			.ConfigureAwait(false);

		// Remove those that came in on the boundary that we already have
		apiEntriesThisTime = [.. apiEntriesThisTime.Where(e => !existingOnBoundary.Contains(e.Id))];

		if (apiEntriesThisTime.Count == 0)
		{
			// Nothing to do after filtering, we must be done?
			return (0, timeCursor);
		}

		Logger.LogDebug(
			"Processing log items for {DatamartClientAccountName}",
			datamartClient.AccountName);

		// The raw record
		context.LogItems.AddRange(apiEntriesThisTime.Select(DatamartClient.MapperInstance.Map<LogItem, LogStoreItem>));

		context.AuditEvents.AddRange(apiEntriesThisTime
			.Select(x => x.ToAuditEvent())
			.Select(DatamartClient.MapperInstance.Map<AuditEvent, AuditEventStoreItem>));

		await context
			.SaveChangesAsync(cancellationToken)
			.ConfigureAwait(false);

		var nextTimeCursor = apiEntriesThisTime.Max(e => e.HappenedOnTimeStampUtc);

		Logger.LogDebug("Processed {ApiEntriesThisTime} log items ending {TimeCursor} for {DatamartClientAccountName}",
			apiEntriesThisTime,
			nextTimeCursor,
			datamartClient.AccountName);

		return (apiEntriesThisTime.Count, nextTimeCursor);
	}
}
