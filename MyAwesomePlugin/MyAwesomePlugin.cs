using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ArchiSteamFarm.Core;
using ArchiSteamFarm.Plugins.Interfaces;
using ArchiSteamFarm.Steam;
using ArchiSteamFarm.Steam.Data;

namespace SmallTail.Asf.BigInventoryFixer;

public sealed class BigInventoryFixerPlugin : IPlugin, IBotCommand {
	public string Name => "SmallTail Big Inventory Fixer";
	public Version Version => typeof(BigInventoryFixerPlugin).Assembly.GetName().Version ?? new Version(1, 0, 0);

	private const string GemsMarketHashName = "753-Gems";
	private const string SackOfGemsMarketHashName = "753-Sack of Gems";
	private const uint MinGemsToPack = 1000;
	private const int MaxAttemptsPerMethod = 2;

	public Task OnLoaded(CancellationToken cancellationToken = default) {
		ASF.ArchiLogger.LogGenericInfo(Name + " v" + Version + " loaded.");
		return Task.CompletedTask;
	}

	// Commands (Steam chat, console, or ASF WebUI/IPC):
	//   !fixinventory
	//   !fixinventory <BotNames>
	public async Task<string?> OnBotCommand(Bot bot, EBotUserAccess access, string message, string[] args, ulong steamID = 0, CancellationToken cancellationToken = default) {
		ArgumentNullException.ThrowIfNull(bot);
		ArgumentNullException.ThrowIfNull(args);

		if (access < EBotUserAccess.Master || args.Length == 0) {
			return null;
		}

		if (!string.Equals(args[0], "fixinventory", StringComparison.OrdinalIgnoreCase)) {
			return null;
		}

		if (args.Length < 2) {
			return await HandleFixInventoryAsync(bot, cancellationToken).ConfigureAwait(false);
		}

		string botNames = args[1];
		HashSet<Bot>? bots = Bot.GetBots(botNames);
		if (bots == null || bots.Count == 0) {
			return bot.Commands.FormatBotResponse("Bot '" + botNames + "' not found.");
		}

		StringBuilder sb = new();
		bool first = true;
		foreach (Bot targetBot in bots) {
			cancellationToken.ThrowIfCancellationRequested();

			string line = await HandleFixInventoryAsync(targetBot, cancellationToken).ConfigureAwait(false);
			if (!first) {
				sb.AppendLine();
			}
			sb.Append(line);
			first = false;
		}

		return sb.ToString();
	}

	private static async Task<string> HandleFixInventoryAsync(Bot bot, CancellationToken ct) {
		if (!bot.IsConnectedAndLoggedOn || bot.SteamID == 0) {
			return bot.Commands.FormatBotResponse("Bot is not connected and logged on.");
		}

		(IAsyncEnumerable<Asset>? inventory, string? invError) = GetMyInventoryStream(bot, ct);
		if (inventory == null) {
			return bot.Commands.FormatBotResponse("Failed to read inventory: " + (invError ?? "unknown error"));
		}

		int packAttempts = 0;
		int unpackAttempts = 0;
		int scanned = 0;
		HashSet<ulong> triedAssetIDs = [];

		try {
			await foreach (Asset asset in inventory.ConfigureAwait(false)) {
				ct.ThrowIfCancellationRequested();
				scanned++;

				string? marketHashName = asset.Description?.MarketHashName;
				if (string.IsNullOrEmpty(marketHashName)) {
					continue;
				}

				if (triedAssetIDs.Contains(asset.AssetID)) {
					continue;
				}

				bool isGemStack = string.Equals(marketHashName, GemsMarketHashName, StringComparison.Ordinal) &&
				                  asset.Amount >= MinGemsToPack;
				bool isSack = string.Equals(marketHashName, SackOfGemsMarketHashName, StringComparison.Ordinal);

				if (!isGemStack && !isSack) {
					continue;
				}

				if (isGemStack && packAttempts < MaxAttemptsPerMethod) {
					triedAssetIDs.Add(asset.AssetID);
					packAttempts++;

					bool ok = await ExchangeGooAsync(bot, asset.AssetID, denomIn: 1, amountIn: 1000, denomOut: 1000, amountOutExpected: 1, ct).ConfigureAwait(false);
					if (ok) {
						return bot.Commands.FormatBotResponse(
							"Fixed inventory via gem packing (asset " + asset.AssetID.ToString(CultureInfo.InvariantCulture) +
							", scanned " + scanned.ToString(CultureInfo.InvariantCulture) + " item(s))."
						);
					}
				} else if (isSack && unpackAttempts < MaxAttemptsPerMethod) {
					triedAssetIDs.Add(asset.AssetID);
					unpackAttempts++;

					bool ok = await ExchangeGooAsync(bot, asset.AssetID, denomIn: 1000, amountIn: 1, denomOut: 1, amountOutExpected: 1000, ct).ConfigureAwait(false);
					if (ok) {
						return bot.Commands.FormatBotResponse(
							"Fixed inventory via gem unpacking (asset " + asset.AssetID.ToString(CultureInfo.InvariantCulture) +
							", scanned " + scanned.ToString(CultureInfo.InvariantCulture) + " item(s))."
						);
					}
				}

				if (packAttempts >= MaxAttemptsPerMethod && unpackAttempts >= MaxAttemptsPerMethod) {
					break;
				}
			}
		} catch (Exception e) {
			bot.ArchiLogger.LogGenericException(e);
			return bot.Commands.FormatBotResponse("Error while fixing inventory: " + e.GetType().Name + ": " + e.Message);
		}

		if (packAttempts == 0 && unpackAttempts == 0) {
			return bot.Commands.FormatBotResponse(
				"No eligible gems (1000+) or Sack of Gems found (scanned " +
				scanned.ToString(CultureInfo.InvariantCulture) + " item(s))."
			);
		}

		return bot.Commands.FormatBotResponse(
			"Failed to fix inventory (pack attempts: " + packAttempts.ToString(CultureInfo.InvariantCulture) +
			", unpack attempts: " + unpackAttempts.ToString(CultureInfo.InvariantCulture) +
			", scanned: " + scanned.ToString(CultureInfo.InvariantCulture) + ")."
		);
	}

	private static (IAsyncEnumerable<Asset>? Stream, string? Error) GetMyInventoryStream(Bot bot, CancellationToken ct) {
		object? handler = bot.GetType().GetProperty("ArchiHandler")?.GetValue(bot);
		if (handler == null) {
			return (null, "ArchiHandler property not found on Bot");
		}

		MethodInfo? method = FindPublicMethod(handler.GetType(), "GetMyInventoryAsync");
		if (method == null) {
			return (null, "GetMyInventoryAsync not found on ArchiHandler");
		}

		Dictionary<string, object?> named = new(StringComparer.OrdinalIgnoreCase) {
			["appID"] = Asset.SteamAppID,
			["contextID"] = Asset.SteamCommunityContextID,
			["cancellationToken"] = ct
		};

		if (method.Invoke(handler, BuildArgs(method.GetParameters(), named)) is not IAsyncEnumerable<Asset> stream) {
			return (null, "Unexpected return type from GetMyInventoryAsync");
		}

		return (stream, null);
	}

	private static async Task<bool> ExchangeGooAsync(
		Bot bot,
		ulong assetID,
		uint denomIn,
		uint amountIn,
		uint denomOut,
		uint amountOutExpected,
		CancellationToken ct
	) {
		object webHandler = bot.ArchiWebHandler;
		MethodInfo? method = FindPublicMethod(webHandler.GetType(), "UrlPostWithSession");
		if (method == null) {
			bot.ArchiLogger.LogGenericWarning("UrlPostWithSession not found on ArchiWebHandler.");
			return false;
		}

		ParameterInfo[] parameters = method.GetParameters();
		object? lowercaseSession = null;
		foreach (ParameterInfo p in parameters) {
			if (string.Equals(p.Name, "session", StringComparison.OrdinalIgnoreCase)) {
				Type enumType = Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType;
				lowercaseSession = Enum.Parse(enumType, "Lowercase");
				break;
			}
		}

		Dictionary<string, string> data = new(StringComparer.Ordinal) {
			["appid"] = "753",
			["assetid"] = assetID.ToString(CultureInfo.InvariantCulture),
			["goo_denomination_in"] = denomIn.ToString(CultureInfo.InvariantCulture),
			["goo_amount_in"] = amountIn.ToString(CultureInfo.InvariantCulture),
			["goo_denomination_out"] = denomOut.ToString(CultureInfo.InvariantCulture),
			["goo_amount_out_expected"] = amountOutExpected.ToString(CultureInfo.InvariantCulture)
		};

		Uri url = new("https://steamcommunity.com/profiles/" + bot.SteamID.ToString(CultureInfo.InvariantCulture) + "/ajaxexchangegoo");

		Dictionary<string, object?> named = new(StringComparer.OrdinalIgnoreCase) {
			["request"] = url,
			["data"] = data,
			["session"] = lowercaseSession,
			["cancellationToken"] = ct
		};

		if (method.Invoke(webHandler, BuildArgs(parameters, named)) is not Task task) {
			return false;
		}

		await task.ConfigureAwait(false);
		object? result = task.GetType().GetProperty("Result")?.GetValue(task);

		if (result is bool ok) {
			return ok;
		}

		return result != null;
	}

	private static MethodInfo? FindPublicMethod(Type type, string name) {
		foreach (MethodInfo m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance)) {
			if (string.Equals(m.Name, name, StringComparison.Ordinal)) {
				return m;
			}
		}

		return null;
	}

	private static object?[] BuildArgs(ParameterInfo[] parameters, Dictionary<string, object?> named) {
		object?[] args = new object?[parameters.Length];
		for (int i = 0; i < parameters.Length; i++) {
			ParameterInfo p = parameters[i];
			if (p.Name != null && named.TryGetValue(p.Name, out object? val)) {
				args[i] = val;
			} else if (p.HasDefaultValue) {
				args[i] = p.DefaultValue;
			} else {
				args[i] = p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null;
			}
		}

		return args;
	}
}