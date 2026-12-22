using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Composition;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ArchiSteamFarm.Core;
using ArchiSteamFarm.Plugins.Interfaces;
using ArchiSteamFarm.Steam;
using ArchiSteamFarm.Steam.Integration;
using ArchiSteamFarm.Steam.Interaction;
using ArchiSteamFarm.Web.Responses;
using SteamKit2;

namespace AutoDiscoveryQueue;

[Export(typeof(IPlugin))]
public sealed class AutoDiscoveryQueuePlugin : IPlugin, IBotConnection, IBotCommand {
	private const byte DefaultQueuesPerLaunch = 3;
	private const int DefaultDelayMinSeconds = 5;
	private const int DefaultDelayMaxSeconds = 15;
	private const int DefaultAppDelayMilliseconds = 250;
	private const byte MaxManualQueues = 10;

	private static readonly Uri ExploreUrl = new(ArchiWebHandler.SteamStoreURL, "/explore/");
	private static readonly Uri GenerateQueueUrl = new(ArchiWebHandler.SteamStoreURL, "/explore/generatenewdiscoveryqueue");

	private static readonly ConcurrentDictionary<string, byte> ProcessedOnLaunch = new(StringComparer.OrdinalIgnoreCase);
	private static readonly ConcurrentDictionary<string, SemaphoreSlim> BotLocks = new(StringComparer.OrdinalIgnoreCase);

	private PluginConfig Config { get; set; } = new();

	[JsonInclude]
	public string Name => nameof(AutoDiscoveryQueuePlugin);

	[JsonInclude]
	public Version Version => typeof(AutoDiscoveryQueuePlugin).Assembly.GetName().Version ?? new Version(1, 0, 0, 0);

	public async Task OnLoaded(CancellationToken cancellationToken = default) {
		await LoadConfig(cancellationToken).ConfigureAwait(false);
		ASF.ArchiLogger.LogGenericInfo(
			Name + " v" + Version + " loaded! Enabled=" + Config.Enabled + ", QueuesPerLaunch=" + Config.QueuesPerLaunch + ", StartupDelay=" + Config.DelayMinSeconds + "-" + Config.DelayMaxSeconds + "s."
		);
	}

	public Task OnBotLoggedOn(Bot bot, CancellationToken cancellationToken = default) {
		ArgumentNullException.ThrowIfNull(bot);

		if (!Config.Enabled || (Config.QueuesPerLaunch == 0)) {
			return Task.CompletedTask;
		}

		// Run automatically once per ASF launch for each account (ignores brief reconnects).
		if (!ProcessedOnLaunch.TryAdd(bot.BotName, 0)) {
			return Task.CompletedTask;
		}

		byte queuesToRun = Config.QueuesPerLaunch;
		int minDelay = Math.Max(0, Config.DelayMinSeconds);
		int maxDelay = Math.Max(minDelay, Config.DelayMaxSeconds);
		int delaySeconds = GetRandomDelaySeconds(minDelay, maxDelay);

		_ = Task.Run(async () => {
			try {
				if (delaySeconds > 0) {
					bot.ArchiLogger.LogGenericInfo("[" + Name + "] Scheduled auto discovery queue (" + queuesToRun + "x) in " + delaySeconds + "s.");
					await Task.Delay(TimeSpan.FromSeconds(delaySeconds), CancellationToken.None).ConfigureAwait(false);
				}

				if (!bot.IsConnectedAndLoggedOn) {
					bot.ArchiLogger.LogGenericWarning("[" + Name + "] Bot disconnected before discovery queue started. Will retry on next reconnect.");
					ProcessedOnLaunch.TryRemove(bot.BotName, out _);

					return;
				}

				(int completedQueues, int clearedApps) = await ExploreDiscoveryQueues(bot, queuesToRun, CancellationToken.None).ConfigureAwait(false);
				if (completedQueues == 0) {
					bot.ArchiLogger.LogGenericWarning("[" + Name + "] Auto discovery queue finished with 0 completed queues.");
				} else {
					bot.ArchiLogger.LogGenericInfo("[" + Name + "] Finished auto discovery queue: " + completedQueues + "/" + queuesToRun + " queue(s), " + clearedApps + " app(s) cleared.");
				}
			} catch (Exception e) {
				bot.ArchiLogger.LogGenericException(e);
			}
		}, CancellationToken.None);

		return Task.CompletedTask;
	}

	public Task OnBotDisconnected(Bot bot, EResult reason, CancellationToken cancellationToken = default) {
		ArgumentNullException.ThrowIfNull(bot);

		return Task.CompletedTask;
	}

	public async Task<string?> OnBotCommand(Bot bot, EBotUserAccess access, string message, string[] args, ulong steamID = 0, CancellationToken cancellationToken = default) {
		ArgumentNullException.ThrowIfNull(bot);

		if ((args == null) || (args.Length == 0)) {
			return null;
		}

		string command = args[0].ToUpperInvariant();
		if (command is not ("EXPLOREQUEUE" or "EQ")) {
			return null;
		}

		if (access < EBotUserAccess.Master) {
			return null;
		}

		byte count = Config.QueuesPerLaunch > 0 ? Config.QueuesPerLaunch : DefaultQueuesPerLaunch;
		HashSet<Bot>? bots;

		switch (args.Length) {
			case 1:
				bots = [bot];
				break;
			case 2:
				if (byte.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte parsedCountOnly) && (parsedCountOnly is >= 1 and <= MaxManualQueues)) {
					bots = [bot];
					count = parsedCountOnly;
				} else {
					bots = Bot.GetBots(args[1]);
				}
				break;
			default:
				bots = Bot.GetBots(args[1]);
				if (!byte.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out count) || count is 0 or > MaxManualQueues) {
					return Commands.FormatStaticResponse("Invalid queue count. Please specify a number between 1 and " + MaxManualQueues + ".");
				}
				break;
		}

		if ((bots == null) || (bots.Count == 0)) {
			return Commands.FormatStaticResponse("Bot(s) not found.");
		}

		IEnumerable<string> results = await Utilities.InParallel(
			bots.Select(async targetBot => {
				if (!targetBot.IsConnectedAndLoggedOn) {
					return targetBot.Commands.FormatBotResponse("Bot is not connected.");
				}

				(int completedQueues, int clearedApps) = await ExploreDiscoveryQueues(targetBot, count, cancellationToken).ConfigureAwait(false);

				return targetBot.Commands.FormatBotResponse("Discovery queue done: " + completedQueues + "/" + count + " queue(s), " + clearedApps + " app(s) cleared.");
			}),
			cancellationToken
		).ConfigureAwait(false);

		List<string> responses = [.. results];

		return responses.Count > 0 ? string.Join(Environment.NewLine, responses) : null;
	}

	private async Task<(int CompletedQueues, int ClearedApps)> ExploreDiscoveryQueues(Bot bot, byte queueCount, CancellationToken cancellationToken) {
		SemaphoreSlim botLock = BotLocks.GetOrAdd(bot.BotName, static _ => new SemaphoreSlim(1, 1));
		await botLock.WaitAsync(cancellationToken).ConfigureAwait(false);

		int completedQueues = 0;
		int clearedApps = 0;

		try {
			bot.ArchiLogger.LogGenericInfo("[" + Name + "] Starting discovery queue (" + queueCount + " queue(s))...");

			for (byte i = 1; i <= queueCount; i++) {
				if (!bot.IsConnectedAndLoggedOn || cancellationToken.IsCancellationRequested) {
					break;
				}

				Dictionary<string, string> generateData = new(2, StringComparer.Ordinal) {
					{ "queuetype", "0" }
				};

				ObjectResponse<DiscoveryQueueResponse>? queueResponse = await bot.ArchiWebHandler.UrlPostToJsonObjectWithSession<DiscoveryQueueResponse>(
					GenerateQueueUrl,
					data: generateData,
					referer: ExploreUrl,
					cancellationToken: cancellationToken
				).ConfigureAwait(false);

				if (queueResponse?.Content?.Queue is not { Count: > 0 } appIDs) {
					bot.ArchiLogger.LogGenericWarning("[" + Name + "] Queue #" + i + ": Failed to generate discovery queue or queue was empty.");
					break;
				}

				int queueCleared = 0;
				foreach (uint appID in appIDs) {
					if (!bot.IsConnectedAndLoggedOn || cancellationToken.IsCancellationRequested) {
						break;
					}

					Uri clearUrl = new(ArchiWebHandler.SteamStoreURL, "/app/" + appID.ToString(CultureInfo.InvariantCulture));
					Dictionary<string, string> clearData = new(2, StringComparer.Ordinal) {
						{ "appid_to_clear_from_queue", appID.ToString(CultureInfo.InvariantCulture) }
					};

					bool cleared = await bot.ArchiWebHandler.UrlPostWithSession(
						clearUrl,
						data: clearData,
						referer: ExploreUrl,
						cancellationToken: cancellationToken
					).ConfigureAwait(false);

					if (cleared) {
						queueCleared++;
						clearedApps++;
					} else {
						bot.ArchiLogger.LogGenericWarning("[" + Name + "] Queue #" + i + ": Failed to clear app " + appID + ".");
					}

					if (Config.AppDelayMilliseconds > 0) {
						await Task.Delay(Config.AppDelayMilliseconds, cancellationToken).ConfigureAwait(false);
					}
				}

				if (queueCleared > 0) {
					completedQueues++;
					bot.ArchiLogger.LogGenericInfo("[" + Name + "] Queue #" + i + "/" + queueCount + " completed (" + queueCleared + "/" + appIDs.Count + " apps cleared).");
				}
			}
		} finally {
			botLock.Release();
		}

		return (completedQueues, clearedApps);
	}

	private async Task LoadConfig(CancellationToken cancellationToken) {
		try {
			string? pluginDirectory = Path.GetDirectoryName(typeof(AutoDiscoveryQueuePlugin).Assembly.Location);
			if (string.IsNullOrEmpty(pluginDirectory)) {
				return;
			}

			string configPath = Path.Combine(pluginDirectory, "AutoDiscoveryQueue.json");
			if (!File.Exists(configPath)) {
				string defaultJson = "{\r\n"
					+ "  \"Enabled\": " + (Config.Enabled ? "true" : "false") + ",\r\n"
					+ "  \"QueuesPerLaunch\": " + Config.QueuesPerLaunch.ToString(CultureInfo.InvariantCulture) + ",\r\n"
					+ "  \"DelayMinSeconds\": " + Config.DelayMinSeconds.ToString(CultureInfo.InvariantCulture) + ",\r\n"
					+ "  \"DelayMaxSeconds\": " + Config.DelayMaxSeconds.ToString(CultureInfo.InvariantCulture) + ",\r\n"
					+ "  \"AppDelayMilliseconds\": " + Config.AppDelayMilliseconds.ToString(CultureInfo.InvariantCulture) + "\r\n"
					+ "}\r\n";

				await File.WriteAllTextAsync(configPath, defaultJson, cancellationToken).ConfigureAwait(false);

				return;
			}

			string text = await File.ReadAllTextAsync(configPath, cancellationToken).ConfigureAwait(false);

			bool enabled = Config.Enabled;
			byte queuesPerLaunch = Config.QueuesPerLaunch;
			int delayMinSeconds = Config.DelayMinSeconds;
			int delayMaxSeconds = Config.DelayMaxSeconds;
			int appDelayMilliseconds = Config.AppDelayMilliseconds;

			string[] lines = text.Split('\n');
			foreach (string rawLine in lines) {
				int colonIndex = rawLine.IndexOf(':', StringComparison.Ordinal);
				if (colonIndex <= 0) {
					continue;
				}

				string key = rawLine[..colonIndex].Trim().Trim('"');
				string value = rawLine[(colonIndex + 1)..].Trim().TrimEnd(',').Trim().Trim('"');

				if (key.Equals("Enabled", StringComparison.OrdinalIgnoreCase) && bool.TryParse(value, out bool parsedEnabled)) {
					enabled = parsedEnabled;
				} else if (key.Equals("QueuesPerLaunch", StringComparison.OrdinalIgnoreCase) && byte.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte parsedQueues)) {
					queuesPerLaunch = parsedQueues;
				} else if (key.Equals("DelayMinSeconds", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMinDelay)) {
					delayMinSeconds = parsedMinDelay;
				} else if (key.Equals("DelayMaxSeconds", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMaxDelay)) {
					delayMaxSeconds = parsedMaxDelay;
				} else if (key.Equals("AppDelayMilliseconds", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedAppDelay)) {
					appDelayMilliseconds = parsedAppDelay;
				}
			}

			Config = new PluginConfig {
				Enabled = enabled,
				QueuesPerLaunch = queuesPerLaunch,
				DelayMinSeconds = delayMinSeconds,
				DelayMaxSeconds = delayMaxSeconds,
				AppDelayMilliseconds = appDelayMilliseconds
			};
		} catch (Exception e) {
			ASF.ArchiLogger.LogGenericWarning("[" + Name + "] Could not load AutoDiscoveryQueue.json, using defaults: " + e.Message);
		}
	}

	private static int GetRandomDelaySeconds(int minInclusive, int maxInclusive) {
		if (maxInclusive <= minInclusive) {
			return minInclusive;
		}

		byte[] buffer = new byte[4];
		RandomNumberGenerator.Fill(buffer);
		uint raw = BitConverter.ToUInt32(buffer, 0);
		uint range = (uint) (maxInclusive - minInclusive + 1);

		return minInclusive + (int) (raw % range);
	}

	private sealed class DiscoveryQueueResponse {
		[JsonPropertyName("queue")]
		public List<uint>? Queue { get; init; }
	}

	private sealed class PluginConfig {
		public bool Enabled { get; init; } = true;
		public byte QueuesPerLaunch { get; init; } = DefaultQueuesPerLaunch;
		public int DelayMinSeconds { get; init; } = DefaultDelayMinSeconds;
		public int DelayMaxSeconds { get; init; } = DefaultDelayMaxSeconds;
		public int AppDelayMilliseconds { get; init; } = DefaultAppDelayMilliseconds;
	}
}
