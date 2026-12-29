using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace InStSanity.Services.Instagram;

/// <summary>One slide of a post, as the web layer's <c>pictures[]</c> expects it.</summary>
public sealed class ResolvedMedia
{
	/// <summary>Best still image for the slide (a video's poster frame when it is a video).</summary>
	public string ImgUrl { get; init; } = string.Empty;

	/// <summary>Smaller image candidate for grid covers and video posters, when Instagram provides one.</summary>
	public string ThumbnailUrl { get; init; } = string.Empty;

	/// <summary>Same URL under the name the web layer reads first.</summary>
	public string RawUrl { get; init; } = string.Empty;

	public bool IsVideo { get; init; }

	/// <summary>Playable MP4 when the slide is a video; empty otherwise.</summary>
	public string VideoUrl { get; init; } = string.Empty;

	/// <summary>Where this slide was obtained: "direct" (Instagram) or "api" (save-free/Open Graph).</summary>
	public string Origin { get; init; } = string.Empty;

	/// <summary>True only when the resolver found a non-thumbnail photo candidate suitable for original-size saving.</summary>
	internal bool HasFullSizeImage { get; init; }
}

/// <summary>
/// A post resolved from Instagram, shaped exactly like the JSON the ported web layer
/// feeds into <c>applyPostSummaryData</c> / <c>applyResolvedPostData</c>.
/// </summary>
public sealed class ResolvedPost
{
	public bool Ok { get; init; }

	public string Shortcode { get; init; } = string.Empty;

	/// <summary>The post a slide belongs to (carousel children resolve to the parent code).</summary>
	public string ParentCode { get; init; } = string.Empty;

	public string Title { get; init; } = string.Empty;

	public string Caption { get; init; } = string.Empty;

	public string Owner { get; init; } = string.Empty;

	public string OwnerFull { get; init; } = string.Empty;

	/// <summary>Already formatted the way the UI prints it (<c>12.3k</c>); empty when unknown.</summary>
	public string Likes { get; init; } = string.Empty;

	/// <summary>Unix seconds; the web layer formats the relative age itself.</summary>
	/// <remarks>
	/// Settable rather than <c>init</c> for one reason: when the public page carries no
	/// date, the shortcode itself still encodes it, and filling it in after parsing is
	/// cheaper than rebuilding the object field by field.
	/// </remarks>
	public double? Timestamp { get; set; }

	public int PhotoCount { get; init; }

	public int VideoCount { get; init; }

	public string CoverUrl { get; init; } = string.Empty;

	/// <summary>Smaller cover candidate used only in the library grid.</summary>
	public string CoverThumbnailUrl { get; init; } = string.Empty;

	public bool CoverIsVideo { get; init; }

	public bool SummaryResolved { get; init; }

	public bool FullResolved { get; init; }

	/// <summary><c>direct</c> when the media came out of the page's own JSON, <c>api</c> for og-only.</summary>
	public string SourceKind { get; init; } = string.Empty;

	/// <summary>True when the browser session loaded this post because the anonymous lookup could not see it.</summary>
	public bool SessionResolved { get; set; }

	public IReadOnlyList<ResolvedMedia> Pictures { get; init; } = Array.Empty<ResolvedMedia>();
}

/// <summary>
/// Resolves an Instagram post URL into the metadata and media URLs the web layer needs.
/// </summary>
/// <remarks>
/// <para>
/// This is the missing half of the port: the imported <c>saved_posts.json</c> only contains
/// post URLs, so without a resolve every card has an empty <c>coverUrl</c> and the media
/// proxy is never asked for anything. The browser build scraped through third-party
/// proxies; here the request comes from the desktop process, so Instagram is fetched
/// directly (see <c>docs/hybrid-port-plan.md</c> §5).
/// </para>
/// <para>
/// One fetch fills both the summary (cover + counts) and the full carousel, so a post is
/// never downloaded twice. Results are cached in memory — the web layer also persists
/// everything it applied, so a restart normally only re-resolves what is still missing.
/// </para>
/// </remarks>
public sealed class InstagramResolver
{
	/// <summary>How long a failed one is remembered, so a dead post is not retried in a loop.</summary>
	static readonly TimeSpan FailureLifetime = TimeSpan.FromMinutes(10);

	/// <summary>The reason for a post Instagram says was removed.</summary>
	const string RemovedReason = "post_removed";

	/// <summary>
	/// True when Instagram said the post was removed. A removed post never comes back, so this
	/// answer stays until the cache is cleared instead of expiring like a normal failure.
	/// </summary>
	static bool IsRemovedReason(string? reason) =>
		string.Equals(reason, RemovedReason, StringComparison.Ordinal);

	/// <summary>
	/// One page fetch. Kept short on purpose: the grid gives a batch 16 s and an opened
	/// post 12 s, so a fetch that is going to fail has to fail inside that window.
	/// </summary>
	static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(7);

	static readonly Regex ShortcodeRegex = new(
		@"instagram\.com/(?:[A-Za-z0-9_.]+/)?(?:p|reel|reels|tv)/([A-Za-z0-9_-]+)",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

	static readonly Regex ContextJsonRegex = new(
		"\"contextJSON\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"",
		RegexOptions.CultureInvariant | RegexOptions.Compiled);

	static readonly Regex JsonScriptRegex = new(
		"<script[^>]*type=[\"']application/json[\"'][^>]*>([\\s\\S]*?)</script>",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

	static readonly Regex MetaRegex = new(
		"<meta[^>]+(?:property|name)=[\"'](?<key>[^\"']+)[\"'][^>]+content=[\"'](?<value>[^\"']*)[\"']",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

	static readonly Regex EmbeddedImageRegex = new(
		"<img[^>]+class=[\"'][^\"']*EmbeddedMediaImage[^\"']*[\"'][^>]+src=[\"'](?<src>[^\"']+)[\"']",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

	static readonly Regex UsernameTextRegex = new(
		"class=[\"']UsernameText[\"'][^>]*>\\s*@?(?<name>[^<]+)<",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

	static readonly Regex SeenAtRegex = new(
		"\"taken_at(?:_timestamp)?\"\\s*:\\s*(?<ts>\\d{9,12})",
		RegexOptions.CultureInvariant | RegexOptions.Compiled);

	/// <summary>Expiry stamp (hex unix seconds) that Instagram's CDN adds to signed media links.</summary>
	static readonly Regex MediaExpiryRegex = new(
		"[?&]oe=([0-9A-Fa-f]+)",
		RegexOptions.CultureInvariant | RegexOptions.Compiled);


	readonly InstagramHttp _http;
	readonly InstagramGate _gate;
	readonly ResolvedPostStore _store;
	readonly CacheSettingsStore _cacheSettings;
	readonly SaveFreeClient? _saveFree;
	readonly ILogger<InstagramResolver> _logger;
	readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);

	int _attempts;
	int _resolved;
	int _failed;
	string _lastFailure = string.Empty;

	/// <summary>Why the last resolve of a shortcode failed, for the UI's restricted cards.</summary>
	readonly ConcurrentDictionary<string, string> _failureReasons = new(StringComparer.OrdinalIgnoreCase);

	sealed class CacheEntry
	{
		public CacheEntry(ResolvedPost? post, DateTimeOffset savedAt, DateTimeOffset expires, string reason, bool needsSession, bool sessionResolved)
		{
			Post = post;
			SavedAt = savedAt;
			Expires = expires;
			Reason = reason;
			NeedsSession = needsSession;
			SessionResolved = sessionResolved;
		}

		public ResolvedPost? Post { get; }

		public DateTimeOffset SavedAt { get; }

		public DateTimeOffset Expires { get; }

		public string Reason { get; }

		/// <summary>True when the anonymous lookup hit a wall and the signed-in session could see it.</summary>
		public bool NeedsSession { get; }

		public bool SessionResolved { get; }
	}

	public InstagramResolver(
		InstagramHttp http,
		InstagramGate gate,
		ResolvedPostStore store,
		CacheSettingsStore cacheSettings,
		ILogger<InstagramResolver> logger,
		SaveFreeClient? saveFree = null)
	{
		_http = http;
		_gate = gate;
		_store = store;
		_cacheSettings = cacheSettings;
		_logger = logger;
		_saveFree = saveFree;
	}

	/// <summary>True while the entry is inside its expiry and the current storage time.</summary>
	bool IsEntryFresh(CacheEntry entry, DateTimeOffset now) =>
		IsRemovedEntry(entry) || _cacheSettings.IsFresh(entry.SavedAt, entry.Expires, now);

	/// <summary>True for a remembered "post removed" answer; it stays until the cache is cleared.</summary>
	static bool IsRemovedEntry(CacheEntry entry) =>
		entry.Post is null && IsRemovedReason(entry.Reason);

	/// <summary>Pulls the shortcode out of any Instagram post URL (p / reel / reels / tv).</summary>
	public static string? TryGetShortcode(string? url)
	{
		if (string.IsNullOrWhiteSpace(url))
		{
			return null;
		}

		var match = ShortcodeRegex.Match(url);
		return match.Success ? match.Groups[1].Value : null;
	}

	/// <summary>Current stop state, for <c>/__health</c> and <c>/api/instagram-status</c>.</summary>
	public InstagramGuardStatus GuardStatus => _gate.GetStatus(_http.HasInstagramSession, _http.RequestsSent, _http.RequestStats);

	/// <summary>Number of cached resolve files on disk.</summary>
	public int DiskCacheCount => _store.Count();

	/// <summary>Everything resolved in this run, for <c>/api/cached-posts</c> and health.</summary>
	public IReadOnlyDictionary<string, ResolvedPost> CachedPosts()
	{
		var now = DateTimeOffset.UtcNow;
		var result = new Dictionary<string, ResolvedPost>(StringComparer.OrdinalIgnoreCase);

		foreach (var pair in _cache)
		{
			if (pair.Value.Post is { Ok: true } post && IsEntryFresh(pair.Value, now))
			{
				post.SessionResolved = pair.Value.SessionResolved;
				result[pair.Key] = post;
			}
		}

		return result;
	}

	/// <summary>Everything resolved in this run or on disk, for the cached-posts fallback.</summary>
	public async Task<IReadOnlyDictionary<string, ResolvedPost>> CachedPostsAsync(CancellationToken cancellationToken)
	{
		var now = DateTimeOffset.UtcNow;
		var result = new Dictionary<string, ResolvedPost>(StringComparer.OrdinalIgnoreCase);
		foreach (var pair in _cache)
		{
			if (pair.Value.Post is { Ok: true } post && IsEntryFresh(pair.Value, now))
			{
				post.SessionResolved = pair.Value.SessionResolved;
				result[pair.Key] = post;
			}
		}

		foreach (var entry in await _store.ReadAllAsync(cancellationToken).ConfigureAwait(false))
		{
			if (entry.Post is { Ok: true } post && _cacheSettings.IsFresh(entry.SavedAt, entry.ExpiresAt, now) && post.Shortcode.Length > 0)
			{
				post.SessionResolved = entry.SessionResolved;
				result[post.Shortcode] = post;
			}
		}

		return result;
	}

	/// <summary>
	/// Discards the in-memory resolutions so the next request uses the current Instagram
	/// cookies. Called after a sign-in or sign-out transition.
	/// </summary>
	public void ClearCache()
	{
		_cache.Clear();
		_failureReasons.Clear();
		Volatile.Write(ref _lastFailure, string.Empty);
	}

	/// <summary>Fetch attempts since launch, including cache hits.</summary>
	public int Attempts => Volatile.Read(ref _attempts);

	/// <summary>Attempts that produced a post.</summary>
	public int Resolved => Volatile.Read(ref _resolved);

	/// <summary>Attempts that produced nothing (see <see cref="LastFailure"/> for why).</summary>
	public int Failed => Volatile.Read(ref _failed);

	/// <summary>
	/// Why the last attempt failed: <c>timeout</c>, <c>unreachable</c>, <c>http_403</c>,
	/// <c>login_wall</c>, <c>no_media</c>, <c>bad_url</c>, <c>paused</c>, <c>session_blocked</c>.
	/// Empty when nothing has failed. Surfaced on <c>/__health</c>.
	/// </summary>
	public string LastFailure => Volatile.Read(ref _lastFailure);

	/// <summary>Card-sized resolve that never uses the browser session.</summary>
	public Task<ResolvedPost?> ResolveSummaryAsync(string? url, CancellationToken cancellationToken) =>
		ResolveAsync(url, summaryOnly: true, allowSession: false, cancellationToken);

	/// <summary>Card-sized resolve; <paramref name="allowSession"/> is true only for an explicit retry.</summary>
	public Task<ResolvedPost?> ResolveSummaryAsync(string? url, bool allowSession, CancellationToken cancellationToken, bool forceRefresh = false) =>
		ResolveAsync(url, summaryOnly: true, allowSession, cancellationToken, forceRefresh);

	/// <summary>Full resolve without the browser session.</summary>
	public Task<ResolvedPost?> ResolveAsync(string? url, CancellationToken cancellationToken) =>
		ResolveAsync(url, summaryOnly: false, allowSession: false, cancellationToken);

	/// <summary>Full resolve for an opened or downloaded post; may use the session for restricted posts.</summary>
	public Task<ResolvedPost?> ResolveAsync(string? url, bool allowSession, CancellationToken cancellationToken, bool forceRefresh = false) =>
		ResolveAsync(url, summaryOnly: false, allowSession, cancellationToken, forceRefresh);

	/// <summary>Shortcode carried by a post URL, or "" (the API layer keys failure entries with it).</summary>
	public string ShortcodeFromUrl(string? url) => TryGetShortcode(url) ?? string.Empty;

	/// <summary>Why the last resolve of this URL failed (login_wall, paused, http_404, …), or null.</summary>
	public string? FailureReasonFor(string? url)
	{
		var shortcode = TryGetShortcode(url);
		return shortcode is not null && _failureReasons.TryGetValue(shortcode, out var reason)
			? reason
			: null;
	}

	/// <summary>
	/// Reads a resolved post from memory or disk without sending anything to Instagram.
	/// Only successful entries with fresh signed media links are returned, so a page can
	/// apply what it already knows. A cached post whose signed CDN link has expired is a
	/// miss: the caller resolves it again for playable photo and video URLs.
	/// </summary>
	public async Task<ResolvedPost?> GetCachedAsync(string? url, bool summaryOnly, CancellationToken cancellationToken)
	{
		var shortcode = TryGetShortcode(url);
		if (shortcode is null)
		{
			return null;
		}

		var now = DateTimeOffset.UtcNow;
		if (_cache.TryGetValue(shortcode, out var cached) && IsEntryFresh(cached, now))
		{
			if (cached.Post is { Ok: true } hit && !HasExpiredMediaUrl(hit, summaryOnly))
			{
				hit.SessionResolved = cached.SessionResolved;
				return hit;
			}

			return null;
		}

		var stored = await _store.ReadAsync(shortcode, cancellationToken).ConfigureAwait(false);
		if (stored is null)
		{
			return null;
		}

		_cache[shortcode] = new CacheEntry(
			stored.Post,
			stored.SavedAt,
			stored.ExpiresAt,
			stored.Reason,
			stored.NeedsSession,
			stored.SessionResolved);

		if (_cacheSettings.IsFresh(stored.SavedAt, stored.ExpiresAt, now) && stored.Post is { Ok: true } post && !HasExpiredMediaUrl(post, summaryOnly))
		{
			post.SessionResolved = stored.SessionResolved;
			return post;
		}

		return null;
	}

	/// <summary>
	/// "post_removed" when this post is remembered as removed, from memory or disk, without
	/// sending anything to Instagram. Lets a page show the removed card right after a restart.
	/// </summary>
	public async Task<string?> GetCachedFailureReasonAsync(string? url, CancellationToken cancellationToken)
	{
		var shortcode = TryGetShortcode(url);
		if (shortcode is null)
		{
			return null;
		}

		var now = DateTimeOffset.UtcNow;
		if (!_cache.TryGetValue(shortcode, out var entry))
		{
			var stored = await _store.ReadAsync(shortcode, cancellationToken).ConfigureAwait(false);
			if (stored is null)
			{
				return null;
			}

			entry = new CacheEntry(
				stored.Post,
				stored.SavedAt,
				stored.ExpiresAt,
				stored.Reason,
				stored.NeedsSession,
				stored.SessionResolved);
			_cache[shortcode] = entry;
		}

		return IsEntryFresh(entry, now) && IsRemovedEntry(entry) ? entry.Reason : null;
	}

	async Task<ResolvedPost?> ResolveAsync(
		string? url,
		bool summaryOnly,
		bool allowSession,
		CancellationToken cancellationToken,
		bool forceRefresh = false)
	{
		var shortcode = TryGetShortcode(url);
		if (shortcode is null)
		{
			return null;
		}

		var now = DateTimeOffset.UtcNow;
		var sessionAvailable = allowSession && _http.HasInstagramSession && !_gate.IsSessionBlocked;

		// Read the existing entry even when refreshing: it is the fallback if the refresh fails.
		CacheEntry? entry = null;
		if (_cache.TryGetValue(shortcode, out var cached))
		{
			entry = cached;
		}
		else
		{
			var stored = await _store.ReadAsync(shortcode, cancellationToken).ConfigureAwait(false);
			if (stored is not null)
			{
				entry = new CacheEntry(
					stored.Post,
					stored.SavedAt,
					stored.ExpiresAt,
					stored.Reason,
					stored.NeedsSession,
					stored.SessionResolved);
				_cache[shortcode] = entry;
			}
		}

		var previousPost = entry?.Post is { Ok: true } prior ? prior : null;

		// refresh=1 skips a cached post. A remembered removed answer stands for automatic
		// lookups, but an explicit open or retry with the signed-in session checks it again:
		// live restricted posts can look removed to the anonymous path.
		var recheckRemoved = entry is not null && IsRemovedEntry(entry) && sessionAvailable &&
			(forceRefresh || !summaryOnly);
		// An explicit open or signed-in retry re-asks a remembered wall failure even when
		// the session is not available, so the public post page check can run again.
		var retryWall = allowSession && entry is not null && entry.Post is null && IsWallReason(entry.Reason);
		if (entry is not null && IsEntryFresh(entry, now) && (!forceRefresh || IsRemovedEntry(entry)) && !recheckRemoved && !retryWall)
		{
			if (entry.Post is { Ok: true } cachedPost && (summaryOnly || cachedPost.FullResolved))
			{
				// A signed CDN link expires long before the metadata does. Treat an expired
				// link as a cache miss so the card gets a fresh URL instead of a broken image.
				if (!HasExpiredMediaUrl(cachedPost, summaryOnly))
				{
					cachedPost.SessionResolved = entry.SessionResolved;
					return cachedPost;
				}
			}

			// A remembered failure stands unless the browser session may now see this post.
			if (entry.Post is null or { Ok: false } && !(entry.NeedsSession && sessionAvailable))
			{
				if (entry.Reason.Length > 0)
				{
					_failureReasons[shortcode] = entry.Reason;
				}

				return null;
			}
		}

		Interlocked.Increment(ref _attempts);

		ResolvedPost? post = null;
		var reason = "exception";
		var needsSession = false;
		var usedSession = false;
		try
		{
			(post, reason, needsSession, usedSession) = await ResolveCoreAsync(
					shortcode,
					summaryOnly,
					allowSession,
					sessionAvailable,
					previousPost,
					cancellationToken)
				.ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Resolve failed for {Shortcode}", shortcode);
		}

		if (post is { Ok: true } && usedSession)
		{
			// The UI shows a "Your session" label when the signed-in session loaded a post.
			post.SessionResolved = true;
		}

		// An explicit open or retry rechecks a remembered removed post with the session.
		// When that check finds nothing but also does not prove the post is live, keep the
		// remembered removed card instead of replacing it with "No media found".
		if (recheckRemoved && post is null && reason != RemovedReason)
		{
			if (entry is not null && IsRemovedEntry(entry))
			{
				_failureReasons[shortcode] = RemovedReason;
				return null;
			}
		}

		if (post is null && previousPost is not null && !IsTransientFailure(reason))
		{
			// Keep what was already known when a refresh fails (for example an expired link
			// with no signed-in session). The old entry returns after a short retry delay.
			// A pause or rate limit is passed on instead, so the UI stops and shows it.
			previousPost.SessionResolved = entry?.SessionResolved ?? previousPost.SessionResolved;
			Interlocked.Increment(ref _resolved);
			_failureReasons.TryRemove(shortcode, out _);
			var keepSavedAt = DateTimeOffset.UtcNow;
			var keepUntil = keepSavedAt + FailureLifetime;
			var keep = new CacheEntry(previousPost, keepSavedAt, keepUntil, string.Empty, true, entry?.SessionResolved ?? false);
			_cache[shortcode] = keep;
			await _store.WriteAsync(
					shortcode,
					new StoredResolve
					{
						SavedAt = keepSavedAt,
						ExpiresAt = keepUntil,
						Post = previousPost,
						Reason = string.Empty,
						NeedsSession = true,
						SessionResolved = entry?.SessionResolved ?? false,
					},
					CancellationToken.None)
				.ConfigureAwait(false);
			return previousPost;
		}

		if (post is { Ok: true })
		{
			Interlocked.Increment(ref _resolved);
			if (summaryOnly && post.FullResolved)
			{
				// A full result from a card lookup also satisfies later open/download requests.
			}
		}
		else
		{
			Interlocked.Increment(ref _failed);
			Volatile.Write(ref _lastFailure, reason);
			_failureReasons[shortcode] = reason;
			_logger.LogInformation("Resolve failed for {Shortcode}: {Reason}", shortcode, reason);
		}

		var written = DateTimeOffset.UtcNow;
		var transient = IsTransientFailure(reason);
		DateTimeOffset expires;
		if (post is { Ok: true })
		{
			// The Cache settings page picks how long cached posts stay fresh; 0 keeps them
			// until the cache is cleared.
			expires = _cacheSettings.ExpiryFor(written) ?? DateTimeOffset.MaxValue;
			_failureReasons.TryRemove(shortcode, out _);
		}
		else
		{
			// A stop is not a fact about the post: do not remember it as a failed post.
			// A removed post is a fact that does not change: keep it until the cache is cleared.
			expires = transient ? written
				: IsRemovedReason(reason) ? DateTimeOffset.MaxValue
				: written + FailureLifetime;
		}

		_cache[shortcode] = new CacheEntry(post, written, expires, reason, needsSession, usedSession);

		if (!transient)
		{
			await _store.WriteAsync(
					shortcode,
					new StoredResolve
					{
						SavedAt = written,
						ExpiresAt = expires,
						Post = post,
						Reason = reason,
						NeedsSession = needsSession,
						SessionResolved = usedSession || post?.SessionResolved == true,
					},
					CancellationToken.None)
				.ConfigureAwait(false);
		}

		return post;
	}

	static bool IsTransientFailure(string reason) =>
		reason is "paused" or "session_blocked" or "rate_limited" or "challenge" or "blocked" or "unavailable";

	/// <summary>
	/// True when Instagram answered with its "page isn't available" page. A removed post
	/// lands here, so retrying the same URL cannot bring it back.
	/// </summary>
	static bool IsRemovedPage(string html)
	{
		// The captioned embed page for a removed post shows the EmbedBrokenMedia block
		// with "The link to this photo or video may be broken, or the post may have been removed."
		// The class name is the same in every language. Signed-in pages use the generic
		// "Sorry, this page isn't available" page with the apostrophe encoded in several ways.
		return html.Contains("EmbedBrokenMedia", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("link to this photo or video may be broken", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("post may have been removed", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("the link you followed may be broken", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("the link you followed may be invalid", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("page isn't available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("page isn&#x27;t available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("page isn&#39;t available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("page isn&apos;t available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("page isn&rsquo;t available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("page isn’t available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("page is not available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("page is no longer available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("page not found", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("page may have been removed", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("page may have been deleted", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("post has been removed", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("post was removed", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("post has been deleted", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("post was deleted", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("post is no longer available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("post isn't available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("post isn&#x27;t available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("post isn&#39;t available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("post isn&apos;t available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("post isn’t available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("post is not available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("post unavailable", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("this post is unavailable", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("this post is no longer available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("content isn't available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("content isn&#x27;t available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("content isn&#39;t available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("content isn&apos;t available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("content isn’t available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("content is not available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("content is no longer available", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("media not found", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("media_not_found", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("media has been removed", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("can't load this post", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("can’t load this post", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("couldn't load this post", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("couldn’t load this post", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("\"error_type\":\"not_found\"", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("\"error_type\":\"media_not_found\"", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("страница недоступна", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("страница была удалена", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("страница удалена", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("эта страница недоступна", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("публикация недоступна", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("запись удалена", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("публикация была удалена", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("материал не найден", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("ця сторінка недоступна", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("публікація недоступна", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("página no está disponible", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("página se haya eliminado", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("esta página no está disponible", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("la publicación no está disponible", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("página não está disponível", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("esta página não está disponível", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("page n'est pas disponible", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("cette page n'est pas disponible", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("page a peut-être été supprimée", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("seite ist leider nicht verfügbar", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("diese seite ist leider nicht verfügbar", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("seite wurde möglicherweise entfernt", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("pagina non è disponibile", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("questa pagina non è disponibile", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("strona jest niedostępna", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("ta strona jest niedostępna", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("bu sayfa kullanılamıyor", StringComparison.OrdinalIgnoreCase)
			|| html.Contains("bu gönderi kullanılamıyor", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>True when a signed CDN link in this post is expired (or expires within two minutes).</summary>
	static bool HasExpiredMediaUrl(ResolvedPost post, bool summaryOnly)
	{
		var limit = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120;
		static bool Expired(string url, long limit)
		{
			if (string.IsNullOrEmpty(url))
			{
				return false;
			}

			var match = MediaExpiryRegex.Match(url);
			if (!match.Success)
			{
				return false;
			}

			return long.TryParse(
					match.Groups[1].Value,
					NumberStyles.HexNumber,
					CultureInfo.InvariantCulture,
					out var seconds) &&
				seconds > 0 && seconds <= limit;
		}

		if (Expired(post.CoverUrl, limit) || Expired(post.CoverThumbnailUrl, limit))
		{
			return true;
		}

		if (summaryOnly)
		{
			return false;
		}

		foreach (var picture in post.Pictures)
		{
			if (Expired(picture.ImgUrl, limit) || Expired(picture.VideoUrl, limit))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// The alphabet Instagram writes media ids in.
	/// </summary>
	const string ShortcodeAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

	/// <summary>
	/// Turns a shortcode into the numeric media id Instagram's JSON API expects.
	/// The shortcode is the id written in base 64 with Instagram's own alphabet.
	/// </summary>
	static string? ShortcodeToMediaId(string shortcode)
	{
		if (shortcode.Length is 0 or > 20)
		{
			return null;
		}

		return ParseShortcode(shortcode)?.ToString(CultureInfo.InvariantCulture);
	}

	static BigInteger? ParseShortcode(string shortcode)
	{
		var id = BigInteger.Zero;
		foreach (var character in shortcode)
		{
			var index = ShortcodeAlphabet.IndexOf(character, StringComparison.Ordinal);
			if (index < 0)
			{
				return null;
			}

			id = (id * 64) + index;
		}

		return id;
	}

	/// <summary>
	/// When the post was created, recovered from the shortcode itself. Instagram puts
	/// the creation time in the media id's high bits, and the shortcode is that id in
	/// base 64 — so the date needs no request at all.
	/// </summary>
	/// <remarks>
	/// This is the same arithmetic as <c>shortcode_to_timestamp</c> in the original
	/// <c>server.py</c>. It is what keeps a card from claiming "8 days ago" for a post
	/// whose page no longer carries <c>taken_at</c>.
	/// </remarks>
	static double? ShortcodeTimestamp(string shortcode)
	{
		if (shortcode.Length < 10)
		{
			return null;
		}

		var id = ParseShortcode(shortcode.Length > 11 ? shortcode[..11] : shortcode);
		if (id is null)
		{
			return null;
		}

		var seconds = (double)((id.Value >> 23) + 1314220021721) / 1000.0;
		return seconds is > 1286323200 and < 2200000000 ? seconds : null;
	}

	/// <summary>Fills the date in when the page did not carry one.</summary>
	static ResolvedPost WithShortcodeTimestamp(ResolvedPost post, string shortcode)
	{
		if (post.Timestamp is null && ShortcodeTimestamp(shortcode) is { } seconds)
		{
			post.Timestamp = seconds;
		}

		return post;
	}

	/// <summary>
	/// Instagram's own media-info endpoint — pure JSON, no HTML to parse, and the lightest
	/// request available. Anonymous calls read it with the public client (no cookies); session
	/// calls read it with the browser session, which is the only layer that sees follower-only
	/// and age-restricted posts.
	/// </summary>
	async Task<(ResolvedPost? Post, string Reason)> FetchMediaInfoAsync(
		string shortcode,
		InstagramRequestKind kind,
		CancellationToken cancellationToken)
	{
		var mediaId = ShortcodeToMediaId(shortcode);
		if (mediaId is null)
		{
			return (null, "bad_url");
		}

		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(FetchTimeout);

		try
		{
			using var request = new HttpRequestMessage(
				HttpMethod.Get,
				$"https://i.instagram.com/api/v1/media/{mediaId}/info/");

			// The public web app id; sending it is what makes the endpoint answer JSON
			// instead of redirecting to the login page.
			request.Headers.TryAddWithoutValidation("X-IG-App-ID", "936619743392459");
			request.Headers.TryAddWithoutValidation("Accept", "*/*");
			request.Headers.Referrer = new Uri(InstagramHttp.InstagramOrigin);

			using var response = await _http.SendAsync(
					request,
					kind,
					InstagramLane.Metadata,
					HttpCompletionOption.ResponseContentRead,
					timeout.Token)
				.ConfigureAwait(false);

			var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
			_gate.InspectBody(kind, body);

			if (_gate.IsPaused)
			{
				return (null, "paused");
			}

			if (kind == InstagramRequestKind.Session && _gate.IsSessionBlocked)
			{
				return (null, "session_blocked");
			}

			if (!response.IsSuccessStatusCode)
			{
				var status = (int)response.StatusCode;
				if (kind == InstagramRequestKind.Anonymous && status is not 404)
				{
					_logger.LogDebug(
						"Media info: upstream {Status} for {Shortcode}",
						status,
						shortcode);
				}

				// Only a signed-in lookup can tell a deleted post from a restricted one.
				// Anonymous media-info 404/400 answers also happen for live restricted posts.
				// For the signed-in session both 404 and 400 mean the post is gone; the body
				// can be empty or in another language, so it is not required to match a phrase.
				if (kind == InstagramRequestKind.Session && (status == 404 || status == 400))
				{
					return (null, RemovedReason);
				}

				return (null, $"http_{status}");
			}

			if (!InstagramHttp.HasJsonValuePrefix(body))
			{
				var contentType = response.Content.Headers.ContentType?.MediaType ?? "unknown";
				_logger.LogDebug(
					"Media info returned non-JSON content ({ContentType}) for {Shortcode}",
					contentType,
					shortcode);
				return (null, kind == InstagramRequestKind.Session && IsRemovedPage(body) ? RemovedReason : "no_media");
			}

			var root = JsonNode.Parse(body);
			if (root is JsonObject payload &&
				payload["items"] is JsonArray items && items.Count > 0 && items[0] is JsonNode item)
			{
				var built = BuildFromMedia(item, shortcode);
				if (built is not null)
				{
					_http.RecordUsefulRequest(kind == InstagramRequestKind.Session
						? InstagramRequestCategory.Session
						: InstagramRequestCategory.MediaInfo);
					return (built, string.Empty);
				}
			}

			if (kind == InstagramRequestKind.Session && IsRemovedMediaMessage(body))
			{
				return (null, RemovedReason);
			}

			return (null, "no_media");
		}
		catch (InstagramPausedException ex)
		{
			return (null, ex.Code);
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			return (null, "timeout");
		}
		catch (HttpRequestException ex)
		{
			_logger.LogDebug(ex, "Media info ({Kind}) failed for {Shortcode}", kind, shortcode);
			return (null, "unreachable");
		}
		catch (JsonException)
		{
			return (null, "no_media");
		}
	}

	/// <summary>
	/// Anonymous lookup: one JSON request, then the captioned embed with the crawler identity
	/// when it refuses. No cookies, no parallel page fetches, no third party. Two requests at most.
	/// A card summary asks the captioned embed first (<paramref name="embedFirst"/>): that page
	/// answers "Post removed" in one request and also carries a live post's page JSON. The
	/// media-info JSON stays as the fallback.
	/// </summary>
	async Task<(ResolvedPost? Post, string Reason)> ResolveAnonymousAsync(
		string shortcode,
		bool allowHtmlFallback,
		bool embedFirst,
		CancellationToken cancellationToken)
	{
		var embedUrl = $"https://www.instagram.com/p/{shortcode}/embed/captioned/";
		ResolvedPost? embedPreview = null;
		string? embedReason = null;

		if (embedFirst)
		{
			var (firstHtml, firstReason) = await FetchHtmlAsync(
					embedUrl,
					InstagramHttp.BotUserAgent,
					InstagramRequestKind.Anonymous,
					cancellationToken)
				.ConfigureAwait(false);

			if (firstHtml is not null)
			{
				var parsed = ParseFromPageJson(firstHtml, shortcode) ?? ParseFromOpenGraph(firstHtml, shortcode);
				if (parsed is not null && string.Equals(parsed.SourceKind, "direct", StringComparison.Ordinal))
				{
					_http.RecordUsefulRequest(InstagramRequestCategory.CaptionedEmbed);
					return (WithShortcodeTimestamp(parsed, shortcode), string.Empty);
				}

				if (parsed is not null)
				{
					// Only an Open Graph cover: keep it as a last resort and let the media-info
					// JSON try first for the exact counts and slides.
					embedPreview = parsed;
				}
				else if (IsRemovedPage(firstHtml))
				{
					// The captioned embed shows this broken page for live restricted posts too,
					// so it is not proof on its own. The public post page tells them apart:
					// a removed post answers 404 or the same unavailable page, while a live
					// restricted post sends the login page.
					var publicVerdict = await PublicPostPageVerdictAsync(shortcode, cancellationToken).ConfigureAwait(false);
					if (publicVerdict == RemovedReason)
					{
						return (null, RemovedReason);
					}

					if (publicVerdict.Length > 0)
					{
						embedReason = publicVerdict;
					}
				}
			}
			else if (firstReason == RemovedReason)
			{
				// A 404 from the embed can also be a restricted answer; the public post page
				// confirms removal, otherwise keep it as a wall so an explicit open can ask
				// the session.
				var publicVerdict = await PublicPostPageVerdictAsync(shortcode, cancellationToken).ConfigureAwait(false);
				if (publicVerdict == RemovedReason)
				{
					return (null, RemovedReason);
				}

				embedReason = publicVerdict.Length > 0 ? publicVerdict : "http_404";
			}
			else if (firstReason == "session_blocked")
			{
				return (null, "session_blocked");
			}
			else if (firstReason is "paused" or "rate_limited" or "challenge" or "blocked" or "unavailable")
			{
				return (null, "paused");
			}
			else
			{
				embedReason = firstReason;
			}

			// The embed gave no usable post (a wall, a timeout or a preview only). Try the
			// media-info JSON next; the embed is not fetched a second time.
			allowHtmlFallback = false;
		}

		var (info, infoReason) = await FetchMediaInfoAsync(
				shortcode,
				InstagramRequestKind.Anonymous,
				cancellationToken)
			.ConfigureAwait(false);

		if (info is not null)
		{
			return (WithShortcodeTimestamp(info, shortcode), string.Empty);
		}

		if (infoReason is "paused" or "session_blocked" or "rate_limited" or "challenge" or "blocked" or "unavailable")
		{
			return (null, infoReason == "session_blocked" ? "session_blocked" : "paused");
		}

		if (embedPreview is not null)
		{
			_http.RecordUsefulRequest(InstagramRequestCategory.CaptionedEmbed);
			return (WithShortcodeTimestamp(embedPreview, shortcode), string.Empty);
		}

		if (!allowHtmlFallback)
		{
			// An explicit open can use the session next; skipping this extra page fetch
			// keeps the click fast and sends one fewer request.
			if (embedFirst)
			{
				if (embedReason is not null && (embedReason == "login_wall" || IsWallReason(embedReason)) && IsWallReason(infoReason))
				{
					return (null, embedReason);
				}
			}

			return (null, infoReason.Length > 0 ? infoReason : "no_media");
		}

		var (html, fetchReason) = await FetchHtmlAsync(
				embedUrl,
				InstagramHttp.BotUserAgent,
				InstagramRequestKind.Anonymous,
				cancellationToken)
			.ConfigureAwait(false);

		if (html is not null)
		{
			var direct = ParseFromPageJson(html, shortcode) ?? ParseFromOpenGraph(html, shortcode);
			if (direct is not null)
			{
				_http.RecordUsefulRequest(InstagramRequestCategory.CaptionedEmbed);
				return (WithShortcodeTimestamp(direct, shortcode), string.Empty);
			}

			// A broken embed page is not proof of removal: live restricted posts show it too.
			return (null, infoReason.Length > 0 ? infoReason : "no_media");
		}

		// Keep a wall or a network reason from the HTML fetch. When the HTML fetch failed
		// without a wall, keep the JSON wall reason: a timeout or an error on the embed
		// must not hide that the post asked for a session.
		var embedFetchReason = fetchReason == RemovedReason ? "http_404" : fetchReason;
		var reason = embedFetchReason is "paused" or "session_blocked" or "login_wall" or "http_404" or "bad_url"
			? embedFetchReason
			: IsWallReason(infoReason) ? infoReason
			: embedFetchReason.Length > 0 ? embedFetchReason : infoReason;

		return (null, reason);
	}

	/// <summary>Instagram's JSON answer for a deleted post (signed-in lookups only).</summary>
	static bool IsRemovedMediaMessage(string body) =>
		body.Contains("Media not found", StringComparison.OrdinalIgnoreCase) ||
		body.Contains("media_not_found", StringComparison.OrdinalIgnoreCase) ||
		body.Contains("Media has been removed", StringComparison.OrdinalIgnoreCase) ||
		body.Contains("\"error_type\":\"not_found\"", StringComparison.OrdinalIgnoreCase) ||
		body.Contains("\"error_type\":\"media_not_found\"", StringComparison.OrdinalIgnoreCase) ||
		body.Contains("content isn't available", StringComparison.OrdinalIgnoreCase) ||
		body.Contains("content is not available", StringComparison.OrdinalIgnoreCase) ||
		body.Contains("no longer available", StringComparison.OrdinalIgnoreCase) ||
		body.Contains("has been deleted", StringComparison.OrdinalIgnoreCase) ||
		body.Contains("was deleted", StringComparison.OrdinalIgnoreCase) ||
		body.Contains("has been removed", StringComparison.OrdinalIgnoreCase) ||
		body.Contains("was removed", StringComparison.OrdinalIgnoreCase) ||
		body.Contains("doesn't exist", StringComparison.OrdinalIgnoreCase) ||
		body.Contains("does not exist", StringComparison.OrdinalIgnoreCase) ||
		body.Contains("post unavailable", StringComparison.OrdinalIgnoreCase) ||
		body.Contains("publication introuvable", StringComparison.OrdinalIgnoreCase) ||
		body.Contains("medien nicht gefunden", StringComparison.OrdinalIgnoreCase);

	/// <summary>
	/// Fetches the public post page with the crawler identity and reports
	/// "post_removed" for a 404 or the "page isn't available" page, "login_wall" when
	/// Instagram sends the login page (a live restricted post), or "" when the page
	/// does not settle the question. The captioned embed shows its broken page for
	/// both removed and restricted posts, so this page breaks the tie.
	/// </summary>
	async Task<string> PublicPostPageVerdictAsync(string shortcode, CancellationToken cancellationToken)
	{
		var (html, reason) = await FetchHtmlAsync(
				$"https://www.instagram.com/p/{shortcode}/",
				InstagramHttp.BotUserAgent,
				InstagramRequestKind.Anonymous,
				cancellationToken)
			.ConfigureAwait(false);

		if (reason == RemovedReason || (html is not null && IsRemovedPage(html)))
		{
			return RemovedReason;
		}

		if (reason == "login_wall")
		{
			return "login_wall";
		}

		return string.Empty;
	}

	static bool IsRemovedConfirmationReason(string reason) =>
		reason is "post_removed" or "no_media" or "http_404" or "http_400" or "http_401" or "http_403"
			or "timeout" or "unreachable" or "";

	/// <summary>Why the anonymous path cannot see a post and a signed-in session may help.</summary>
	static bool IsWallReason(string reason) =>
		reason is "login_wall" or "http_401" or "http_403" or "http_404" or "http_400" or "no_media";

	/// <summary>
	/// Session lookup: the media-info JSON with the browser session, then the logged-in post
	/// page when the JSON stays empty. Used only for a post the anonymous path could not see.
	/// Any refusal stops the session path in the gate.
	/// </summary>
	async Task<(ResolvedPost? Post, string Reason)> ResolveWithSessionAsync(
		string shortcode,
		CancellationToken cancellationToken)
	{
		var (info, reason) = await FetchMediaInfoAsync(
				shortcode,
				InstagramRequestKind.Session,
				cancellationToken)
			.ConfigureAwait(false);

		if (info is not null)
		{
			return (WithShortcodeTimestamp(info, shortcode), string.Empty);
		}

		if (_gate.IsSessionBlocked)
		{
			return (null, "session_blocked");
		}

		if (IsTransientFailure(reason))
		{
			return (null, reason);
		}

		if (reason == "post_removed")
		{
			return (null, "post_removed");
		}

		// Restricted posts can leave the media-info JSON empty even for a signed-in
		// session. The logged-in post page carries the same post JSON, so read it there.
		var (pageHtml, pageReason) = await FetchHtmlAsync(
				$"https://www.instagram.com/p/{shortcode}/",
				null,
				InstagramRequestKind.Session,
				cancellationToken)
			.ConfigureAwait(false);

		if (_gate.IsSessionBlocked)
		{
			return (null, "session_blocked");
		}

		if (pageHtml is not null)
		{
			var pagePost = ParseFromPageJson(pageHtml, shortcode) ?? ParseFromOpenGraph(pageHtml, shortcode);
			if (pagePost is not null)
			{
				_http.RecordUsefulRequest(InstagramRequestCategory.Session);
				return (WithShortcodeTimestamp(pagePost, shortcode), string.Empty);
			}

			if (IsRemovedPage(pageHtml))
			{
				return (null, IsRemovedConfirmationReason(reason) ? RemovedReason : reason);
			}

			return (null, reason.Length > 0 ? reason : "no_media");
		}

		if (IsTransientFailure(pageReason))
		{
			return (null, pageReason);
		}

		if (pageReason == "post_removed" || pageReason == "http_404")
		{
			return (null, IsRemovedConfirmationReason(reason) ? RemovedReason : reason);
		}

		// The signed-in post page can redirect to the login page when the copied session
		// cookie is no longer valid. Ask the public post page in that case: a removed post
		// still answers with its unavailable page or 404, without any account.
		if (pageReason == "login_wall" && IsRemovedConfirmationReason(reason))
		{
			var publicVerdict = await PublicPostPageVerdictAsync(shortcode, cancellationToken).ConfigureAwait(false);
			if (publicVerdict == RemovedReason)
			{
				return (null, RemovedReason);
			}
		}

		return (null, reason.Length > 0 ? reason : pageReason);
	}

	/// <summary>
	/// One resolve: anonymous first, the session only for an explicit open, retry or download
	/// of a restricted post, and save-free.net only for an explicit request when Instagram
	/// gave nothing usable.
	/// </summary>
	async Task<(ResolvedPost? Post, string Reason, bool NeedsSession, bool UsedSession)> ResolveCoreAsync(
		string shortcode,
		bool summaryOnly,
		bool allowSession,
		bool sessionAvailable,
		ResolvedPost? cachedPost,
		CancellationToken cancellationToken)
	{
		// A partial cached summary already came from the anonymous path. An explicit open
		// with the session available asks the session once for the missing carousel slides
		// instead of repeating that anonymous lookup.
		if (!summaryOnly && cachedPost is not null && !cachedPost.FullResolved && sessionAvailable)
		{
			var (sessionPost, sessionReason) = await ResolveWithSessionAsync(shortcode, cancellationToken)
				.ConfigureAwait(false);
			if (sessionPost is not null)
			{
				return (sessionPost, string.Empty, false, true);
			}

			if (IsTransientFailure(sessionReason))
			{
				return (null, sessionReason, false, false);
			}

			return (cachedPost, string.Empty, true, false);
		}

		// An explicit retry of a restricted card (summary with session allowed) asks the
		// signed-in session first: the anonymous path already failed for this card, so
		// repeating it would only add requests and delay the answer.
		if (summaryOnly && allowSession && sessionAvailable)
		{
			var (sessionPost, sessionReason) = await ResolveWithSessionAsync(shortcode, cancellationToken)
				.ConfigureAwait(false);
			if (sessionPost is not null)
			{
				return (sessionPost, string.Empty, false, true);
			}

			if (IsTransientFailure(sessionReason))
			{
				return (null, sessionReason, false, false);
			}

			if (sessionReason == "post_removed")
			{
				return (null, "post_removed", false, false);
			}
		}

		var htmlFallback = !(allowSession && sessionAvailable && !summaryOnly);
		var (anonymous, anonymousReason) = await ResolveAnonymousAsync(shortcode, htmlFallback, summaryOnly, cancellationToken)
			.ConfigureAwait(false);

		if (anonymous is not null && (summaryOnly || anonymous.FullResolved))
		{
			return (anonymous, string.Empty, false, false);
		}

		// A wall is the only signal that lets the session path run for a given post. A timeout
		// or a missing network is not: retrying those with the session would turn normal failures
		// into account traffic.
		var needsSession = IsWallReason(anonymousReason);
		var trySession = sessionAvailable &&
			(needsSession || (anonymous is not null && !anonymous.FullResolved));

		if (trySession)
		{
			var (sessionPost, sessionReason) = await ResolveWithSessionAsync(shortcode, cancellationToken)
				.ConfigureAwait(false);
			if (sessionPost is not null)
			{
				return (sessionPost, string.Empty, false, true);
			}

			if (anonymous is null && IsTransientFailure(sessionReason))
			{
				return (null, sessionReason, needsSession, false);
			}

			if (anonymous is null && sessionReason == "post_removed")
			{
				return (null, "post_removed", needsSession, false);
			}
		}

		// save-free.net is the last resort for an explicit open or retry that Instagram
		// refused. A card retry may use it too: the user asked for that one post, and the
		// opened post already shows its photos through the same fallback.
		if (allowSession && _saveFree is not null &&
			(anonymous is null || !anonymous.FullResolved) &&
			!IsTransientFailure(anonymousReason) &&
			anonymousReason != "post_removed")
		{
			IReadOnlyList<ResolvedMedia> fallback = Array.Empty<ResolvedMedia>();
			try
			{
				fallback = await _saveFree.FetchAsync(shortcode, cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception ex)
			{
				_logger.LogInformation(ex, "save-free failed for {Shortcode}", shortcode);
			}

			if (fallback.Count > 0)
			{
				var directPictures = anonymous is not null &&
					string.Equals(anonymous.SourceKind, "direct", StringComparison.Ordinal)
					? anonymous.Pictures
					: null;
				var pictures = MergeSlides(directPictures, fallback);
				var hasDirect = pictures.Any(picture => string.Equals(picture.Origin, "direct", StringComparison.Ordinal));
				var hasApi = pictures.Any(picture => string.Equals(picture.Origin, "api", StringComparison.Ordinal));
				var sourceKind = hasDirect && hasApi ? "mixed" : hasDirect ? "direct" : "api";
				return (
					WithPictures(anonymous, shortcode, pictures, sourceKind),
					string.Empty,
					false,
					false);
			}
		}

		if (anonymous is not null)
		{
			return (anonymous, string.Empty, needsSession, false);
		}

		return (null, anonymousReason, needsSession, false);
	}

	/// <summary>
	/// Whether the direct result is too thin to return. A card only needs a cover; an
	/// opened post also needs every slide, and a playable URL for each video — this is the
	/// same test <c>server.py</c> made before reaching for a third party
	/// (<c>not full_resolved or any(is_v and not vid_u)</c>).
	/// </summary>
	static bool NeedsSaveFree(ResolvedPost? post, bool summaryOnly)
	{
		if (post is null)
		{
			return true;
		}

		if (summaryOnly)
		{
			return post.CoverUrl.Length == 0;
		}

		// Open Graph only carries the first slide, so a carousel resolved that way is
		// never the whole post; the page's own JSON is marked "direct".
		if (post.Pictures.Count == 0 ||
			!string.Equals(post.SourceKind, "direct", StringComparison.Ordinal))
		{
			return true;
		}

		return post.Pictures.Any(picture => picture.IsVideo && picture.VideoUrl.Length == 0);
	}

	/// <summary>
	/// Combines the page's own slides with the third party's. More slides wins (that is
	/// the carousel the page did not show), equal counts are merged slide by slide so a
	/// missing poster or a missing MP4 is filled in without losing what was already good.
	/// </summary>
	static IReadOnlyList<ResolvedMedia> MergeSlides(
		IReadOnlyList<ResolvedMedia>? direct,
		IReadOnlyList<ResolvedMedia> fallback)
	{
		if (direct is null || direct.Count == 0 || fallback.Count > direct.Count)
		{
			return fallback;
		}

		if (fallback.Count < direct.Count)
		{
			return direct;
		}

		var merged = new List<ResolvedMedia>(direct.Count);
		for (var index = 0; index < direct.Count; index++)
		{
			var page = direct[index];
			var other = fallback[index];
			var usePageImage = page.ImgUrl.Length > 0 &&
				(page.HasFullSizeImage || !other.HasFullSizeImage || other.ImgUrl.Length == 0);
			var image = usePageImage ? page.ImgUrl : other.ImgUrl;
			var hasFullSizeImage = usePageImage ? page.HasFullSizeImage : other.HasFullSizeImage;
			var video = page.VideoUrl.Length > 0 ? page.VideoUrl : other.VideoUrl;
			var thumbnail = page.ThumbnailUrl.Length > 0
				? page.ThumbnailUrl
				: (other.ThumbnailUrl.Length > 0 ? other.ThumbnailUrl : image);
			var origin = usePageImage ? page.Origin : other.Origin;
			// if image came from direct but video from fallback, the slide used both -> keep direct origin (mixed will be at post level)
			if (other.VideoUrl.Length > 0 && page.VideoUrl.Length == 0 && other.Origin == "api" && page.Origin == "direct" && other.IsVideo)
				origin = other.Origin; // video supplemented

			merged.Add(new ResolvedMedia
			{
				ImgUrl = image,
				ThumbnailUrl = thumbnail,
				RawUrl = image,
				IsVideo = page.IsVideo || other.IsVideo,
				VideoUrl = video,
				Origin = origin,
				HasFullSizeImage = hasFullSizeImage,
			});
		}

		return merged;
	}

	/// <summary>
	/// Rebuilds a post around a new slide list, keeping every piece of metadata the page
	/// did provide. With no <paramref name="post"/> the result is cover-and-counts only,
	/// which is still enough for a card.
	/// </summary>
	static ResolvedPost WithPictures(
		ResolvedPost? post,
		string shortcode,
		IReadOnlyList<ResolvedMedia> pictures,
		string sourceKind)
	{
		var cover = pictures.Count > 0 ? pictures[0] : null;
		var photoCount = pictures.Count(picture => !picture.IsVideo);
		var videoCount = pictures.Count(picture => picture.IsVideo);

		return new ResolvedPost
		{
			Ok = true,
			Shortcode = post?.Shortcode is { Length: > 0 } code ? code : shortcode,
			ParentCode = post?.ParentCode is { Length: > 0 } parent ? parent : shortcode,
			Title = post?.Title ?? string.Empty,
			Caption = post?.Caption ?? string.Empty,
			Owner = post?.Owner ?? string.Empty,
			OwnerFull = post?.OwnerFull ?? string.Empty,
			Likes = post?.Likes ?? string.Empty,
			Timestamp = post?.Timestamp ?? ShortcodeTimestamp(shortcode),
			PhotoCount = photoCount,
			VideoCount = videoCount,
			CoverUrl = cover?.ImgUrl ?? post?.CoverUrl ?? string.Empty,
			CoverThumbnailUrl = cover?.ThumbnailUrl is { Length: > 0 } thumbnail
				? thumbnail
				: (post?.CoverThumbnailUrl ?? cover?.ImgUrl ?? post?.CoverUrl ?? string.Empty),
			CoverIsVideo = cover?.IsVideo ?? post?.CoverIsVideo ?? false,
			SummaryResolved = true,
			FullResolved = pictures.Count > 0 &&
				pictures.All(picture => !picture.IsVideo || picture.VideoUrl.Length > 0),
			SourceKind = sourceKind,
			Pictures = pictures,
		};
	}

	async Task<(string? Html, string Reason)> FetchHtmlAsync(
		string url,
		string? userAgent,
		InstagramRequestKind kind,
		CancellationToken cancellationToken)
	{
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(FetchTimeout);

		Uri uri;
		try
		{
			uri = new Uri(url);
		}
		catch (UriFormatException)
		{
			return (null, "bad_url");
		}

		try
		{
			using var request = _http.CreatePageGet(uri, userAgent);

			using var response = await _http.SendAsync(
					request,
					kind,
					InstagramLane.Metadata,
					HttpCompletionOption.ResponseContentRead,
					timeout.Token)
				.ConfigureAwait(false);

			// Instagram answers blocked / logged-out scrapes with a redirect to the login
			// page; that is still a 200, so it has to be checked explicitly.
			var finalUrl = response.RequestMessage?.RequestUri?.AbsoluteUri ?? url;
			if (finalUrl.Contains("/accounts/login", StringComparison.OrdinalIgnoreCase) ||
				finalUrl.Contains("/challenge/", StringComparison.OrdinalIgnoreCase))
			{
				_logger.LogDebug("Resolve fetch: login wall for {Url}", url);
				return (null, "login_wall");
			}

			var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
			_gate.InspectBody(kind, body);

			if (_gate.IsPaused)
			{
				return (null, "paused");
			}

			if (kind == InstagramRequestKind.Session && _gate.IsSessionBlocked)
			{
				return (null, "session_blocked");
			}

			if (!response.IsSuccessStatusCode)
			{
				var status = (int)response.StatusCode;
				if (status == 404)
				{
					// FetchHtmlAsync only requests post pages and their captioned embed.
					// A missing page means the post was removed or the link is broken.
					return (null, "post_removed");
				}

				_logger.LogDebug(
					"Resolve fetch: upstream {Status} for {Url}",
					status,
					url);
				return (null, $"http_{status}");
			}

			return (body, string.Empty);
		}
		catch (InstagramPausedException ex)
		{
			return (null, ex.Code);
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			_logger.LogDebug("Resolve fetch timed out for {Url}", url);
			return (null, "timeout");
		}
		catch (HttpRequestException ex)
		{
			_logger.LogDebug(ex, "Resolve fetch failed for {Url}", url);
			return (null, "unreachable");
		}
	}

	/// <summary>
	/// Finds the requested post's identity anchor, then inspects only known media-holder
	/// fields below that anchor. Instagram can put the shortcode on a wrapper and the
	/// preview/carousel payload in a nested object; unrelated page JSON is never a source
	/// of slides.
	/// </summary>
	static ResolvedPost? ParseFromPageJson(string html, string shortcode)
	{
		var candidates = new List<string>();

		foreach (Match contextMatch in ContextJsonRegex.Matches(html))
		{
			var unescaped = UnescapeJsonString(contextMatch.Groups[1].Value);
			if (!string.IsNullOrEmpty(unescaped))
			{
				candidates.Add(unescaped);
			}
		}

		foreach (Match script in JsonScriptRegex.Matches(html))
		{
			var body = script.Groups[1].Value;
			if (body.Contains("shortcode_media", StringComparison.Ordinal) ||
				body.Contains("image_versions2", StringComparison.Ordinal) ||
				body.Contains("carousel_media", StringComparison.Ordinal) ||
				body.Contains("edge_sidecar_to_children", StringComparison.Ordinal) ||
				body.Contains("display_resources", StringComparison.Ordinal) ||
				body.Contains("display_url", StringComparison.Ordinal) ||
				body.Contains("display_uri", StringComparison.Ordinal) ||
				body.Contains("video_versions", StringComparison.Ordinal) ||
				body.Contains("thumbnail_src", StringComparison.Ordinal) ||
				body.Contains("__isXIGPolarisMedia", StringComparison.Ordinal))
			{
				candidates.Add(body);
			}
		}

		var roots = new List<JsonNode>();
		foreach (var candidate in candidates)
		{
			if (!InstagramHttp.HasJsonValuePrefix(candidate))
			{
				continue;
			}

			try
			{
				var root = JsonNode.Parse(candidate);
				if (root is not null)
				{
					roots.Add(root);
				}
			}
			catch (JsonException)
			{
				continue;
			}
		}

		var expectedMediaId = ShortcodeToMediaId(shortcode);
		// Search every JSON block for a target carousel before accepting any single
		// preview image; the first block may be only a lightweight preview.
		foreach (var root in roots)
		{
			var media = FindPostMediaNode(root, 0, shortcode, expectedMediaId, true, out var identityAnchor);
			if (media is null)
			{
				continue;
			}

			var built = BuildFromMedia(media, shortcode, identityAnchor);
			if (built is not null)
			{
				return built;
			}
		}

		foreach (var root in roots)
		{
			var media = FindPostMediaNode(root, 0, shortcode, expectedMediaId, false, out var identityAnchor);
			if (media is null)
			{
				continue;
			}

			var built = BuildFromMedia(media, shortcode, identityAnchor);
			if (built is not null)
			{
				return built;
			}
		}

		return null;
	}

	/// <summary>Searches page JSON for the post identity before considering any image fields.</summary>
	static JsonNode? FindPostMediaNode(
		JsonNode? node,
		int depth,
		string shortcode,
		string? expectedMediaId,
		bool preferCarousel,
		out JsonObject? identityAnchor)
	{
		identityAnchor = null;
		if (node is null || depth > 18)
		{
			return null;
		}

		if (node is JsonObject obj)
		{
			if (MatchesPostIdentity(obj, shortcode, expectedMediaId))
			{
				var scopedMedia = FindMediaPayloadWithinPost(obj, 0, preferCarousel, shortcode);
				if (scopedMedia is not null)
				{
					identityAnchor = obj;
					return scopedMedia;
				}
			}

			// This outer walk locates identity anchors only. Media extraction happens
			// separately and is restricted to recognized post/media-holder keys.
			foreach (var pair in obj)
			{
				var found = FindPostMediaNode(pair.Value, depth + 1, shortcode, expectedMediaId, preferCarousel, out var nestedIdentity);
				if (found is not null)
				{
					identityAnchor = nestedIdentity;
					return found;
				}
			}

			return null;
		}

		if (node is JsonArray array)
		{
			foreach (var item in array)
			{
				var found = FindPostMediaNode(item, depth + 1, shortcode, expectedMediaId, preferCarousel, out var nestedIdentity);
				if (found is not null)
				{
					identityAnchor = nestedIdentity;
					return found;
				}
			}
		}

		return null;
	}

	static bool MatchesPostIdentity(JsonObject obj, string shortcode, string? expectedMediaId)
	{
		var code = Text(obj["code"]);
		var embeddedShortcode = Text(obj["shortcode"]);
		var hasCode = !string.IsNullOrWhiteSpace(code);
		var hasEmbeddedShortcode = !string.IsNullOrWhiteSpace(embeddedShortcode);
		if (hasCode || hasEmbeddedShortcode)
		{
			// When both identity fields are present, both must agree. A conflicting
			// shortcode must not be rescued by another matching field or numeric id.
			return (!hasCode || string.Equals(code, shortcode, StringComparison.Ordinal)) &&
				(!hasEmbeddedShortcode || string.Equals(embeddedShortcode, shortcode, StringComparison.Ordinal));
		}

		if (string.IsNullOrEmpty(expectedMediaId))
		{
			return false;
		}

		var embeddedMediaId = ScalarText(obj["pk"]) ?? ScalarText(obj["id"]);
		return string.Equals(embeddedMediaId, expectedMediaId, StringComparison.Ordinal) ||
			embeddedMediaId?.StartsWith(expectedMediaId + "_", StringComparison.Ordinal) == true;
	}

	static bool HasConflictingShortcode(JsonObject obj, string shortcode)
	{
		var code = Text(obj["code"]);
		var embeddedShortcode = Text(obj["shortcode"]);
		return (!string.IsNullOrWhiteSpace(code) && !string.Equals(code, shortcode, StringComparison.Ordinal)) ||
			(!string.IsNullOrWhiteSpace(embeddedShortcode) && !string.Equals(embeddedShortcode, shortcode, StringComparison.Ordinal));
	}

	/// <summary>
	/// Chooses the media holder only within a post whose identity has already matched.
	/// It does not descend through owner, comment, or recommendation branches.
	/// </summary>
	static JsonNode? FindMediaPayloadWithinPost(JsonNode? node, int depth, bool preferCarousel, string shortcode)
	{
		if (node is null || depth > 12)
		{
			return null;
		}

		if (node is JsonObject obj)
		{
			if (depth > 0 && HasConflictingShortcode(obj, shortcode))
			{
				return null;
			}

			if (HasCarouselPayloadFields(obj))
			{
				return obj;
			}

			// Traverse only recognized post/media-holder keys; never follow owner,
			// comment, recommendation, or arbitrary page branches. Prefer a nested
			// holder over a wrapper's lone preview URL.
			foreach (var pair in obj)
			{
				if (!IsPostMediaContainerKey(pair.Key))
				{
					continue;
				}

				var found = FindMediaPayloadWithinPost(pair.Value, depth + 1, preferCarousel, shortcode);
				if (found is not null)
				{
					return found;
				}
			}

			return !preferCarousel && HasMediaPayloadFields(obj) ? obj : null;
		}

		if (node is JsonArray array)
		{
			foreach (var item in array)
			{
				var found = FindMediaPayloadWithinPost(item, depth + 1, preferCarousel, shortcode);
				if (found is not null)
				{
					return found;
				}
			}
		}

		return null;
	}

	static bool IsPostMediaContainerKey(string key) => key is
		"shortcode_media" or
		"xdt_shortcode_media" or
		"media" or
		"preview" or
		"preview_media" or
		"xdt_api__v1__media__shortcode__web_info" or
		"graphql" or
		"gql_data" or
		"data" or
		"node";

	static bool HasCarouselPayloadFields(JsonObject obj) =>
		obj["carousel_media"] is JsonArray carousel && carousel.Count > 0 ||
		obj["edge_sidecar_to_children"]?["edges"] is JsonArray edges && edges.Count > 0;

	static bool HasSingleMediaPayloadFields(JsonObject obj) =>
		obj.ContainsKey("image_versions2") ||
		obj.ContainsKey("display_url") ||
		obj.ContainsKey("display_uri") ||
		obj.ContainsKey("display_resources") ||
		obj.ContainsKey("video_url") ||
		obj.ContainsKey("video_versions") ||
		obj.ContainsKey("thumbnail_src");

	static bool HasMediaPayloadFields(JsonObject obj) =>
		HasCarouselPayloadFields(obj) || HasSingleMediaPayloadFields(obj);

	static JsonNode? FirstArrayItem(JsonNode? node) =>
		node is JsonArray array && array.Count > 0 ? array[0] : null;

	static ResolvedPost? BuildFromMedia(JsonNode media, string shortcode, JsonNode? identityAnchor = null)
	{
		var ownerNode = media["owner"] ?? media["user"] ?? identityAnchor?["owner"] ?? identityAnchor?["user"];
		var owner = Text(ownerNode?["username"]) ?? string.Empty;
		var ownerFull = Text(ownerNode?["full_name"]) ?? string.Empty;

		var caption = Text(media["caption"]?["text"]);
		if (string.IsNullOrEmpty(caption))
		{
			caption = Text(identityAnchor?["caption"]?["text"]);
		}

		if (string.IsNullOrEmpty(caption))
		{
			caption = Text(FirstArrayItem(media["edge_media_to_caption"]?["edges"])?["node"]?["text"])
				?? Text(FirstArrayItem(identityAnchor?["edge_media_to_caption"]?["edges"])?["node"]?["text"]);
		}

		caption ??= string.Empty;

		var likes = Integer(media["like_count"])
			?? Integer(media["edge_liked_by"]?["count"])
			?? Integer(media["edge_media_preview_like"]?["count"])
			?? Integer(identityAnchor?["like_count"])
			?? Integer(identityAnchor?["edge_liked_by"]?["count"])
			?? Integer(identityAnchor?["edge_media_preview_like"]?["count"]);

		var timestamp = Number(media["taken_at"]) ?? Number(media["taken_at_timestamp"])
			?? Number(identityAnchor?["taken_at"]) ?? Number(identityAnchor?["taken_at_timestamp"]);

		var slides = new List<JsonNode>();
		if (media["carousel_media"] is JsonArray carousel)
		{
			foreach (var slide in carousel)
			{
				if (slide is not null)
				{
					slides.Add(slide);
				}
			}
		}
		else if (media["edge_sidecar_to_children"]?["edges"] is JsonArray edges)
		{
			foreach (var edge in edges)
			{
				if (edge?["node"] is JsonNode slide)
				{
					slides.Add(slide);
				}
			}
		}

		if (slides.Count == 0)
		{
			slides.Add(media);
		}

		var pictures = new List<ResolvedMedia>();
		foreach (var slide in slides)
		{
			var image = PickImage(slide);
			var thumbnail = PickThumbnailImage(slide, image);
			var videoUrl = PickVideoUrl(slide);
			var isVideo = IsVideoSlide(slide) || videoUrl.Length > 0;

			if (image.Length == 0 && videoUrl.Length == 0)
			{
				continue;
			}

			pictures.Add(new ResolvedMedia
			{
				ImgUrl = image,
				ThumbnailUrl = thumbnail,
				RawUrl = image,
				IsVideo = isVideo,
				VideoUrl = videoUrl,
				Origin = "direct",
				HasFullSizeImage = HasFullSizeImageCandidate(slide),
			});
		}

		if (pictures.Count == 0)
		{
			return null;
		}

		var photoCount = pictures.Count(picture => !picture.IsVideo);
		var videoCount = pictures.Count(picture => picture.IsVideo);
		var cover = pictures[0];
		var allVideosPlayable = pictures.All(picture => !picture.IsVideo || picture.VideoUrl.Length > 0);

		return new ResolvedPost
		{
			Ok = true,
			Shortcode = shortcode,
			ParentCode = Text(media["code"]) ?? Text(media["shortcode"]) ??
				Text(identityAnchor?["code"]) ?? Text(identityAnchor?["shortcode"]) ?? shortcode,
			Title = FirstLine(caption),
			Caption = caption,
			Owner = owner,
			OwnerFull = ownerFull,
			Likes = FormatLikes(likes),
			Timestamp = timestamp,
			PhotoCount = photoCount,
			VideoCount = videoCount,
			CoverUrl = cover.ImgUrl,
			CoverThumbnailUrl = cover.ThumbnailUrl.Length > 0 ? cover.ThumbnailUrl : cover.ImgUrl,
			CoverIsVideo = cover.IsVideo,
			SummaryResolved = true,
			FullResolved = allVideosPlayable && pictures.Count > 0,
			SourceKind = "direct",
			Pictures = pictures,
		};
	}

	/// <summary>Last resort when the page carries no media JSON: the og: tags of the preview.</summary>
	static ResolvedPost? ParseFromOpenGraph(string html, string shortcode)
	{
		var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (Match match in MetaRegex.Matches(html))
		{
			var key = match.Groups["key"].Value.Trim().ToLowerInvariant();
			var value = Decode(match.Groups["value"].Value);
			if (key.Length > 0 && value.Length > 0)
			{
				meta.TryAdd(key, value);
			}
		}

		var cover = meta.TryGetValue("og:image", out var ogImage) ? ogImage : string.Empty;
		if (cover.Length == 0)
		{
			var embedded = EmbeddedImageRegex.Match(html);
			if (embedded.Success)
			{
				cover = Decode(embedded.Groups["src"].Value);
			}
		}

		if (cover.Length == 0)
		{
			return null;
		}

		var video = meta.TryGetValue("og:video", out var ogVideo) ? ogVideo : string.Empty;
		if (video.Length == 0 && meta.TryGetValue("og:video:secure_url", out var secureVideo))
		{
			video = secureVideo;
		}

		var owner = string.Empty;
		var username = UsernameTextRegex.Match(html);
		if (username.Success)
		{
			owner = Decode(username.Groups["name"].Value).Trim();
		}

		var title = meta.TryGetValue("og:title", out var ogTitle) ? ogTitle : string.Empty;
		var description = meta.TryGetValue("og:description", out var ogDescription) ? ogDescription : string.Empty;

		if (owner.Length == 0)
		{
			var fromDescription = Regex.Match(description, @"-\s*([A-Za-z0-9._]+)\s+on\s+");
			if (fromDescription.Success)
			{
				owner = fromDescription.Groups[1].Value;
			}
		}

		var likes = string.Empty;
		var likeMatch = Regex.Match(description, @"([\d,.]+[kKmM]?)\s+likes?");
		if (likeMatch.Success)
		{
			likes = likeMatch.Groups[1].Value.Replace(",", string.Empty, StringComparison.Ordinal);
		}

		// "Owner on Instagram: “caption”"
		var cleanTitle = title;
		var quoteStart = title.IndexOf('“');
		if (quoteStart < 0)
		{
			quoteStart = title.IndexOf('"');
		}

		if (quoteStart >= 0)
		{
			cleanTitle = title[(quoteStart + 1)..].TrimEnd('”', '"', ' ');
		}

		var isVideo = video.Length > 0 || meta.TryGetValue("og:type", out var ogType) &&
			ogType.Contains("video", StringComparison.OrdinalIgnoreCase);

		var seenAt = SeenAtRegex.Match(html);
		double? timestamp = null;
		if (seenAt.Success &&
			double.TryParse(seenAt.Groups["ts"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
		{
			timestamp = seconds;
		}

		var pictures = new List<ResolvedMedia>
		{
			new()
			{
				ImgUrl = cover,
				ThumbnailUrl = cover,
				RawUrl = cover,
				IsVideo = isVideo,
				VideoUrl = isVideo ? video : string.Empty,
				Origin = "api",
				HasFullSizeImage = false,
			},
		};

		return new ResolvedPost
		{
			Ok = true,
			Shortcode = shortcode,
			ParentCode = shortcode,
			Title = cleanTitle,
			Caption = cleanTitle,
			Owner = owner,
			OwnerFull = string.Empty,
			Likes = likes,
			Timestamp = timestamp,
			PhotoCount = isVideo ? 0 : 1,
			VideoCount = isVideo ? 1 : 0,
			CoverUrl = cover,
			CoverThumbnailUrl = cover,
			CoverIsVideo = isVideo,
			SummaryResolved = true,
			FullResolved = false,
			SourceKind = "api",
			Pictures = pictures,
		};
	}

	static string PickThumbnailImage(JsonNode slide, string fullImage)
	{
		var thumbnail = ThumbnailCandidate(slide["display_resources"], 480);
		if (thumbnail.Length > 0)
		{
			return thumbnail;
		}

		thumbnail = ThumbnailCandidate(slide["image_versions2"]?["candidates"], 480);
		if (thumbnail.Length > 0)
		{
			return thumbnail;
		}

		var fallbackThumbnail = Text(slide["thumbnail_src"]);
		if (string.IsNullOrWhiteSpace(fallbackThumbnail))
		{
			fallbackThumbnail = Text(slide["display_uri"]);
		}

		return string.IsNullOrWhiteSpace(fallbackThumbnail) ? fullImage : fallbackThumbnail;
	}

	static string ThumbnailCandidate(JsonNode? candidates, double maximumWidth)
	{
		if (candidates is not JsonArray array || array.Count == 0)
		{
			return string.Empty;
		}

		string bestUrl = string.Empty;
		double bestWidth = -1;
		string smallestUrl = string.Empty;
		double smallestWidth = double.MaxValue;
		foreach (var candidate in array)
		{
			var url = Text(candidate?["src"]);
			if (string.IsNullOrWhiteSpace(url))
			{
				url = Text(candidate?["url"]);
			}

			if (string.IsNullOrWhiteSpace(url))
			{
				continue;
			}

			var width = Number(candidate?["config_width"]) ?? Number(candidate?["width"]) ?? 0;
			if (width > 0 && width < smallestWidth)
			{
				smallestWidth = width;
				smallestUrl = url;
			}

			if (width > 0 && width <= maximumWidth && width > bestWidth)
			{
				bestWidth = width;
				bestUrl = url;
			}
		}

		return bestUrl.Length > 0 ? bestUrl : smallestUrl;
	}

	static bool HasFullSizeImageCandidate(JsonNode slide) =>
		!string.IsNullOrWhiteSpace(Text(slide["display_url"])) ||
		BestCandidate(slide["image_versions2"]?["candidates"]).Length > 0 ||
		BestCandidate(slide["display_resources"]).Length > 0 ||
		!string.IsNullOrWhiteSpace(Text(slide["display_uri"]));

	static string PickImage(JsonNode slide)
	{
		var direct = Text(slide["display_url"]);
		if (!string.IsNullOrEmpty(direct))
		{
			return direct;
		}

		var best = BestCandidate(slide["image_versions2"]?["candidates"]);
		if (best.Length > 0)
		{
			return best;
		}

		best = BestCandidate(slide["display_resources"]);
		if (best.Length > 0)
		{
			return best;
		}

		direct = Text(slide["display_uri"]);
		if (!string.IsNullOrEmpty(direct))
		{
			return direct;
		}

		return Text(slide["thumbnail_src"]) ?? string.Empty;
	}

	/// <summary>Picks the widest candidate — Instagram ships several sizes per slide.</summary>
	static string BestCandidate(JsonNode? candidates)
	{
		if (candidates is not JsonArray array || array.Count == 0)
		{
			return string.Empty;
		}

		var bestUrl = string.Empty;
		var bestWidth = -1.0;

		foreach (var candidate in array)
		{
			var url = Text(candidate?["url"]) ?? Text(candidate?["src"]);
			if (string.IsNullOrEmpty(url))
			{
				continue;
			}

			var width = Number(candidate?["width"]) ?? Number(candidate?["config_width"]) ?? 0;
			if (width > bestWidth)
			{
				bestWidth = width;
				bestUrl = url;
			}
		}

		return bestUrl;
	}

	static string PickVideoUrl(JsonNode slide)
	{
		var direct = Text(slide["video_url"]);
		if (!string.IsNullOrEmpty(direct))
		{
			return direct;
		}

		if (slide["video_versions"] is JsonArray versions && versions.Count > 0)
		{
			return Text(versions[0]?["url"]) ?? string.Empty;
		}

		return string.Empty;
	}

	static bool IsVideoSlide(JsonNode slide)
	{
		if (slide["is_video"] is JsonValue isVideo && isVideo.TryGetValue<bool>(out var flagged) && flagged)
		{
			return true;
		}

		var mediaType = Integer(slide["media_type"]);
		if (mediaType == 2)
		{
			return true;
		}

		return slide["video_versions"] is JsonArray versions && versions.Count > 0;
	}

	static string? ScalarText(JsonNode? node)
	{
		var text = Text(node);
		if (text is not null)
		{
			return text;
		}

		if (node is JsonValue value && value.TryGetValue<long>(out var number))
		{
			return number.ToString(CultureInfo.InvariantCulture);
		}

		return null;
	}

	static string? Text(JsonNode? node)
	{
		if (node is not JsonValue value)
		{
			return null;
		}

		if (value.TryGetValue<string>(out var text))
		{
			return Decode(text);
		}

		return null;
	}

	static int? Integer(JsonNode? node)
	{
		if (node is not JsonValue value)
		{
			return null;
		}

		if (value.TryGetValue<int>(out var number))
		{
			return number;
		}

		if (value.TryGetValue<long>(out var wide))
		{
			return wide is > int.MaxValue or < int.MinValue ? null : (int)wide;
		}

		return null;
	}

	static double? Number(JsonNode? node)
	{
		if (node is not JsonValue value)
		{
			return null;
		}

		if (value.TryGetValue<double>(out var number))
		{
			return number;
		}

		if (value.TryGetValue<long>(out var wide))
		{
			return wide;
		}

		return null;
	}

	/// <summary>Instagram counts read as <c>1.2k</c> in the UI; keep that formatting server-side.</summary>
	static string FormatLikes(int? likes)
	{
		if (likes is not int count)
		{
			return string.Empty;
		}

		if (count >= 1000000)
		{
			return (count / 1000000.0).ToString("0.0", CultureInfo.InvariantCulture)
				.Replace(".0", string.Empty, StringComparison.Ordinal) + "m";
		}

		if (count >= 1000)
		{
			return (count / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)
				.Replace(".0", string.Empty, StringComparison.Ordinal) + "k";
		}

		return count.ToString(CultureInfo.InvariantCulture);
	}

	static string FirstLine(string text)
	{
		foreach (var line in text.Split('\n'))
		{
			var trimmed = line.Trim();
			if (trimmed.Length > 0)
			{
				return trimmed;
			}
		}

		return string.Empty;
	}

	static string UnescapeJsonString(string raw)
	{
		try
		{
			return JsonSerializer.Deserialize<string>("\"" + raw + "\"") ?? string.Empty;
		}
		catch (JsonException)
		{
			return string.Empty;
		}
	}

	/// <summary>HTML entities appear in every og: tag; media URLs break if they are kept.</summary>
	static string Decode(string value)
	{
		if (value.IndexOf('&') < 0)
		{
			return value;
		}

		return value
			.Replace("&quot;", "\"", StringComparison.Ordinal)
			.Replace("&#x27;", "'", StringComparison.Ordinal)
			.Replace("&#39;", "'", StringComparison.Ordinal)
			.Replace("&lt;", "<", StringComparison.Ordinal)
			.Replace("&gt;", ">", StringComparison.Ordinal)
			.Replace("&amp;", "&", StringComparison.Ordinal);
	}
}
