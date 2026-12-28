using System.Security.Cryptography;
using InStSanity.Services.Instagram;
using InStSanity.Services.WebHost;
using Microsoft.Extensions.Logging;

namespace InStSanity.Services.Api;

/// <summary>
/// Serves remote media through the app, so the web layer never talks to a third-party
/// image proxy.
/// </summary>
/// <remarks>
/// <para>
/// Two routes share this implementation, matching the contract the web layer calls:
/// <list type="bullet">
///   <item><description><c>/api/image?url=…</c> — inline cover/slide imagery.</description></item>
///   <item><description><c>/api/download-photo?url=…</c> — same payload as an attachment.</description></item>
/// </list>
/// </para>
/// <para>
/// Optional <c>&amp;w=16…1024</c> asks for a downscaled copy (grid thumbnails), which is
/// resized once and cached under the width-tagged key. A thumbnail request stores only the
/// resized copy in Thumbnails only mode; the full original is cached only when Stored media
/// is set to Thumbnails + Full media size. Responses carry an ETag and accept
/// byte ranges, so revisits answer <c>304</c>/<c>206</c> and video playback can seek; the
/// proxyed payload is content-addressed by URL, hence the long <c>immutable</c> caching.
/// </para>
/// <para>
/// Failures answer <c>502</c> with <c>{"ok":false,…}</c>; the web layer already has an
/// error path for exactly this (<c>handlePostImageError</c> → fallback artwork), so a
/// blocked or expired URL degrades the same way it did in the browser.
/// </para>
/// </remarks>
public sealed class MediaProxyEndpoint : IApiEndpoint
{
	const int MaxThumbnailWidth = 1024;

	readonly InstagramHttp _http;
	readonly MediaCache _cache;
	readonly CacheSettingsStore _settings;
	readonly ILogger _logger;
	readonly bool _asAttachment;

	public MediaProxyEndpoint(
		InstagramHttp http,
		MediaCache cache,
		CacheSettingsStore settings,
		ILogger<MediaProxyEndpoint> logger,
		string route,
		bool asAttachment = false)
	{
		_http = http;
		_cache = cache;
		_settings = settings;
		_logger = logger;
		_asAttachment = asAttachment;
		Route = route;
	}

	public string Route { get; }

	public async Task<HttpResponseInfo> HandleAsync(HttpRequestInfo request, CancellationToken cancellationToken)
	{
		if (request.Method is not ("GET" or "HEAD"))
		{
			return HttpResponseInfo.Error("method_not_allowed", 405);
		}

		var rawUrl = request.QueryValue("url");
		if (string.IsNullOrWhiteSpace(rawUrl))
		{
			return HttpResponseInfo.Error("missing 'url' query parameter", 400);
		}

		if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
			(uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
		{
			return HttpResponseInfo.Error("'url' must be an absolute http(s) URL", 400);
		}

		var width = 0;
		var rawWidth = request.QueryValue("w");
		if (rawWidth is not null)
		{
			if (!int.TryParse(rawWidth, out width) || width < 16 || width > MaxThumbnailWidth)
			{
				return HttpResponseInfo.Error($"'w' must be an integer between 16 and {MaxThumbnailWidth}", 400);
			}
		}

		var payload = await _cache.TryReadAsync(uri, width, cancellationToken).ConfigureAwait(false);

		if (payload is null)
		{
			// A thumbnail request can reuse a full file that is already in the cache.
			// A full file fetched from Instagram is stored beside the preview only in
			// Thumbnails + Full media size mode; Thumbnails only keeps just the resized copy.
			byte[]? original = width > 0
				? await _cache.TryReadAsync(uri, 0, cancellationToken).ConfigureAwait(false)
				: null;

			if (original is null)
			{
				try
				{
					// A video CDN link gets the video Accept/Sec-Fetch-Dest headers (the same
					// request the download service makes), and its body is read on a longer
					// timer than the 30 s client timeout, so a larger file is not cut off.
					var isVideo = LooksLikeVideo(uri);
					using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
					readTimeout.CancelAfter(isVideo ? TimeSpan.FromMinutes(4) : TimeSpan.FromSeconds(60));

					using var response = await _http.SendAsync(
							_http.CreateMediaGet(uri, isVideo: isVideo),
							InstagramRequestKind.Anonymous,
							InstagramLane.Media,
							isVideo ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
							cancellationToken,
							category: width > 0 ? InstagramRequestCategory.Thumbnail : InstagramRequestCategory.MediaFile)
						.ConfigureAwait(false);

					if (!response.IsSuccessStatusCode)
					{
						_logger.LogInformation(
							"Media proxy: upstream {Status} for {Url}",
							(int)response.StatusCode,
							uri);

						return HttpResponseInfo.Error($"upstream_status_{(int)response.StatusCode}", 502);
					}

					original = await response.Content.ReadAsByteArrayAsync(readTimeout.Token).ConfigureAwait(false);

					if (original.Length == 0)
					{
						return HttpResponseInfo.Error("upstream_empty_response", 502);
					}

					if (width > 0 && _settings.CacheFullMedia)
					{
						await _cache.WriteAsync(uri, 0, original, cancellationToken).ConfigureAwait(false);
					}
				}
				catch (InstagramPausedException)
				{
					return HttpResponseInfo.Error("instagram_paused", 502);
				}
				catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
				{
					_logger.LogWarning(ex, "Media proxy failed for {Url}", uri);
					return HttpResponseInfo.Error("upstream_unreachable", 502);
				}
			}

			if (original is null)
			{
				return HttpResponseInfo.Error("upstream_empty_response", 502);
			}

			if (width > 0)
			{
				var resized = await ImageResizer.TryResizeAsync(original, width).ConfigureAwait(false);
				payload = resized ?? original;

				// Cache what we serve (resized when possible, original otherwise) so the
				// next grid visit never repeats the decode.
				await _cache.WriteAsync(uri, width, payload, cancellationToken).ConfigureAwait(false);
			}
			else
			{
				payload = original;
				if (_settings.CacheFullMedia)
				{
					await _cache.WriteAsync(uri, 0, payload, cancellationToken).ConfigureAwait(false);
				}
			}
		}

		var contentType = MediaTypeDetector.Detect(payload, uri);
		var etag = "\"" + Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant()[..32] + "\"";

		var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
		{
			// The URL is content-addressed (signed CDN paths never get new bytes), so the
			// payload can be pinned; the ETag covers the rare forced revalidation.
			["Cache-Control"] = "public, max-age=31536000, immutable",
			["Accept-Ranges"] = "bytes",
			["ETag"] = etag,
		};

		if (_asAttachment)
		{
			headers["Content-Disposition"] = $"attachment; filename=\"{SuggestFileName(uri, payload)}\"";
		}

		if (string.Equals(request.Header("If-None-Match"), etag, StringComparison.Ordinal))
		{
			return HttpResponseInfo.Bytes(Array.Empty<byte>(), contentType, 304, headers);
		}

		if (LoopbackHost.TryParseRange(request.Header("Range"), payload.LongLength, out var start, out var end))
		{
			headers["Content-Range"] = $"bytes {start}-{end}/{payload.LongLength}";
			var slice = payload.AsSpan((int)start, (int)(end - start + 1)).ToArray();
			return HttpResponseInfo.Bytes(slice, contentType, 206, headers);
		}

		return HttpResponseInfo.Bytes(payload, contentType, 200, headers);
	}

	/// <summary>
	/// True when a CDN URL points at a video: an <c>.mp4</c> path, an <c>/o1/v/t</c>
	/// path, or an <c>efg</c> parameter whose base64 fragment names a video.
	/// </summary>
	static bool LooksLikeVideo(Uri uri)
	{
		var url = uri.AbsoluteUri;
		if (url.Contains(".mp4", StringComparison.OrdinalIgnoreCase) ||
			url.Contains("/o1/v/t", StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}

		if (!url.Contains("efg=", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}

		foreach (var marker in VideoEfgMarkers)
		{
			if (url.Contains(marker, StringComparison.Ordinal))
			{
				return true;
			}
		}

		return false;
	}

	static readonly string[] VideoEfgMarkers =
	{
		"dmlkZW8", "LnZpZGVv", "X3ZpZGVv", "Q0xJUFM", "IkNMSVBT",
	};

	/// <summary>Derives a sensible download name from the URL, falling back to the payload type.</summary>
	internal static string SuggestFileName(Uri uri, byte[] payload)
	{
		var name = Path.GetFileName(uri.AbsolutePath);
		var extension = Path.GetExtension(name);

		if (string.IsNullOrWhiteSpace(name) || extension.Length is < 2 or > 6)
		{
			return "instagram_media" + MediaTypeDetector.ExtensionFor(payload);
		}

		return name;
	}
}
