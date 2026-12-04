using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ArchiSteamFarm.Core;
using ArchiSteamFarm.Helpers.Json;
using ArchiSteamFarm.Localization;
using ArchiSteamFarm.Plugins.Interfaces;
using ArchiSteamFarm.Steam;
using ArchiSteamFarm.Steam.Integration;
using ArchiSteamFarm.Storage;
using ArchiSteamFarm.Web.GitHub;
using ArchiSteamFarm.Web.GitHub.Data;
using ArchiSteamFarm.Web.Responses;
using JetBrains.Annotations;

namespace AutoClaimStickers;

[UsedImplicitly]
internal sealed partial class AutoClaimStickers : IASF, IGitHubPluginUpdates, IDisposable {
	public string Name => nameof(AutoClaimStickers);
	public string RepositoryName => "DevSplash/ASFAutoClaimStickers";
	public Version Version => typeof(AutoClaimStickers).Assembly.GetName().Version ?? throw new InvalidOperationException(nameof(Version));
	private static Uri SteamApiURL => new("https://api.steampowered.com");
	private static Uri RefererURL => new(ArchiWebHandler.SteamStoreURL, "/category/casual");
	private ushort Interval = 60 * 6;
	private ImmutableHashSet<string> Blacklist = [];
	private Timer? AutoClaimTimer;
	private static readonly SemaphoreSlim AutoClaimSemaphore = new(1, 1);
	private static readonly SemaphoreSlim BotSemaphore = new(3, 3);
	[GeneratedRegex(@"\[ASFMinimumVersion\]:(\d+\.\d+\.\d+\.\d+)")]
	private static partial Regex ASFMinimumVersionRegex();
	[GeneratedRegex(@"\[ASFMaximumVersion\]:(\d+\.\d+\.\d+\.\d+)")]
	private static partial Regex ASFMaximumVersionRegex();

	public Task OnLoaded(CancellationToken cancellationToken = default) {
		AutoClaimTimer = new(OnAutoClaimTimer);
		return Task.CompletedTask;
	}
	public Task OnASFInit(IReadOnlyDictionary<string, JsonElement>? additionalConfigProperties = null, CancellationToken cancellationToken = default) {
		if (AutoClaimTimer == null) {
			throw new InvalidOperationException(nameof(AutoClaimTimer));
		}
		if (additionalConfigProperties != null) {
			foreach ((string configProperty, JsonElement configValue) in additionalConfigProperties) {
				switch (configProperty) {
					case $"{nameof(AutoClaimStickers)}{nameof(Interval)}" when configValue.ValueKind == JsonValueKind.Number:
						if (configValue.TryGetUInt16(out ushort interval)) {
							lock (AutoClaimSemaphore) {
								Interval = interval;
							}
						}
						break;
					case $"{nameof(AutoClaimStickers)}{nameof(Blacklist)}" when configValue.ValueKind == JsonValueKind.Array:
						ImmutableHashSet<string>? blackList = null;
						try {
							blackList = [.. configValue.EnumerateArray().Select(item => item.GetString() ?? string.Empty).Where(item => !string.IsNullOrWhiteSpace(item))];
							lock (Blacklist) {
								Blacklist = blackList;
							}
						} catch (Exception) {
							ASF.ArchiLogger.LogGenericWarning($"Invalid config property: {configProperty}");
						}
						break;
					default:
						break;
				}
			}
		}
		lock (AutoClaimSemaphore) {
			if (Interval != 0) {
				AutoClaimTimer.Change(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(Interval));
			} else {
				AutoClaimTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
			}
		}
		return Task.CompletedTask;
	}
	private async Task AutoClaim() {
		if (!await AutoClaimSemaphore.WaitAsync(0).ConfigureAwait(false)) {
			ASF.ArchiLogger.LogGenericWarning($"[{nameof(AutoClaimStickers)}] AutoClaim task is already running!");
			return;
		}
		try {
			HashSet<Bot>? bots = Bot.GetBots("ASF");
			if (bots == null || bots.Count == 0) {
				ASF.ArchiLogger.LogGenericWarning($"[{nameof(AutoClaimStickers)}] Couldn't find any bot!");
				return;
			}
			List<Task> tasks = [];
			foreach (Bot bot in bots) {
				if (bot.IsConnectedAndLoggedOn) {
					lock (Blacklist) {
						if (Blacklist.Any(item => item.Equals(bot.BotName, StringComparison.OrdinalIgnoreCase))) {
							continue;
						}
					}
					tasks.Add(Task.Run(async () => {
						await BotSemaphore.WaitAsync().ConfigureAwait(false);
						try {
							await ClaimItemTask(bot).ConfigureAwait(false);
						} finally {
							BotSemaphore.Release();
						}
					}));
				} else {
					ASF.ArchiLogger.LogGenericWarning($"[{bot.BotName}] {Strings.BotNotConnected}");
				}
			}
			await Task.WhenAll([.. tasks]).ConfigureAwait(false);
		} finally {
			AutoClaimSemaphore.Release();
		}
	}
	private static async Task ClaimItemTask(Bot bot) {
		string? token = bot.AccessToken;
		if (string.IsNullOrWhiteSpace(token)) {
			ASF.ArchiLogger.LogGenericWarning($"[{bot.BotName}] Missing token.");
			return;
		}
		if (!await CanClaimItem(bot, token).ConfigureAwait(false)) {
			ASF.ArchiLogger.LogGenericInfo($"[{bot.BotName}] No reward to claim.");
			return;
		}
		(bool success, ClaimItemResponse? response) = await ClaimItem(bot, token).ConfigureAwait(false);
		if (success) {
			CommunityItem? rewardItemData = response!.RewardItem?.CommunityItemData;
			ASF.ArchiLogger.LogGenericInfo($"[{bot.BotName}] Claim success! ItemId: {response.CommunityItemId}{(rewardItemData == null ? "" : $"({rewardItemData.ItemName})")}");
		} else {
			ASF.ArchiLogger.LogGenericWarning($"[{bot.BotName}] Claim failed! Response: {response.ToJsonText()}");
		}
	}
	private static async Task<bool> CanClaimItem(Bot bot, string token) {
		Uri uri = new(SteamApiURL, $"/ISaleItemRewardsService/CanClaimItem/v1?access_token={token}");
		ObjectResponse<CanClaimItemData>? response = await bot.ArchiWebHandler.UrlGetToJsonObjectWithSession<CanClaimItemData>(uri, referer: RefererURL).ConfigureAwait(false);
		return response != null && response.StatusCode.IsSuccessCode() && (response.Content?.Response?.CanClaim ?? false);
	}
	private static async Task<(bool success, ClaimItemResponse? response)> ClaimItem(Bot bot, string token) {
		Uri uri = new(SteamApiURL, $"/ISaleItemRewardsService/ClaimItem/v1?access_token={token}");
		ObjectResponse<ClaimItemData>? response = await bot.ArchiWebHandler.UrlPostToJsonObjectWithSession<ClaimItemData>(uri, data: null, referer: RefererURL, session: EWebSessionFormat.None).ConfigureAwait(false);
		if (response == null || !response.StatusCode.IsSuccessCode()) {
			return (false, response?.Content?.Response);
		}
		ClaimItemData? result = response.Content;
		return (!string.IsNullOrWhiteSpace(result?.Response?.CommunityItemId), result?.Response);
	}
	private async void OnAutoClaimTimer(object? state = null) => await AutoClaim().ConfigureAwait(false);
	public async Task<Uri?> GetTargetReleaseURL(Version asfVersion, string asfVariant, bool asfUpdate, EUpdateChannel updateChannel, bool forced, CancellationToken cancellationToken = default) {
		ArgumentNullException.ThrowIfNull(asfVersion);
		ArgumentException.ThrowIfNullOrEmpty(asfVariant);
		if (!Enum.IsDefined(updateChannel)) {
			throw new InvalidEnumArgumentException(nameof(updateChannel), (int) updateChannel, typeof(EUpdateChannel));
		}
		if (string.IsNullOrEmpty(RepositoryName)) {
			ASF.ArchiLogger.LogGenericError(string.Format(CultureInfo.CurrentCulture, Strings.WarningFailedWithError, nameof(RepositoryName)));
			return null;
		}
		ImmutableList<ReleaseResponse>? releases = await GitHubService.GetReleases(RepositoryName, 100, cancellationToken).ConfigureAwait(false);
		if (releases == null) {
			return null;
		}
		foreach (ReleaseResponse release in releases) {
			if (updateChannel != EUpdateChannel.Stable || !release.IsPreRelease) {
				Version newVersion = new(release.Tag);
				if (!forced) {
					if (Version >= newVersion) {
						continue;
					}
					Match match = ASFMinimumVersionRegex().Match(release.MarkdownBody);
					if (!match.Success || match.Groups.Count != 2) {
						continue;
					}
					Version minimumVersion = new(match.Groups[1].Value);
					if (asfVersion < minimumVersion) {
						continue;
					}
					match = ASFMaximumVersionRegex().Match(release.MarkdownBody);
					if (match.Success && match.Groups.Count == 2) {
						Version maximumVersion = new(match.Groups[1].Value);
						if (asfVersion > maximumVersion) {
							continue;
						}
					}
				}
				if (release.Assets.Count == 0) {
					continue;
				}
				ReleaseAsset? asset = await ((IGitHubPluginUpdates) this).GetTargetReleaseAsset(asfVersion, asfVariant, newVersion, release.Assets, cancellationToken).ConfigureAwait(false);
				if ((asset == null) || !release.Assets.Contains(asset)) {
					continue;
				}
				ASF.ArchiLogger.LogGenericInfo(string.Format(CultureInfo.CurrentCulture, Strings.PluginUpdateFound, Name, Version, newVersion));
				return asset.DownloadURL;
			}
		}
		ASF.ArchiLogger.LogGenericInfo($"No update available for {Name} plugin");
		return null;
	}
	public void Dispose() => AutoClaimTimer?.Dispose();
}
