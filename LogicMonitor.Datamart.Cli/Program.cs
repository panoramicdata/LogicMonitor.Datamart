using LogicMonitor.Datamart.Config;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using PanoramicData.HealthChecks.Core;
using Serilog;
using Serilog.Debugging;
using System.Diagnostics;

namespace LogicMonitor.Datamart.Cli;

/// <summary>
/// Provides the executable entry point for the LogicMonitor Datamart CLI host.
/// </summary>
public static class Program
{
	private const string ConfigFileEnvironmentVariable = "CONFIG_FILE";

	/// <summary>
	/// Builds and runs the web host that executes Datamart background processing.
	/// </summary>
	/// <param name="args">Command-line arguments used to configure the host.</param>
	/// <returns>An <see cref="ExitCode"/> value represented as an integer process exit code.</returns>
	public static async Task<int> Main(string[] args)
	{
		var fileVersion = FileVersionInfo.GetVersionInfo(typeof(Program).Assembly.Location);
		Console.Title = $"LogicMonitor.Datamart.Cli {fileVersion.FileMajorPart}.{fileVersion.FileMinorPart}.{fileVersion.FileBuildPart}";

		try
		{
			SelfLog.Enable(msg =>
			{
				Debug.WriteLine(msg);
				Console.Error.WriteLine(msg);
			});

			var app = BuildApplication(args);
			_ = app.MapHealthChecks("/health", new HealthCheckOptions
			{
				ResponseWriter = ResponseWriters.JsonResponseWriter
			}
			);

			await app.RunAsync();

			return (int)ExitCode.Ok;
		}
		catch (OperationCanceledException)
		{
			// This is normal for using CTRL+C to exit the run
			await Console
				.Out
				.WriteLineAsync("** Execution run cancelled - exiting **")
				.ConfigureAwait(false);
			return (int)ExitCode.RunCancelled;
		}
		catch (Exception ex)
		{
			await ReportUnexpectedExceptionAsync(ex).ConfigureAwait(false);
			return (int)ExitCode.UnexpectedException;
		}
	}

	private static WebApplication BuildApplication(string[] args)
	{
		var builder = WebApplication.CreateBuilder(args);

		AddConfiguration(builder, args);

		builder.Services
			.Configure<Configuration>(builder.Configuration.GetSection("Configuration"));

		_ = builder
			.Host
			.UseSerilog((hostingContext, _, configuration) => configuration
				.ReadFrom
				.Configuration(hostingContext.Configuration)
			);

		AddHealthChecks(builder.Services);

		builder.Services
			.AddSingleton<Application>()
			.AddSingleton<IHostLifetime, Application>();

		return builder.Build();
	}

	private static async Task ReportUnexpectedExceptionAsync(Exception ex)
	{
		await Console
			.Error
			.WriteLineAsync(ex.ToString())
			.ConfigureAwait(false);
		var dumpFilePath = Path.Combine(Path.GetTempPath(), $"{ThisAssembly.AssemblyName}-Error-{Guid.NewGuid()}.txt");
		await File.WriteAllTextAsync(dumpFilePath, ex.ToString(), default)
			.ConfigureAwait(false);
		await Console
			.Error
			.WriteLineAsync($"Error written to {dumpFilePath}")
			.ConfigureAwait(false);
	}

	private static void AddConfiguration(WebApplicationBuilder builder, string[] args)
	{
		var configFileFromEnvironmentVariables = Environment.GetEnvironmentVariable(ConfigFileEnvironmentVariable);

		if (!string.IsNullOrWhiteSpace(configFileFromEnvironmentVariables))
		{
			builder.Configuration.AddJsonFile(configFileFromEnvironmentVariables);
		}

		builder.Configuration
#if DEBUG
			.AddJsonFile("../../../appsettings.json", true)
#else
			.AddJsonFile("appsettings.json", true)
#endif
			.AddEnvironmentVariables()
			.AddCommandLine(args)
			.AddUserSecrets<Configuration>();
	}

	private static void AddHealthChecks(IServiceCollection services)
	{
		_ = services
			.AddHealthChecks()
			.AddVersions(
				"versions",
				HealthStatus.Unhealthy,
				["application", "versions"],
				TimeSpan.FromSeconds(5))
			.AddSystemMemory(
				1000,
				name: "System Memory",
				HealthStatus.Unhealthy,
				["system", "memory"],
				timeout: TimeSpan.FromSeconds(5)
			)
			.AddAssemblies(
				"assemblies",
				HealthStatus.Unhealthy,
				["application", "assemblies"],
				TimeSpan.FromSeconds(5)
			)
			;
	}
}
