using LogicMonitor.Datamart.Interfaces;
using LogicMonitor.Datamart.Notifications;

namespace LogicMonitor.Datamart;

internal class DimensionSync : LoopInterval
{
	private readonly List<string>? _types;
	private readonly INotificationReceiver _notificationReceiver;
	private readonly DatamartClient _datamartClient;
	private readonly Configuration _configuration;

	public DimensionSync(
		DatamartClient datamartClient,
		Configuration configuration,
		ILoggerFactory loggerFactory,
		INotificationReceiver? notificationReceiver)
		: base(nameof(DimensionSync), loggerFactory)
	{
		_notificationReceiver = notificationReceiver ?? new NullNotificationReceiver();
		_datamartClient = datamartClient;
		_configuration = configuration;
	}

	public DimensionSync(
		DatamartClient datamartClient,
		Configuration configuration,
		List<string> types,
		ILoggerFactory loggerFactory,
		INotificationReceiver? notificationReceiver)
		: base(nameof(DimensionSync), loggerFactory)
	{
		_types = types;
		_datamartClient = datamartClient;
		_configuration = configuration;
		_notificationReceiver = notificationReceiver ?? new NullNotificationReceiver();
	}

	public override async Task ExecuteAsync(CancellationToken cancellationToken)
	{
		try
		{
			await _notificationReceiver
				.SetStageNameAsync("Applying migrations to database", cancellationToken)
				.ConfigureAwait(false);

			await _datamartClient
				.EnsureDatabaseCreatedAndSchemaUpdatedAsync(cancellationToken)
				.ConfigureAwait(false);

			// Top level
			await SyncTopLevelDimensionsAsync(
				_configuration.DimensionSyncHaltOnError,
				cancellationToken)
				.ConfigureAwait(false);

			// Second level
			await SyncSecondLevelDimensionsAsync(
				_configuration.DimensionSyncHaltOnError,
				cancellationToken)
				.ConfigureAwait(false);

			// DeviceDataSources and DeviceDataSourceInstances
			await SyncThirdLevelDimensionsAsync(cancellationToken)
				.ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			Logger.LogError(
				ex,
				$"An unexpected error occurred during the {nameof(DimensionSync)}: '{{Message}}' using '{{Configuration}}'.  Stack trace: {{StackTrace}}",
				ex.Message,
				_configuration.ToString(),
				ex.StackTrace
			);
		}
	}

	private async Task SyncThirdLevelDimensionsAsync(CancellationToken cancellationToken)
	{
		if (_types?.Contains(nameof(ResourceDataSourceInstance)) ?? true)
		{
			// ResourceDataSourceInstances
			await SyncLogicModulesAsync("DataSource", _configuration.DataSources, cancellationToken).ConfigureAwait(false);

			// ResourceConfigSources
			await SyncLogicModulesAsync("ConfigSource", _configuration.ConfigSources, cancellationToken).ConfigureAwait(false);
		}
	}

	private async Task SyncLogicModulesAsync<TItem>(
		string logicModuleKind,
		List<TItem> specifications,
		CancellationToken cancellationToken)
		where TItem : LogicModuleConfigurationItem
	{
		var stopwatch = new Stopwatch();
		var index = 0;
		var count = specifications.Count;
		foreach (var specification in specifications)
		{
			index++;
			try
			{
				await SyncLogicModuleAsync(logicModuleKind, specification, index, count, stopwatch, cancellationToken).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				Logger.LogError(
					ex,
					"Unable to sync ResourceDataSourceInstances for {LogicModuleKind} '{LogicModule}': {Message}",
					logicModuleKind,
					specification.Name,
					ex.Message);
				if (_configuration.DimensionSyncHaltOnError)
				{
					throw;
				}
			}
		}
	}

	private async Task SyncLogicModuleAsync(
		string logicModuleKind,
		LogicModuleConfigurationItem specification,
		int index,
		int count,
		Stopwatch stopwatch,
		CancellationToken cancellationToken)
	{
		Logger.LogInformation(
			"Syncing ResourceDataSourceInstances for {LogicModuleKind} {LogicModule} ({Index}/{Count})...",
			logicModuleKind,
			specification.Name,
			index,
			count);

		await _notificationReceiver
			.SetStageNameAsync($"{logicModuleKind} {specification.Name} ({index}/{count})", cancellationToken)
			.ConfigureAwait(false);

		stopwatch.Restart();

		await _datamartClient
			.SyncDeviceLogicModuleSourcesAndInstancesAsync(
				specification,
				index,
				count,
				_notificationReceiver,
				Logger,
				cancellationToken
			)
			.ConfigureAwait(false);

		Logger.LogInformation(
			"Syncing ResourceDataSourceInstances for {LogicModuleKind} '{LogicModule}' complete after {TimeSeconds}s.",
			logicModuleKind,
			specification.Name,
			stopwatch.Elapsed.TotalSeconds);
	}

	private async Task SyncSecondLevelDimensionsAsync(
		bool haltOnError,
		CancellationToken cancellationToken)
	{
		await AddOrUpdateIfSelectedAsync<Resource, ResourceStoreItem>(context => context.Devices, haltOnError, cancellationToken).ConfigureAwait(false);
		await AddOrUpdateIfSelectedAsync<Website, WebsiteStoreItem>(context => context.Websites, haltOnError, cancellationToken).ConfigureAwait(false);
		await AddOrUpdateIfSelectedAsync<Collector, CollectorStoreItem>(context => context.Collectors, haltOnError, cancellationToken).ConfigureAwait(false);
	}

	private async Task SyncTopLevelDimensionsAsync(
		bool haltOnError,
		CancellationToken cancellationToken)
	{
		await AddOrUpdateIfSelectedAsync<CollectorGroup, CollectorGroupStoreItem>(context => context.CollectorGroups, haltOnError, cancellationToken).ConfigureAwait(false);
		await AddOrUpdateIfSelectedAsync<EscalationChain, EscalationChainStoreItem>(context => context.EscalationChains, haltOnError, cancellationToken).ConfigureAwait(false);
		await AddOrUpdateIfSelectedAsync<AlertRule, AlertRuleStoreItem>(context => context.AlertRules, haltOnError, cancellationToken).ConfigureAwait(false);
		await AddOrUpdateIfSelectedAsync<DataSource, DataSourceStoreItem>(context => context.DataSources, haltOnError, cancellationToken).ConfigureAwait(false);

		if (await AddOrUpdateIfSelectedAsync<ConfigSource, ConfigSourceStoreItem>(context => context.ConfigSources, haltOnError, cancellationToken).ConfigureAwait(false))
		{
			Logger.LogInformation($"Syncing {nameof(ConfigSource)}s complete.");
		}

		await AddOrUpdateIntegrationsAsync(haltOnError, cancellationToken).ConfigureAwait(false);
		await AddOrUpdateIfSelectedAsync<EventSource, EventSourceStoreItem>(context => context.EventSources, haltOnError, cancellationToken).ConfigureAwait(false);
		await AddOrUpdateIfSelectedAsync<ResourceGroup, ResourceGroupStoreItem>(context => context.DeviceGroups, haltOnError, cancellationToken).ConfigureAwait(false);
		await AddOrUpdateIfSelectedAsync<WebsiteGroup, WebsiteGroupStoreItem>(context => context.WebsiteGroups, haltOnError, cancellationToken).ConfigureAwait(false);

		if (_types?.Contains(nameof(ExchangeLogicModule)) ?? true)
		{
			await _datamartClient
				.AddOrUpdateLogicModuleUpdates(
					context => context.LogicModuleUpdates,
					haltOnError,
					Logger,
					_notificationReceiver,
					cancellationToken)
				.ConfigureAwait(false);
		}
	}

	private async Task AddOrUpdateIntegrationsAsync(bool haltOnError, CancellationToken cancellationToken)
	{
		// It's possible that new Integrations are not supported.
		// For now, we'll just log an error and continue.
		try
		{
			await AddOrUpdateIfSelectedAsync<Integration, IntegrationStoreItem>(context => context.Integrations, haltOnError, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			Logger.LogError(ex, "Unable to sync Integrations {Message}.", ex.Message);
		}
	}

	private async Task<bool> AddOrUpdateIfSelectedAsync<TApi, TStore>(
		Func<Context, DbSet<TStore>> action,
		bool haltOnError,
		CancellationToken cancellationToken)
		where TApi : IdentifiedItem, IHasEndpoint, new()
		where TStore : IdentifiedStoreItem
	{
		if (!(_types?.Contains(typeof(TApi).Name) ?? true))
		{
			return false;
		}

		await _datamartClient
			.AddOrUpdate<TApi, TStore>(
				action,
				haltOnError,
				Logger,
				_notificationReceiver,
				cancellationToken)
			.ConfigureAwait(false);
		return true;
	}
}
