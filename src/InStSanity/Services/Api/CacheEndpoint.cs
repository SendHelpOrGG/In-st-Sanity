using System.Text.Json;
using InStSanity.Services.Instagram;
using InStSanity.Services.WebHost;

namespace InStSanity.Services.Api;

/// <summary>
/// <c>GET/POST /api/cache</c> — shows the post cache size, storage time and stored media type,
/// changes how long cached post records and cached media stay on disk, changes what media is
/// stored, and clears the cache on request.
/// </summary>
/// <remarks>
/// <c>GET</c> returns the current settings and the size of both cache folders after dropping
/// expired entries. <c>POST</c> takes <c>{"retentionDays":7}</c> (1…3650, or 0 to keep the
/// cache until it is cleared), <c>{"mediaMode":"thumbs"|"full"}</c>, or
/// <c>{"action":"clear"}</c>. The first <c>GET</c> after an upgrade from a version without
/// the media mode clears the old mixed media cache once; cached post details stay.
/// </remarks>
public sealed class CacheEndpoint : IApiEndpoint
{
	readonly CacheSettingsStore _settings;
	readonly ResolvedPostStore _resolvedStore;
	readonly MediaCache _mediaCache;
	readonly InstagramResolver _resolver;

	public CacheEndpoint(
		CacheSettingsStore settings,
		ResolvedPostStore resolvedStore,
		MediaCache mediaCache,
		InstagramResolver resolver)
	{
		_settings = settings;
		_resolvedStore = resolvedStore;
		_mediaCache = mediaCache;
		_resolver = resolver;
	}

	public string Route => "/api/cache";

	public async Task<HttpResponseInfo> HandleAsync(
		HttpRequestInfo request,
		CancellationToken cancellationToken)
	{
		if (request.Method is "GET" or "HEAD")
		{
			return await BuildStateAsync(cancellationToken).ConfigureAwait(false);
		}

		if (request.Method != "POST")
		{
			return HttpResponseInfo.Error("method_not_allowed", 405);
		}

		if (request.Body.Length == 0 || request.Body.Length > 4096)
		{
			return HttpResponseInfo.Error("invalid_request", 400);
		}

		try
		{
			using var document = JsonDocument.Parse(request.Body, new JsonDocumentOptions { MaxDepth = 8 });
			var root = document.RootElement;
			if (root.ValueKind != JsonValueKind.Object)
			{
				return HttpResponseInfo.Error("invalid_request", 400);
			}

			if (root.TryGetProperty("action", out var actionValue) &&
				actionValue.ValueKind == JsonValueKind.String &&
				string.Equals(actionValue.GetString(), "clear", StringComparison.OrdinalIgnoreCase))
			{
				_resolver.ClearCache();
				_resolvedStore.Clear();
				_mediaCache.Clear();
				return await BuildStateAsync(cancellationToken).ConfigureAwait(false);
			}

			if (root.TryGetProperty("mediaMode", out var modeValue) &&
				modeValue.ValueKind == JsonValueKind.String)
			{
				var wasFull = _settings.CacheFullMedia;
				if (!_settings.TrySetMediaMode(modeValue.GetString()))
				{
					return HttpResponseInfo.Error("invalid_media_mode", 400);
				}

				// Old full files cannot be told apart from previews on disk, so switching to
				// Thumbnails only drops the cached media. Resolved post records stay.
				if (wasFull && !_settings.CacheFullMedia)
				{
					_mediaCache.Clear();
				}

				return await BuildStateAsync(cancellationToken).ConfigureAwait(false);
			}

			if (root.TryGetProperty("retentionDays", out var daysValue) &&
				daysValue.ValueKind == JsonValueKind.Number &&
				daysValue.TryGetInt32(out var days))
			{
				if (!_settings.TrySetRetentionDays(days))
				{
					return HttpResponseInfo.Error("invalid_retention", 400);
				}

				// Apply the new storage time at once: the in-memory entries are dropped and
				// anything now older than the window leaves the disk.
				_resolver.ClearCache();
				await _resolvedStore.PurgeExpiredAsync(cancellationToken).ConfigureAwait(false);
				_mediaCache.PurgeExpired();
				return await BuildStateAsync(cancellationToken).ConfigureAwait(false);
			}

			return HttpResponseInfo.Error("invalid_request", 400);
		}
		catch (JsonException)
		{
			return HttpResponseInfo.Error("invalid_request", 400);
		}
	}

	async Task<HttpResponseInfo> BuildStateAsync(CancellationToken cancellationToken)
	{
		if (_settings.LegacyMediaCleanupPending)
		{
			// Versions before 2.159 stored the full-size original beside every cached preview.
			// Drop that mixed media cache once; cached post details stay.
			_mediaCache.Clear();
			_settings.MarkLegacyMediaCleaned();
		}

		await _resolvedStore.PurgeExpiredAsync(cancellationToken).ConfigureAwait(false);
		_mediaCache.PurgeExpired();

		var resolvedCount = _resolvedStore.Count();
		var resolvedBytes = _resolvedStore.TotalBytes();
		var mediaCount = _mediaCache.Count();
		var mediaBytes = _mediaCache.TotalBytes();

		return HttpResponseInfo.Json(new
		{
			ok = true,
			retentionDays = _settings.RetentionDays,
			defaultRetentionDays = CacheSettingsStore.DefaultRetentionDays,
			options = CacheSettingsStore.RetentionDayOptions,
			mediaMode = _settings.MediaMode,
			defaultMediaMode = CacheSettingsStore.MediaThumbsOnly,
			mediaModeOptions = CacheSettingsStore.MediaModeOptions,
			resolvedCount,
			resolvedBytes,
			mediaCount,
			mediaBytes,
			totalCount = resolvedCount + mediaCount,
			totalBytes = resolvedBytes + mediaBytes,
		});
	}
}
