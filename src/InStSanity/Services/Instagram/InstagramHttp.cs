using System.Collections.Concurrent;
using System.Net;

namespace InStSanity.Services.Instagram;

/// <summary>Why one Instagram request was sent; the top-bar tooltip shows one line per category.</summary>
public enum InstagramRequestCategory
{
	MediaInfo,
	CaptionedEmbed,
	Session,
	Thumbnail,
	MediaFile,
	Other,
}

/// <summary>Requests sent and useful ones (the request returned a post or a file) for one category.</summary>
public sealed record InstagramRequestCount(long Sent, long Useful);

/// <summary>Requests sent to one destination (Instagram, the Instagram CDN, or another host).</summary>
public sealed record InstagramRequestDestination(string Label, long Sent);

/// <summary>Request counts since the app started, per category and per destination, for the top-bar tooltip.</summary>
public sealed record InstagramRequestStats(
	long Total,
	InstagramRequestCount MediaInfo,
	InstagramRequestCount CaptionedEmbed,
	InstagramRequestCount Session,
	InstagramRequestCount Thumbnails,
	InstagramRequestCount MediaFiles,
	InstagramRequestCount Other,
	IReadOnlyList<InstagramRequestDestination> Destinations);

/// <summary>
/// The single owner of every HTTP connection the app makes to Instagram.
/// </summary>
/// <remarks>
/// <para>
/// There are three cookie-free/two-cookie designs here. <see cref="PublicClient"/> holds no
/// cookies: it carries every anonymous lookup, third-party call and CDN download, so nothing
/// about the signed-in account leaves the machine for normal work. <see cref="SessionClient"/>
/// reads the browser session copied out of the embedded Instagram login and is used only for a
/// post that the anonymous path could not see (follower-only or age-restricted) when the user
/// opens, downloads or retries it.
/// </para>
/// <para>
/// Every send goes through <see cref="InstagramGate"/>, which queues the request, adds the
/// random gap and applies the stop switch when Instagram warns the app.
/// </para>
/// </remarks>
public sealed class InstagramHttp
{
	public const string UserAgent =
		"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

	/// <summary>
	/// The user agent that talks to the public pages, and the reason covers work at all.
	/// </summary>
	/// <remarks>
	/// Instagram serves a login shell to a browser user agent and the real public page
	/// (with <c>og:</c> tags and the embedded JSON) to a link-preview crawler. The
	/// original Python backend relied on exactly this (<c>BOT_UAS</c> in <c>server.py</c>);
	/// with a Chrome UA every fetch lands on <c>/accounts/login</c> instead.
	/// </remarks>
	public const string BotUserAgent = "Twitterbot/1.0";

	/// <summary>Second crawler identity, for when the first one is throttled.</summary>
	public const string ShareBotUserAgent =
		"facebookexternalhit/1.1 (+http://www.facebook.com/externalhit_uatext.php)";

	public const string InstagramOrigin = "https://www.instagram.com/";

	public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

	readonly InstagramGate _gate;
	readonly HttpClient _manualRedirectsClient;
	readonly long[] _sentByCategory = new long[6];
	readonly long[] _usefulByCategory = new long[6];
	readonly ConcurrentDictionary<string, long> _sentByHost = new(StringComparer.OrdinalIgnoreCase);
	long _requestsSent;

	public InstagramHttp(InstagramGate gate)
	{
		_gate = gate;
		Cookies = new CookieContainer();

		var publicHandler = new HttpClientHandler
		{
			AutomaticDecompression = DecompressionMethods.All,
			UseCookies = false,
			AllowAutoRedirect = true,
			MaxAutomaticRedirections = 8,
		};

		var sessionHandler = new HttpClientHandler
		{
			AutomaticDecompression = DecompressionMethods.All,
			UseCookies = true,
			CookieContainer = Cookies,
			AllowAutoRedirect = true,
			MaxAutomaticRedirections = 8,
		};

		var manualRedirectHandler = new HttpClientHandler
		{
			AutomaticDecompression = DecompressionMethods.All,
			UseCookies = false,
			AllowAutoRedirect = false,
		};

		PublicClient = new HttpClient(publicHandler)
		{
			Timeout = DefaultTimeout,
		};

		SessionClient = new HttpClient(sessionHandler)
		{
			Timeout = DefaultTimeout,
		};

		_manualRedirectsClient = new HttpClient(manualRedirectHandler)
		{
			Timeout = DefaultTimeout,
		};

		foreach (var client in new[] { PublicClient, SessionClient, _manualRedirectsClient })
		{
			client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
			client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
		}
	}

	/// <summary>Cookie-free client for anonymous lookups, third-party calls and CDN downloads.</summary>
	public HttpClient PublicClient { get; }

	/// <summary>Client that carries the browser session. Only restricted posts use it.</summary>
	public HttpClient SessionClient { get; }

	public CookieContainer Cookies { get; }

	/// <summary>Requests sent to Instagram, its CDN, or a counted fallback service since the app started.</summary>
	public long RequestsSent => Interlocked.Read(ref _requestsSent);

	/// <summary>Requests sent and useful ones per category and destination since the app started.</summary>
	public InstagramRequestStats RequestStats
	{
		get
		{
			InstagramRequestCount Count(InstagramRequestCategory category) => new(
				Interlocked.Read(ref _sentByCategory[(int)category]),
				Interlocked.Read(ref _usefulByCategory[(int)category]));

			var destinations = _sentByHost
				.GroupBy(entry => DestinationLabel(entry.Key), StringComparer.OrdinalIgnoreCase)
				.Select(group => new InstagramRequestDestination(group.Key, group.Sum(entry => entry.Value)))
				.OrderByDescending(destination => destination.Sent)
				.ThenBy(destination => destination.Label, StringComparer.OrdinalIgnoreCase)
				.ToList();

			return new InstagramRequestStats(
				RequestsSent,
				Count(InstagramRequestCategory.MediaInfo),
				Count(InstagramRequestCategory.CaptionedEmbed),
				Count(InstagramRequestCategory.Session),
				Count(InstagramRequestCategory.Thumbnail),
				Count(InstagramRequestCategory.MediaFile),
				Count(InstagramRequestCategory.Other),
				destinations);
		}
	}

	/// <summary>Marks one sent request as useful: it returned a post instead of nothing.</summary>
	public void RecordUsefulRequest(InstagramRequestCategory category) =>
		Interlocked.Increment(ref _usefulByCategory[(int)category]);

	/// <summary>
	/// Sends one request through <see cref="InstagramGate"/>: waits for the lane slot and pacing
	/// gap, picks the client for <paramref name="kind"/>, and reads the response for warning
	/// signals. With <paramref name="manualRedirects"/> a cookie-free client that leaves
	/// redirects to the caller is used (the browser download queue checks each hop).
	/// </summary>
	public async Task<HttpResponseMessage> SendAsync(
		HttpRequestMessage request,
		InstagramRequestKind kind,
		InstagramLane lane,
		HttpCompletionOption completionOption,
		CancellationToken cancellationToken,
		bool manualRedirects = false,
		InstagramRequestCategory? category = null)
	{
		using var lease = await _gate.EnterAsync(lane, kind, cancellationToken).ConfigureAwait(false);
		var client = manualRedirects
			? _manualRedirectsClient
			: kind == InstagramRequestKind.Session ? SessionClient : PublicClient;
		var requestCategory = category ?? ClassifyRequest(request, kind, lane);
		Interlocked.Increment(ref _requestsSent);
		Interlocked.Increment(ref _sentByCategory[(int)requestCategory]);
		var host = request.RequestUri?.Host ?? string.Empty;
		_sentByHost.AddOrUpdate(host, 1, (_, count) => count + 1);
		HttpResponseMessage response;
		try
		{
			response = await client.SendAsync(request, completionOption, cancellationToken).ConfigureAwait(false);
		}
		catch (HttpRequestException)
		{
			throw;
		}

		if ((requestCategory is InstagramRequestCategory.Thumbnail or InstagramRequestCategory.MediaFile) &&
			response.IsSuccessStatusCode)
		{
			Interlocked.Increment(ref _usefulByCategory[(int)requestCategory]);
		}

		_gate.Observe(kind, lane, response);
		return response;
	}

	/// <summary>
	/// Sends one request to a service other than Instagram (save-free.net) and counts it in the
	/// request stats as Other. It does not use the Instagram gate: no pacing, no stop switch,
	/// and no Instagram warning check.
	/// </summary>
	public async Task<HttpResponseMessage> SendThirdPartyAsync(
		HttpRequestMessage request,
		HttpCompletionOption completionOption,
		CancellationToken cancellationToken)
	{
		var host = request.RequestUri?.Host ?? string.Empty;
		Interlocked.Increment(ref _requestsSent);
		Interlocked.Increment(ref _sentByCategory[(int)InstagramRequestCategory.Other]);
		_sentByHost.AddOrUpdate(host, 1, (_, count) => count + 1);
		return await PublicClient.SendAsync(request, completionOption, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>Puts one host under the tooltip destination label: Instagram, the Instagram CDN, or Other (host).</summary>
	static string DestinationLabel(string host)
	{
		var value = host.Trim().TrimEnd('.').ToLowerInvariant();
		if (value == "instagram.com" || value.EndsWith(".instagram.com", StringComparison.Ordinal))
		{
			return "Instagram (instagram.com)";
		}

		if (value == "cdninstagram.com" || value.EndsWith(".cdninstagram.com", StringComparison.Ordinal))
		{
			return "Instagram CDN (cdninstagram.com)";
		}

		if (value == "fbcdn.net" || value.EndsWith(".fbcdn.net", StringComparison.Ordinal))
		{
			return "Instagram CDN (fbcdn.net)";
		}

		return string.IsNullOrEmpty(value) ? "Other" : $"Other ({value})";
	}

	/// <summary>Picks the tooltip category from the request itself.</summary>
	static InstagramRequestCategory ClassifyRequest(HttpRequestMessage request, InstagramRequestKind kind, InstagramLane lane)
	{
		if (kind == InstagramRequestKind.Session)
		{
			return InstagramRequestCategory.Session;
		}

		if (lane == InstagramLane.Media)
		{
			return InstagramRequestCategory.MediaFile;
		}

		var path = request.RequestUri?.AbsolutePath ?? string.Empty;
		if (path.Contains("/embed/captioned", StringComparison.OrdinalIgnoreCase))
		{
			return InstagramRequestCategory.CaptionedEmbed;
		}

		if (path.Contains("/api/v1/media/", StringComparison.OrdinalIgnoreCase) &&
			path.EndsWith("/info/", StringComparison.OrdinalIgnoreCase))
		{
			return InstagramRequestCategory.MediaInfo;
		}

		return InstagramRequestCategory.Other;
	}

	/// <summary>
	/// Avoids feeding obvious HTML error/login pages to System.Text.Json. Instagram
	/// endpoints occasionally return a successful HTTP status with a redirected HTML page.
	/// </summary>
	internal static bool HasJsonValuePrefix(string? text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return false;
		}

		var span = text.AsSpan();
		var index = 0;
		while (index < span.Length && (char.IsWhiteSpace(span[index]) || span[index] == '\uFEFF'))
		{
			index++;
		}

		if (index >= span.Length)
		{
			return false;
		}

		var first = span[index];
		return (first is '{' or '[' or '"' or 't' or 'f' or 'n' or '-') ||
			(first >= '0' && first <= '9');
	}

	/// <summary>
	/// Builds a GET request carrying the headers Instagram's CDN expects for media.
	/// </summary>
	/// <param name="uri">Absolute media or page URL.</param>
	/// <param name="referer">Origin to report; Instagram's CDN rejects empty referers on some hosts.</param>
	public HttpRequestMessage CreateMediaGet(Uri uri, string? referer = InstagramOrigin, bool isVideo = false)
	{
		var request = new HttpRequestMessage(HttpMethod.Get, uri);

		if (referer is not null)
		{
			request.Headers.Referrer = new Uri(referer);
		}

		// Set per request rather than on the client: the resolver asks the same client
		// for HTML pages, and a default image Accept would follow those requests too.
		request.Headers.TryAddWithoutValidation(
			"Accept",
			isVideo ? "video/mp4,video/*,*/*;q=0.8" : "image/avif,image/webp,image/apng,image/svg+xml,image/*,*/*;q=0.8");
		request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", isVideo ? "video" : "image");
		request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "no-cors");
		request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");

		return request;
	}

	/// <summary>
	/// Builds a GET for an Instagram page (the captioned embed or the post page), asking
	/// for HTML the way a browser opened in an iframe would.
	/// </summary>
	public HttpRequestMessage CreatePageGet(Uri uri, string? userAgent = null)
	{
		var request = new HttpRequestMessage(HttpMethod.Get, uri);

		// A request-level User-Agent replaces the client default for this call only;
		// media still goes out as Chrome, which is what the CDN expects.
		if (userAgent is not null)
		{
			request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
		}

		request.Headers.Referrer = new Uri(InstagramOrigin);
		request.Headers.TryAddWithoutValidation(
			"Accept",
			"text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
		request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
		request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
		request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", userAgent is null ? "same-origin" : "none");
		request.Headers.TryAddWithoutValidation("Upgrade-Insecure-Requests", "1");

		return request;
	}

	/// <summary>True when the shared cookie jar carries an Instagram session (the user signed in on the Browser tab).</summary>
	public bool HasInstagramSession
	{
		get
		{
			try
			{
				foreach (Cookie cookie in Cookies.GetCookies(new Uri(InstagramOrigin)))
				{
					if (string.Equals(cookie.Name, "sessionid", StringComparison.Ordinal) &&
						!string.IsNullOrEmpty(cookie.Value))
					{
						return true;
					}
				}
			}
			catch (CookieException)
			{
				// malformed stored cookie: treat as signed out
			}

			return false;
		}
	}

	/// <summary>Merges cookies copied out of the embedded Instagram browser profile.</summary>
	public void ApplySessionCookies(IEnumerable<Cookie> cookies)
	{
		foreach (var cookie in cookies)
		{
			try
			{
				Cookies.Add(cookie);
			}
			catch (CookieException)
			{
				// skip malformed entries
			}
		}
	}

	/// <summary>Expires every Instagram cookie in the jar (Log Out).</summary>
	public void ClearInstagramCookies()
	{
		foreach (var host in new[] { "https://www.instagram.com/", "https://i.instagram.com/" })
		{
			try
			{
				foreach (Cookie cookie in Cookies.GetCookies(new Uri(host)))
				{
					cookie.Expired = true;
				}
			}
			catch (CookieException)
			{
				// ignored
			}
		}
	}
}
