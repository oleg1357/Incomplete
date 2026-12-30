using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ArchiSteamFarm.Core;
using ArchiSteamFarm.Plugins.Interfaces;
using ArchiSteamFarm.Steam;
using ArchiSteamFarm.Steam.Data;

namespace MyAwesomePlugin;

public sealed class NonSetCardMoverPlugin : IPlugin, IBotCommand {
	public string Name => nameof(NonSetCardMoverPlugin);
	public Version Version => typeof(NonSetCardMoverPlugin).Assembly.GetName().Version ?? new Version(1, 0, 0);

	private const string CachePath = "config/NonSetCardMover.cache.txt";
	private const ushort DefaultMaxItemsPerTrade = 8000;
	private const int FetchDelayMs = 850;

	private static readonly object StateLock = new();
	private static bool IsRunning;

	private ConcurrentDictionary<string, int> SetSizeCache = new();

	private enum EMoveMode : byte {
		NonSets,
		CompleteSets
	}

	private sealed class GameBucket {
		public uint AppID { get; init; }
		public bool IsFoil { get; init; }
		public List<Asset> Cards { get; } = [];
	}

	public Task OnLoaded(CancellationToken cancellationToken = default) {
		LoadCache();
		ASF.ArchiLogger.LogGenericInfo(
			Name + " v" + Version + " loaded (no config file needed; default max=" +
			DefaultMaxItemsPerTrade.ToString(CultureInfo.InvariantCulture) + ", 1 offer/round)."
		);
		return Task.CompletedTask;
	}

	// Commands (Steam chat, console, or ASF WebUI/IPC):
	//   !previewnonsets <SourceBot> [foils] [730,440]
	//   !movenonsets <SourceBot> <TargetBot> [foils] [max:8000] [all] [730,440]
	//   !previewsets <SourceBot> [foils] [730,440]
	//   !movesets <SourceBot> <TargetBot> [foils] [max:8000] [all] [730,440]
	public async Task<string?> OnBotCommand(Bot bot, EBotUserAccess access, string message, string[] args, ulong steamID = 0, CancellationToken cancellationToken = default) {
		ArgumentNullException.ThrowIfNull(bot);
		ArgumentNullException.ThrowIfNull(args);

		if (access < EBotUserAccess.Master || args.Length == 0) {
			return null;
		}

		string cmd = args[0].ToUpperInvariant();
		EMoveMode mode;
		bool dryRun;

		if (string.Equals(cmd, "PREVIEWNONSETS", StringComparison.Ordinal)) {
			mode = EMoveMode.NonSets;
			dryRun = true;
		} else if (string.Equals(cmd, "MOVENONSETS", StringComparison.Ordinal)) {
			mode = EMoveMode.NonSets;
			dryRun = false;
		} else if (string.Equals(cmd, "PREVIEWSETS", StringComparison.Ordinal)) {
			mode = EMoveMode.CompleteSets;
			dryRun = true;
		} else if (string.Equals(cmd, "MOVESETS", StringComparison.Ordinal)) {
			mode = EMoveMode.CompleteSets;
			dryRun = false;
		} else {
			return null;
		}

		string usage = (mode, dryRun) switch {
			(EMoveMode.NonSets, true) => "Usage: !previewnonsets <SourceBot> [foils] [blacklistAppIDs]",
			(EMoveMode.NonSets, false) => "Usage: !movenonsets <SourceBot> <TargetBot> [foils] [max:8000] [all] [blacklistAppIDs]",
			(EMoveMode.CompleteSets, true) => "Usage: !previewsets <SourceBot> [foils] [blacklistAppIDs]",
			_ => "Usage: !movesets <SourceBot> <TargetBot> [foils] [max:8000] [all] [blacklistAppIDs]"
		};

		if (args.Length < 2) {
			return bot.Commands.FormatBotResponse(usage);
		}

		Bot? sourceBot = Bot.GetBot(args[1]);
		if (sourceBot == null) {
			return bot.Commands.FormatBotResponse("Source bot '" + args[1] + "' not found.");
		}

		Bot? targetBot = null;
		int optionsStartIndex = 2;

		if (!dryRun) {
			if (args.Length < 3) {
				return bot.Commands.FormatBotResponse(usage);
			}

			targetBot = Bot.GetBot(args[2]);
			if (targetBot == null) {
				return bot.Commands.FormatBotResponse("Target bot '" + args[2] + "' not found.");
			}

			optionsStartIndex = 3;
		}

		bool includeFoils = false;
		bool forcedSingleOffer = true;
		ushort maxItemsPerTrade = DefaultMaxItemsPerTrade;
		HashSet<uint> blacklist = [];

		for (int i = optionsStartIndex; i < args.Length; i++) {
			string token = args[i].Trim();

			if (string.Equals(token, "foils", StringComparison.OrdinalIgnoreCase)) {
				includeFoils = true;
				continue;
			}

			if (string.Equals(token, "all", StringComparison.OrdinalIgnoreCase) ||
			    string.Equals(token, "multi", StringComparison.OrdinalIgnoreCase)) {
				forcedSingleOffer = false;
				continue;
			}

			if (token.StartsWith("max:", StringComparison.OrdinalIgnoreCase)) {
				string numText = token["max:".Length..];
				if (int.TryParse(numText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)) {
					if (parsed < 1) {
						parsed = 1;
					} else if (parsed > ushort.MaxValue) {
						parsed = ushort.MaxValue;
					}
					maxItemsPerTrade = (ushort)parsed;
				}
				continue;
			}

			if (token.StartsWith("blacklist:", StringComparison.OrdinalIgnoreCase)) {
				token = token["blacklist:".Length..];
			} else if (token.StartsWith("ignore:", StringComparison.OrdinalIgnoreCase)) {
				token = token["ignore:".Length..];
			}

			AddAppIDsFromCsv(token, blacklist);
		}

		return await ExecuteAsync(sourceBot, targetBot, mode, dryRun, includeFoils, forcedSingleOffer, maxItemsPerTrade, blacklist, cancellationToken).ConfigureAwait(false);
	}

	private async Task<string> ExecuteAsync(
		Bot sourceBot,
		Bot? targetBot,
		EMoveMode mode,
		bool dryRun,
		bool includeFoils,
		bool forcedSingleOffer,
		ushort maxItemsPerTrade,
		HashSet<uint> blacklist,
		CancellationToken ct
	) {
		lock (StateLock) {
			if (IsRunning) {
				return sourceBot.Commands.FormatBotResponse("A card scan/move is already running.");
			}
			IsRunning = true;
		}

		try {
			if (!sourceBot.IsConnectedAndLoggedOn) {
				return sourceBot.Commands.FormatBotResponse("Source bot is not connected and logged on.");
			}

			if (!dryRun && (targetBot == null || !targetBot.IsConnectedAndLoggedOn || targetBot.SteamID == 0)) {
				return sourceBot.Commands.FormatBotResponse("Target bot is not connected and logged on.");
			}

			if (!dryRun && sourceBot.SteamID == targetBot!.SteamID) {
				return sourceBot.Commands.FormatBotResponse("Source and target bots must be different accounts.");
			}

			// 1. Fetch Steam Community Inventory (753 / 6)
			(List<Asset>? cards, string? fetchError) = await FetchCardsAsync(sourceBot, includeFoils, ct).ConfigureAwait(false);
			if (fetchError != null || cards == null) {
				return sourceBot.Commands.FormatBotResponse("ERROR fetching inventory: " + (fetchError ?? "unknown error"));
			}

			if (cards.Count == 0) {
				return sourceBot.Commands.FormatBotResponse("No matching trading cards found in inventory.");
			}

			// 2. Group by (RealAppID, IsFoil) without LINQ
			Dictionary<string, GameBucket> buckets = new(StringComparer.Ordinal);
			foreach (Asset card in cards) {
				bool isFoil = card.Type == EAssetType.FoilTradingCard;
				string key = card.RealAppID.ToString(CultureInfo.InvariantCulture) + ":" + (isFoil ? "1" : "0");
				if (!buckets.TryGetValue(key, out GameBucket? bucket)) {
					bucket = new GameBucket { AppID = card.RealAppID, IsFoil = isFoil };
					buckets[key] = bucket;
				}
				bucket.Cards.Add(card);
			}

			List<Asset> assetsToMove = [];
			int setsCount = 0;
			int gamesWithSets = 0;
			int gamesWithoutSets = 0;
			int blacklistedGames = 0;
			int skippedGames = 0;
			bool cacheDirty = false;

			foreach (GameBucket bucket in buckets.Values) {
				ct.ThrowIfCancellationRequested();

				if (blacklist.Contains(bucket.AppID)) {
					blacklistedGames++;
					continue;
				}

				(int? requiredCount, bool fetchedFromWeb) = await GetRequiredCardCountAsync(sourceBot, bucket.AppID, bucket.IsFoil, ct).ConfigureAwait(false);
				if (fetchedFromWeb && requiredCount is > 0) {
					cacheDirty = true;
				}

				if (requiredCount is null or <= 0) {
					skippedGames++;
					sourceBot.ArchiLogger.LogGenericWarning(
						"Skipping AppID " + bucket.AppID.ToString(CultureInfo.InvariantCulture) +
						" (foil=" + bucket.IsFoil + "): could not determine set size."
					);
					continue;
				}

				int setsForGame = mode == EMoveMode.NonSets
					? CollectSurplusForBucket(bucket.Cards, requiredCount.Value, assetsToMove)
					: CollectCompleteSetsForBucket(bucket.Cards, requiredCount.Value, assetsToMove);

				if (setsForGame > 0) {
					gamesWithSets++;
					setsCount += setsForGame;
				} else {
					gamesWithoutSets++;
				}
			}

			if (cacheDirty) {
				SaveCache();
			}

			int totalQueued = assetsToMove.Count;
			List<Asset> roundItems = assetsToMove;
			int deferredCount = 0;

			if (forcedSingleOffer && totalQueued > maxItemsPerTrade) {
				roundItems = new List<Asset>(maxItemsPerTrade);
				for (int i = 0; i < maxItemsPerTrade; i++) {
					roundItems.Add(assetsToMove[i]);
				}
				deferredCount = totalQueued - roundItems.Count;
			}

			string summary;
			if (mode == EMoveMode.NonSets) {
				summary =
					"[NonSets] Scanned " + cards.Count.ToString(CultureInfo.InvariantCulture) + " cards" +
					" | Games w/ sets: " + gamesWithSets.ToString(CultureInfo.InvariantCulture) +
					" (keeping " + setsCount.ToString(CultureInfo.InvariantCulture) + " full sets)" +
					" | Games w/o sets: " + gamesWithoutSets.ToString(CultureInfo.InvariantCulture) +
					" | To move: " + roundItems.Count.ToString(CultureInfo.InvariantCulture) +
					"/" + totalQueued.ToString(CultureInfo.InvariantCulture) +
					" | Blacklisted: " + blacklistedGames.ToString(CultureInfo.InvariantCulture) +
					" | Skipped: " + skippedGames.ToString(CultureInfo.InvariantCulture);
			} else {
				summary =
					"[CompleteSets] Scanned " + cards.Count.ToString(CultureInfo.InvariantCulture) + " cards" +
					" | Games w/ movable sets: " + gamesWithSets.ToString(CultureInfo.InvariantCulture) +
					" (" + setsCount.ToString(CultureInfo.InvariantCulture) + " full sets)" +
					" | To move: " + roundItems.Count.ToString(CultureInfo.InvariantCulture) +
					"/" + totalQueued.ToString(CultureInfo.InvariantCulture) +
					" | Blacklisted: " + blacklistedGames.ToString(CultureInfo.InvariantCulture) +
					" | Skipped: " + skippedGames.ToString(CultureInfo.InvariantCulture);
			}

			if (deferredCount > 0) {
				summary += " | Deferred to next round: " + deferredCount.ToString(CultureInfo.InvariantCulture);
			}

			if (dryRun || roundItems.Count == 0) {
				return sourceBot.Commands.FormatBotResponse(summary + (dryRun ? " [DRY RUN - nothing sent]" : ""));
			}

			// 3. Get target bot's trade token automatically (works even if not Steam friends)
			string? tradeToken = await GetTradeTokenAsync(targetBot!, ct).ConfigureAwait(false);

			// 4. Send trade offer(s) using overridden itemsPerTrade & forcedSingleOffer
			(bool sent, int totalOffers, HashSet<ulong>? mobileTradeOfferIDs, string? sendError) =
				await SendTradeOfferAsync(sourceBot, targetBot!.SteamID, roundItems, tradeToken, forcedSingleOffer, maxItemsPerTrade, ct).ConfigureAwait(false);

			if (!sent) {
				return sourceBot.Commands.FormatBotResponse(summary + " | ERROR: SendTradeOffer failed (" + (sendError ?? "rejected") + ").");
			}

			// 5. Auto-confirm outgoing offer(s) if ASF holds sourceBot's MobileAuthenticator
			if (mobileTradeOfferIDs is { Count: > 0 }) {
				(bool confirmOk, string confirmMsg) = await ConfirmTradeOffersAsync(sourceBot, mobileTradeOfferIDs, ct).ConfigureAwait(false);

				summary += confirmOk
					? " | Sent " + totalOffers.ToString(CultureInfo.InvariantCulture) +
					  " offer(s) & auto-confirmed " + mobileTradeOfferIDs.Count.ToString(CultureInfo.InvariantCulture) +
					  " to " + targetBot.BotName + "."
					: " | Sent " + totalOffers.ToString(CultureInfo.InvariantCulture) +
					  " offer(s) to " + targetBot.BotName + " (confirmation: " + confirmMsg + ").";
			} else {
				summary += " | Sent " + totalOffers.ToString(CultureInfo.InvariantCulture) + " offer(s) to " + targetBot.BotName + ".";
			}

			return sourceBot.Commands.FormatBotResponse(summary);
		} catch (Exception e) {
			sourceBot.ArchiLogger.LogGenericException(e);
			return sourceBot.Commands.FormatBotResponse("ERROR: " + e.GetType().Name + ": " + e.Message);
		} finally {
			lock (StateLock) {
				IsRunning = false;
			}
		}
	}

	private static int CollectSurplusForBucket(List<Asset> gameCards, int requiredCount, List<Asset> assetsToMove) {
		// Identical Steam cards share ClassID (trade-lock state changes InstanceID)
		Dictionary<ulong, List<Asset>> byUniqueCard = new();
		foreach (Asset card in gameCards) {
			if (!byUniqueCard.TryGetValue(card.ClassID, out List<Asset>? list)) {
				list = [];
				byUniqueCard[card.ClassID] = list;
			}
			list.Add(card);
		}

		int fullSets = 0;
		if (byUniqueCard.Count >= requiredCount) {
			int minOwned = int.MaxValue;
			foreach (List<Asset> copies in byUniqueCard.Values) {
				int owned = 0;
				foreach (Asset asset in copies) {
					owned += (int)asset.Amount;
				}
				if (owned < minOwned) {
					minOwned = owned;
				}
			}

			fullSets = minOwned == int.MaxValue ? 0 : minOwned;
		}

		foreach (List<Asset> copies in byUniqueCard.Values) {
			int totalOwned = 0;
			foreach (Asset asset in copies) {
				totalOwned += (int)asset.Amount;
			}

			int surplusCount = totalOwned > fullSets ? totalOwned - fullSets : 0;
			if (surplusCount == 0) {
				continue;
			}

			// Keep untradable copies first; only move tradable surplus copies
			int remaining = surplusCount;
			foreach (Asset asset in copies) {
				if (remaining <= 0) {
					break;
				}
				if (!asset.Tradable) {
					continue;
				}

				assetsToMove.Add(asset);
				remaining -= (int)asset.Amount;
			}
		}

		return fullSets;
	}

	private static int CollectCompleteSetsForBucket(List<Asset> gameCards, int requiredCount, List<Asset> assetsToMove) {
		// Only tradable cards can form a movable complete set
		Dictionary<ulong, List<Asset>> byUniqueTradable = new();
		foreach (Asset card in gameCards) {
			if (!card.Tradable) {
				continue;
			}
			if (!byUniqueTradable.TryGetValue(card.ClassID, out List<Asset>? list)) {
				list = [];
				byUniqueTradable[card.ClassID] = list;
			}
			list.Add(card);
		}

		if (byUniqueTradable.Count < requiredCount) {
			return 0;
		}

		int minTradable = int.MaxValue;
		foreach (List<Asset> copies in byUniqueTradable.Values) {
			int owned = 0;
			foreach (Asset asset in copies) {
				owned += (int)asset.Amount;
			}
			if (owned < minTradable) {
				minTradable = owned;
			}
		}

		int setsToMove = minTradable == int.MaxValue ? 0 : minTradable;
		if (setsToMove <= 0) {
			return 0;
		}

		foreach (List<Asset> copies in byUniqueTradable.Values) {
			int remaining = setsToMove;
			foreach (Asset asset in copies) {
				if (remaining <= 0) {
					break;
				}

				assetsToMove.Add(asset);
				remaining -= (int)asset.Amount;
			}
		}

		return setsToMove;
	}

	private static async Task<(List<Asset>? Cards, string? Error)> FetchCardsAsync(Bot sourceBot, bool includeFoils, CancellationToken ct) {
		object webHandler = sourceBot.ArchiWebHandler;
		MethodInfo? method = FindPublicMethod(webHandler.GetType(), "GetInventoryAsync", requiredParam: null);
		if (method == null) {
			return (null, "GetInventoryAsync not found on ArchiWebHandler");
		}

		Dictionary<string, object?> named = new(StringComparer.OrdinalIgnoreCase) {
			["steamID"] = sourceBot.SteamID,
			["appID"] = Asset.SteamAppID,
			["contextID"] = Asset.SteamCommunityContextID,
			["cancellationToken"] = ct
		};

		if (method.Invoke(webHandler, BuildArgs(method.GetParameters(), named)) is not IAsyncEnumerable<Asset> stream) {
			return (null, "Unexpected return type from GetInventoryAsync");
		}

		List<Asset> cards = [];
		await foreach (Asset item in stream.ConfigureAwait(false)) {
			ct.ThrowIfCancellationRequested();

			bool isNormal = item.Type == EAssetType.TradingCard;
			bool isFoil = item.Type == EAssetType.FoilTradingCard;

			if (isNormal || (includeFoils && isFoil)) {
				cards.Add(item);
			}
		}

		return (cards, null);
	}

	private async Task<(int? Count, bool FetchedFromWeb)> GetRequiredCardCountAsync(Bot bot, uint appID, bool isFoil, CancellationToken ct) {
		string key = appID.ToString(CultureInfo.InvariantCulture) + ":" + (isFoil ? "1" : "0");
		if (SetSizeCache.TryGetValue(key, out int cached)) {
			return (cached, false);
		}

		await Task.Delay(FetchDelayMs, ct).ConfigureAwait(false);

		object webHandler = bot.ArchiWebHandler;
		MethodInfo? method = FindPublicMethod(webHandler.GetType(), "UrlGetToHtmlDocumentWithSession", requiredParam: null);
		if (method == null) {
			return (null, true);
		}

		string url = "https://steamcommunity.com/profiles/" +
		             bot.SteamID.ToString(CultureInfo.InvariantCulture) +
		             "/gamecards/" +
		             appID.ToString(CultureInfo.InvariantCulture) +
		             "/" + (isFoil ? "?border=1" : "");

		Dictionary<string, object?> named = new(StringComparer.OrdinalIgnoreCase) {
			["request"] = new Uri(url),
			["cancellationToken"] = ct
		};

		if (method.Invoke(webHandler, BuildArgs(method.GetParameters(), named)) is not Task task) {
			return (null, true);
		}

		await task.ConfigureAwait(false);
		object? response = task.GetType().GetProperty("Result")?.GetValue(task);
		if (response == null) {
			return (null, true);
		}

		using IDisposable? disposable = response as IDisposable;
		int count = CountSelectorMatches(response, ".badge_card_set_card");
		if (count > 0) {
			SetSizeCache[key] = count;
			return (count, true);
		}

		return (null, true);
	}

	private static async Task<string?> GetTradeTokenAsync(Bot targetBot, CancellationToken ct) {
		object? handler = targetBot.GetType().GetProperty("ArchiHandler")?.GetValue(targetBot);
		if (handler == null) {
			return null;
		}

		MethodInfo? method = FindPublicMethod(handler.GetType(), "GetTradeToken", requiredParam: null);
		if (method == null) {
			return null;
		}

		Dictionary<string, object?> named = new(StringComparer.OrdinalIgnoreCase) {
			["cancellationToken"] = ct
		};

		if (method.Invoke(handler, BuildArgs(method.GetParameters(), named)) is not Task<string?> task) {
			return null;
		}

		return await task.ConfigureAwait(false);
	}

	private static async Task<(bool Sent, int TotalOffers, HashSet<ulong>? MobileOfferIDs, string? Error)> SendTradeOfferAsync(
		Bot sourceBot,
		ulong targetSteamID,
		IReadOnlyCollection<Asset> itemsToGive,
		string? tradeToken,
		bool forcedSingleOffer,
		ushort itemsPerTrade,
		CancellationToken ct
	) {
		object webHandler = sourceBot.ArchiWebHandler;
		MethodInfo? method = FindPublicMethod(webHandler.GetType(), "SendTradeOffer", requiredParam: "itemsToGive");
		if (method == null) {
			return (false, 0, null, "SendTradeOffer not found on ArchiWebHandler");
		}

		Dictionary<string, object?> named = new(StringComparer.OrdinalIgnoreCase) {
			["steamID"] = targetSteamID,
			["itemsToGive"] = itemsToGive,
			["token"] = tradeToken,
			["forcedSingleOffer"] = forcedSingleOffer,
			["itemsPerTrade"] = itemsPerTrade,
			["cancellationToken"] = ct
		};

		if (method.Invoke(webHandler, BuildArgs(method.GetParameters(), named)) is not Task task) {
			return (false, 0, null, "Unexpected return type from SendTradeOffer");
		}

		await task.ConfigureAwait(false);
		object? tuple = task.GetType().GetProperty("Result")?.GetValue(task);
		if (tuple == null) {
			return (false, 0, null, "Empty SendTradeOffer result");
		}

		Type tupleType = tuple.GetType();
		bool sent = tupleType.GetField("Item1")?.GetValue(tuple) is true;
		FieldInfo? item3Field = tupleType.GetField("Item3");

		HashSet<ulong>? offerIDs;
		HashSet<ulong>? mobileIDs;
		if (item3Field != null) {
			offerIDs = tupleType.GetField("Item2")?.GetValue(tuple) as HashSet<ulong>;
			mobileIDs = item3Field.GetValue(tuple) as HashSet<ulong>;
		} else {
			offerIDs = null;
			mobileIDs = tupleType.GetField("Item2")?.GetValue(tuple) as HashSet<ulong>;
		}

		return (sent, offerIDs?.Count ?? 0, mobileIDs, null);
	}

	private static int CountSelectorMatches(object response, string cssSelector) {
		object? doc = response.GetType().GetProperty("Content")?.GetValue(response);
		if (doc == null) {
			return 0;
		}

		Type docType = doc.GetType();
		MethodInfo? queryMethod = docType.GetMethod("QuerySelectorAll", [typeof(string)]);
		if (queryMethod == null) {
			foreach (Type iface in docType.GetInterfaces()) {
				queryMethod = iface.GetMethod("QuerySelectorAll", [typeof(string)]);
				if (queryMethod != null) {
					break;
				}
			}
		}

		if (queryMethod?.Invoke(doc, [cssSelector]) is not IEnumerable matches) {
			return 0;
		}

		int count = 0;
		foreach (object? _ in matches) {
			count++;
		}

		return count;
	}

	private static async Task<(bool Ok, string Message)> ConfirmTradeOffersAsync(Bot sourceBot, HashSet<ulong> mobileTradeOfferIDs, CancellationToken ct) {
		MethodInfo? method = FindPublicMethod(sourceBot.Actions.GetType(), "HandleTwoFactorAuthenticationConfirmations", requiredParam: null);
		if (method == null) {
			return (false, "HandleTwoFactorAuthenticationConfirmations method not found");
		}

		ParameterInfo[] parameters = method.GetParameters();
		object? tradeEnumValue = null;
		foreach (ParameterInfo p in parameters) {
			if (string.Equals(p.Name, "acceptedType", StringComparison.OrdinalIgnoreCase)) {
				Type enumType = Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType;
				tradeEnumValue = Enum.Parse(enumType, "Trade");
				break;
			}
		}

		Dictionary<string, object?> named = new(StringComparer.OrdinalIgnoreCase) {
			["accept"] = true,
			["acceptedType"] = tradeEnumValue,
			["acceptedCreatorIDs"] = mobileTradeOfferIDs,
			["waitIfNeeded"] = true,
			["cancellationToken"] = ct
		};

		if (method.Invoke(sourceBot.Actions, BuildArgs(parameters, named)) is not Task task) {
			return (false, "Unexpected return type from HandleTwoFactorAuthenticationConfirmations");
		}

		await task.ConfigureAwait(false);
		object? tuple = task.GetType().GetProperty("Result")?.GetValue(task);
		if (tuple == null) {
			return (false, "Empty confirmation result");
		}

		Type tupleType = tuple.GetType();
		bool ok = tupleType.GetField("Item1")?.GetValue(tuple) is true;
		string msg = tupleType.GetField("Item3")?.GetValue(tuple) as string ?? string.Empty;
		return (ok, msg);
	}

	private static MethodInfo? FindPublicMethod(Type type, string name, string? requiredParam) {
		foreach (MethodInfo m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance)) {
			if (!string.Equals(m.Name, name, StringComparison.Ordinal)) {
				continue;
			}

			if (requiredParam == null) {
				return m;
			}

			foreach (ParameterInfo p in m.GetParameters()) {
				if (string.Equals(p.Name, requiredParam, StringComparison.OrdinalIgnoreCase)) {
					return m;
				}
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

	private static void AddAppIDsFromCsv(string csv, HashSet<uint> target) {
		foreach (string part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
			if (uint.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint appID)) {
				target.Add(appID);
			}
		}
	}

	private void LoadCache() {
		try {
			if (!File.Exists(CachePath)) {
				return;
			}

			ConcurrentDictionary<string, int> loaded = new();
			foreach (string raw in File.ReadAllText(CachePath).Split('\n')) {
				string line = raw.Trim();
				int sep = line.IndexOf('=', StringComparison.Ordinal);
				if (sep <= 0) {
					continue;
				}

				string key = line[..sep].Trim();
				if (int.TryParse(line[(sep + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) && count > 0) {
					loaded[key] = count;
				}
			}

			SetSizeCache = loaded;
		} catch (Exception e) {
			ASF.ArchiLogger.LogGenericException(e);
		}
	}

	private void SaveCache() {
		try {
			List<string> lines = [];
			foreach (KeyValuePair<string, int> kv in SetSizeCache) {
				lines.Add(kv.Key + "=" + kv.Value.ToString(CultureInfo.InvariantCulture));
			}

			string? dir = Path.GetDirectoryName(CachePath);
			if (!string.IsNullOrEmpty(dir)) {
				Directory.CreateDirectory(dir);
			}

			StringBuilder sb = new();
			foreach (string line in lines) {
				sb.Append(line).AppendLine();
			}

			string tmp = CachePath + ".tmp";
			File.WriteAllText(tmp, sb.ToString());
			if (File.Exists(CachePath)) {
				File.Delete(CachePath);
			}
			File.Move(tmp, CachePath);
		} catch (Exception e) {
			ASF.ArchiLogger.LogGenericException(e);
		}
	}
}