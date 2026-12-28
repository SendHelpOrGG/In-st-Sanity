using InStSanity.Services.Instagram;
using InStSanity.Services.WebHost;

namespace InStSanity.Services.Api;

/// <summary>
/// Projects a resolved post into the summary shape the web layer's
/// <c>applyPostSummaryData</c> reads (no slide list — that is what a card needs).
/// </summary>
static class ResolveJson
{
	public static object Summarize(ResolvedPost post) => new
	{
		ok = true,
		shortcode = post.Shortcode,
		parentCode = post.ParentCode,
		title = post.Title,
		caption = post.Caption,
		owner = post.Owner,
		ownerFull = post.OwnerFull,
		likes = post.Likes,
		timestamp = post.Timestamp,
		photoCount = post.PhotoCount,
		videoCount = post.VideoCount,
		coverUrl = post.CoverUrl,
		coverThumbnailUrl = post.CoverThumbnailUrl,
		coverIsVideo = post.CoverIsVideo,
		summaryOnly = true,
		summaryResolved = post.SummaryResolved,
		fullResolved = post.FullResolved,
		sourceKind = post.SourceKind,
		sessionResolved = post.SessionResolved,
	};
}

/// <summary>
/// <c>GET /api/resolve-post?url=…</c> — one post, summary or full carousel.
/// </summary>
/// <remarks>
/// Answers <c>200 {"ok":false}</c> when Instagram cannot be read, rather than a 5xx: the
/// web layer treats a non-2xx as "backend down" and backs off for minutes, but a single
/// unreachable post is a normal outcome, not an outage.
/// </remarks>
public sealed class ResolvePostEndpoint : IApiEndpoint
{
	readonly InstagramResolver _resolver;
	readonly Services.Browser.InstagramBrowserWindowService _browserWindow;

	public ResolvePostEndpoint(InstagramResolver resolver, Services.Browser.InstagramBrowserWindowService browserWindow)
	{
		_resolver = resolver;
		_browserWindow = browserWindow;
	}

	public string Route => "/api/resolve-post";

	public async Task<HttpResponseInfo> HandleAsync(HttpRequestInfo request, CancellationToken cancellationToken)
	{
		if (request.Method is not ("GET" or "HEAD"))
		{
			return HttpResponseInfo.Error("method_not_allowed", 405);
		}

		var url = request.QueryValue("url");
		if (string.IsNullOrWhiteSpace(url))
		{
			return HttpResponseInfo.Error("missing 'url' query parameter", 400);
		}

		var summary = string.Equals(request.QueryValue("summary"), "1", StringComparison.Ordinal);

		// refresh=1 skips a cached successful result. It is used when an image that was
		// already known fails to load (usually an expired CDN link).
		var refresh = string.Equals(request.QueryValue("refresh"), "1", StringComparison.Ordinal);

		// The browser session is used only for a post the user opened, downloaded or retried.
		// A summary retry from a card's Retry button asks for it explicitly with session=1;
		// automatic and background lookups stay anonymous. anonymous=1 forces cookie-free
		// lookups even for a full resolve (silent page downloading uses it).
		var anonymousOnly = string.Equals(request.QueryValue("anonymous"), "1", StringComparison.Ordinal);
		var allowSession = !anonymousOnly && (!summary || string.Equals(request.QueryValue("session"), "1", StringComparison.Ordinal));

		// A cached full post opens at once: no cookie sync, no network request.
		if (!refresh)
		{
			var cached = await _resolver.GetCachedAsync(url, summary, cancellationToken).ConfigureAwait(false);
			if (cached is { Ok: true } && (summary || cached.FullResolved))
			{
				return HttpResponseInfo.Json(summary ? ResolveJson.Summarize(cached) : cached);
			}
		}

		if (allowSession)
		{
			await _browserWindow.EnsureSessionCookiesAsync().ConfigureAwait(false);
		}

		var post = summary
			? await _resolver.ResolveSummaryAsync(url, allowSession, cancellationToken, refresh).ConfigureAwait(false)
			: await _resolver.ResolveAsync(url, allowSession, cancellationToken, refresh).ConfigureAwait(false);

		if (post is null)
		{
			return HttpResponseInfo.Json(new
			{
				ok = false,
				error = "unresolved",
				url,
				reason = _resolver.FailureReasonFor(url) ?? "unresolved",
			});
		}

		return HttpResponseInfo.Json(summary ? ResolveJson.Summarize(post) : post);
	}
}

/// <summary>
/// <c>GET /api/resolve-batch?urls=a,b,c</c> — the call the card grid makes for a page of
/// posts, and the one whose failure used to print "server unreachable".
/// </summary>
/// <remarks>
/// Anonymous only: a page/batch lookup never carries the browser session. The response is
/// bounded by <see cref="Deadline"/> so a slow post never outlives its caller.
/// </remarks>
public sealed class ResolveBatchEndpoint : IApiEndpoint
{
	/// <summary>The grid sends at most 10; a little headroom keeps one slow post from stalling a page.</summary>
	const int MaxUrls = 12;

	/// <summary>Mirrors the web layer's own cap (2) with room for a full page to land in time.</summary>
	const int Parallelism = 6;

	static readonly TimeSpan Deadline = TimeSpan.FromSeconds(9);

	readonly InstagramResolver _resolver;

	public ResolveBatchEndpoint(InstagramResolver resolver)
	{
		_resolver = resolver;
	}

	public string Route => "/api/resolve-batch";

	public async Task<HttpResponseInfo> HandleAsync(HttpRequestInfo request, CancellationToken cancellationToken)
	{
		if (request.Method is not ("GET" or "HEAD"))
		{
			return HttpResponseInfo.Error("method_not_allowed", 405);
		}

		var raw = request.QueryValue("urls");
		if (string.IsNullOrWhiteSpace(raw))
		{
			return HttpResponseInfo.Error("missing 'urls' query parameter", 400);
		}

		var urls = raw
			.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Where(url => url.Contains("instagram.", StringComparison.OrdinalIgnoreCase))
			.Take(MaxUrls)
			.ToArray();

		// An empty list is a normal answer, not a client error: the grid retries forever
		// on a 4xx/5xx and prints "server unreachable" while it does.
		if (urls.Length == 0)
		{
			return EmptyBatch();
		}

		using var gate = new SemaphoreSlim(Parallelism);
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		deadline.CancelAfter(Deadline);

		async Task<ResolvedPost?> ResolveOneAsync(string url)
		{
			try
			{
				await gate.WaitAsync(deadline.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				return null;
			}

			try
			{
				// The grid only draws cards: cover, counts, owner. Asking for the whole
				// carousel here is what made a page of twelve posts outlive its caller.
				return await _resolver.ResolveSummaryAsync(url, deadline.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				return null;
			}
			finally
			{
				gate.Release();
			}
		}

		var results = await Task.WhenAll(urls.Select(ResolveOneAsync)).ConfigureAwait(false);
		var resolved = results.Where(post => post is { Ok: true }).Select(post => post!).ToArray();

		// Keys are lower-case because the web layer looks them up with a lower-cased shortcode.
		var byShortcode = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
		foreach (var post in resolved)
		{
			byShortcode[post.Shortcode.ToLowerInvariant()] = post;
		}

		// Tell the grid why a post is missing, so its card can say "restricted" instead
		// of silently keeping the fallback artwork.
		foreach (var url in urls)
		{
			var shortcode = _resolver.ShortcodeFromUrl(url);
			if (shortcode.Length == 0 || byShortcode.ContainsKey(shortcode))
			{
				continue;
			}

			byShortcode[shortcode.ToLowerInvariant()] = new
			{
				ok = false,
				shortcode,
				reason = _resolver.FailureReasonFor(url) ?? "unresolved",
			};
		}

		return HttpResponseInfo.Json(new { ok = true, byShortcode, posts = resolved });
	}

	static HttpResponseInfo EmptyBatch() => HttpResponseInfo.Json(new
	{
		ok = true,
		byShortcode = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
		posts = Array.Empty<object>(),
	});
}

/// <summary>
/// <c>GET /api/resolve-owners?urls=a,b,c</c> — the account name only, used by the
/// whole-library search index.
/// </summary>
public sealed class ResolveOwnersEndpoint : IApiEndpoint
{
	const int MaxUrls = 24;
	const int Parallelism = 6;

	// The shared queue paces one metadata request every 1.2–2.8 s, so this deadline is sized
	// for a small chunk (the web layer sends 4 at a time) instead of a full page.
	static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

	readonly InstagramResolver _resolver;

	public ResolveOwnersEndpoint(InstagramResolver resolver) => _resolver = resolver;

	public string Route => "/api/resolve-owners";

	public async Task<HttpResponseInfo> HandleAsync(HttpRequestInfo request, CancellationToken cancellationToken)
	{
		if (request.Method is not ("GET" or "HEAD"))
		{
			return HttpResponseInfo.Error("method_not_allowed", 405);
		}

		var raw = request.QueryValue("urls");
		if (string.IsNullOrWhiteSpace(raw))
		{
			return HttpResponseInfo.Error("missing 'urls' query parameter", 400);
		}

		var urls = raw
			.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Where(url => url.Contains("instagram.", StringComparison.OrdinalIgnoreCase))
			.Take(MaxUrls)
			.ToArray();

		if (urls.Length == 0)
		{
			return HttpResponseInfo.Json(new
			{
				ok = true,
				byShortcode = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
			});
		}

		using var gate = new SemaphoreSlim(Parallelism);
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		deadline.CancelAfter(Deadline);

		async Task<ResolvedPost?> ResolveOneAsync(string url)
		{
			try
			{
				await gate.WaitAsync(deadline.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				return null;
			}

			try
			{
				// The grid only draws cards: cover, counts, owner. Asking for the whole
				// carousel here is what made a page of twelve posts outlive its caller.
				return await _resolver.ResolveSummaryAsync(url, deadline.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				return null;
			}
			finally
			{
				gate.Release();
			}
		}

		var results = await Task.WhenAll(urls.Select(ResolveOneAsync)).ConfigureAwait(false);

		var byShortcode = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
		foreach (var post in results)
		{
			if (post is not { Ok: true })
			{
				continue;
			}

			byShortcode[post.Shortcode.ToLowerInvariant()] = new
			{
				ok = true,
				shortcode = post.Shortcode,
				owner = post.Owner,
				ownerFull = post.OwnerFull,
				sourceKind = post.SourceKind,
			};
		}

		return HttpResponseInfo.Json(new { ok = true, byShortcode });
	}
}

/// <summary>
/// <c>GET /api/cached-posts</c> — everything resolved in this run or saved on disk, so a
/// fresh page does not re-download what the app already knows. Never contacts Instagram.
/// </summary>
public sealed class CachedPostsEndpoint : IApiEndpoint
{
	readonly InstagramResolver _resolver;

	public CachedPostsEndpoint(InstagramResolver resolver) => _resolver = resolver;

	public string Route => "/api/cached-posts";

	public async Task<HttpResponseInfo> HandleAsync(HttpRequestInfo request, CancellationToken cancellationToken)
	{
		var byShortcode = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
		foreach (var pair in await _resolver.CachedPostsAsync(cancellationToken).ConfigureAwait(false))
		{
			byShortcode[pair.Key.ToLowerInvariant()] = ResolveJson.Summarize(pair.Value);
		}

		return HttpResponseInfo.Json(new
		{
			ok = true,
			fileName = string.Empty,
			entries = Array.Empty<object>(),
			resolvedByShortcode = byShortcode,
		});
	}
}

/// <summary>
/// <c>GET /api/cached-summaries?urls=a,b,c</c> — what the app already knows about these posts,
/// from memory or the JSON files on disk. It never contacts Instagram, so showing a page
/// applies cached cards at once and creates no traffic.
/// </summary>
public sealed class CachedSummariesEndpoint : IApiEndpoint
{
	const int MaxUrls = 40;

	readonly InstagramResolver _resolver;

	public CachedSummariesEndpoint(InstagramResolver resolver) => _resolver = resolver;

	public string Route => "/api/cached-summaries";

	public async Task<HttpResponseInfo> HandleAsync(HttpRequestInfo request, CancellationToken cancellationToken)
	{
		if (request.Method is not ("GET" or "HEAD"))
		{
			return HttpResponseInfo.Error("method_not_allowed", 405);
		}

		var raw = request.QueryValue("urls");
		var urls = string.IsNullOrWhiteSpace(raw)
			? Array.Empty<string>()
			: raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				.Where(url => url.Contains("instagram.", StringComparison.OrdinalIgnoreCase))
				.Take(MaxUrls)
				.ToArray();

		var byShortcode = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
		foreach (var url in urls)
		{
			var post = await _resolver.GetCachedAsync(url, summaryOnly: true, cancellationToken).ConfigureAwait(false);
			if (post is { Ok: true })
			{
				byShortcode[post.Shortcode.ToLowerInvariant()] = ResolveJson.Summarize(post);
				continue;
			}

			// A post remembered as removed shows its removed card at once after a restart,
			// with no request to Instagram.
			var shortcode = _resolver.ShortcodeFromUrl(url);
			if (shortcode.Length > 0 &&
				string.Equals(await _resolver.GetCachedFailureReasonAsync(url, cancellationToken).ConfigureAwait(false), "post_removed", StringComparison.Ordinal))
			{
				byShortcode[shortcode.ToLowerInvariant()] = new
				{
					ok = false,
					shortcode,
					reason = "post_removed",
				};
			}
		}

		return HttpResponseInfo.Json(new { ok = true, byShortcode });
	}
}

/// <summary>
/// <c>GET /api/instagram-status</c> — the warning banner's data: whether requests are paused,
/// whether the browser session path is stopped, and the countdown. <c>POST</c> resumes the
/// session path after the user checked the account in the Browser tab.
/// </summary>
public sealed class InstagramStatusEndpoint : IApiEndpoint
{
	readonly InstagramGate _gate;
	readonly InstagramHttp _http;

	public InstagramStatusEndpoint(InstagramGate gate, InstagramHttp http)
	{
		_gate = gate;
		_http = http;
	}

	public string Route => "/api/instagram-status";

	public Task<HttpResponseInfo> HandleAsync(HttpRequestInfo request, CancellationToken cancellationToken)
	{
		if (request.Method == "POST")
		{
			_gate.ResumeSession();
		}
		else if (request.Method is not ("GET" or "HEAD"))
		{
			return Task.FromResult(HttpResponseInfo.Error("method_not_allowed", 405));
		}

		return Task.FromResult(HttpResponseInfo.Json(_gate.GetStatus(_http.HasInstagramSession, _http.RequestsSent, _http.RequestStats)));
	}
}
