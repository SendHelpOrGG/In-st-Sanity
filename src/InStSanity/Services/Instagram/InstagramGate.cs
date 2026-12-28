using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace InStSanity.Services.Instagram;

/// <summary>Which identity a request uses. Anonymous requests carry no cookies at all.</summary>
public enum InstagramRequestKind
{
	Anonymous,
	Session,
}

/// <summary>Request lanes. Metadata is Instagram's pages and JSON; media is the image CDN.</summary>
public enum InstagramLane
{
	Metadata,
	Media,
}

/// <summary>
/// Thrown when the gate refuses a request because Instagram asked the app to stop. Fast-fails so
/// the web layer can show the warning without waiting for a timeout.
/// </summary>
public sealed class InstagramPausedException : Exception
{
	public InstagramPausedException(string code)
		: base(code)
	{
		Code = code;
	}

	/// <summary><c>paused</c> for every request, <c>session_blocked</c> for the browser session only.</summary>
	public string Code { get; }
}

/// <summary>Snapshot of the gate for <c>/api/instagram-status</c> and <c>/__health</c>.</summary>
public sealed class InstagramGuardStatus
{
	public bool Ok { get; init; } = true;

	public bool Paused { get; init; }

	public bool SessionBlocked { get; init; }

	public bool SignedIn { get; init; }

	/// <summary>Requests sent to Instagram or its CDN since the app started.</summary>
	public long RequestsSent { get; init; }

	/// <summary>Requests sent and useful ones per category, for the top-bar tooltip.</summary>
	public InstagramRequestStats? RequestStats { get; init; }

	public string Reason { get; init; } = string.Empty;

	/// <summary>Short reason sentence only; the web layer adds the countdown and the controls.</summary>
	public string Message { get; init; } = string.Empty;

	public DateTimeOffset? PausedUntilUtc { get; init; }

	public int RetryAfterSeconds { get; init; }

	public int StrikeCount { get; init; }

	public DateTimeOffset? LastWarningUtc { get; init; }

	public string LastWarningReason { get; init; } = string.Empty;
}

/// <summary>
/// One queue for every request the app sends to Instagram, plus the stop switch.
/// </summary>
/// <remarks>
/// <para>
/// The queue is shared by all routes on purpose: the old code ran six resolves and four downloads
/// at once, so a page of posts arrived as a burst. Here one metadata request is in flight at a
/// time with a random gap between requests (bigger for session requests), and media requests use
/// a smaller lane of two with a short gap. Nothing is sent while a stop is active.
/// </para>
/// <para>
/// The stop has two shapes. A rate-limit or challenge signal pauses every request for a set time;
/// repeats double the wait, up to one hour. A refusal of the signed-in session (401/403, login
/// wall or challenge) stops only the session request path until the user checks the account in the
/// Browser tab and resumes it. Both are saved to a small JSON file so a restart cannot skip them.
/// </para>
/// </remarks>
public sealed class InstagramGate
{
	static readonly TimeSpan DefaultPause = TimeSpan.FromMinutes(10);
	static readonly TimeSpan MaxPause = TimeSpan.FromMinutes(60);
	static readonly TimeSpan RepeatWindow = TimeSpan.FromHours(24);
	static readonly TimeSpan UnavailablePause = TimeSpan.FromMinutes(3);
	static readonly TimeSpan BlockedPause = TimeSpan.FromMinutes(30);

	readonly ILogger<InstagramGate> _logger;
	readonly SemaphoreSlim _metadataSlot = new(1, 1);
	readonly SemaphoreSlim _mediaSlot = new(2, 2);
	readonly object _lock = new();
	readonly string _statePath;

	DateTimeOffset _nextMetadataAt;
	DateTimeOffset _nextMediaAt;
	DateTimeOffset _pausedUntil;
	string _pauseReason = string.Empty;
	int _strikes;
	bool _sessionBlocked;
	string _sessionReason = string.Empty;
	DateTimeOffset _lastWarningAt;
	string _lastWarningReason = string.Empty;

	public InstagramGate(ILogger<InstagramGate> logger)
	{
		_logger = logger;
		_statePath = Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
			"InStSanity",
			"instagram-guard.json");

		Load();
	}

	public bool IsPaused
	{
		get
		{
			lock (_lock)
			{
				return _pausedUntil > DateTimeOffset.UtcNow;
			}
		}
	}

	public bool IsSessionBlocked
	{
		get
		{
			lock (_lock)
			{
				return _sessionBlocked;
			}
		}
	}

	/// <summary>
	/// Waits for the lane's slot and pacing gap, then gives the caller a lease to send one request.
	/// Throws <see cref="InstagramPausedException"/> at once when a stop applies to this request.
	/// </summary>
	public async Task<IDisposable> EnterAsync(
		InstagramLane lane,
		InstagramRequestKind kind,
		CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		var semaphore = lane == InstagramLane.Metadata ? _metadataSlot : _mediaSlot;
		await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			while (true)
			{
				cancellationToken.ThrowIfCancellationRequested();
				TimeSpan wait;
				lock (_lock)
				{
					ThrowIfBlockedLocked(kind);
					wait = (lane == InstagramLane.Metadata ? _nextMetadataAt : _nextMediaAt) - DateTimeOffset.UtcNow;
				}

				if (wait <= TimeSpan.Zero)
				{
					break;
				}

				await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
			}

			lock (_lock)
			{
				ThrowIfBlockedLocked(kind);
				var now = DateTimeOffset.UtcNow;
				if (lane == InstagramLane.Metadata)
				{
					var gap = kind == InstagramRequestKind.Session
						? RandomBetween(2500, 5000)
						: RandomBetween(1200, 2800);
					_nextMetadataAt = now + gap;
				}
				else
				{
					_nextMediaAt = now + RandomBetween(150, 400);
				}
			}

			return new LaneLease(semaphore);
		}
		catch
		{
			semaphore.Release();
			throw;
		}
	}

	/// <summary>Reads the status, redirect target and retry hint of a response and applies any stop.</summary>
	public void Observe(InstagramRequestKind kind, InstagramLane lane, HttpResponseMessage response)
	{
		var status = (int)response.StatusCode;
		var retryAfter = RetryAfterOf(response);
		var finalUrl = response.RequestMessage?.RequestUri?.AbsoluteUri ?? string.Empty;
		var location = response.Headers.Location?.OriginalString ?? string.Empty;

		if (status == 429)
		{
			// No Retry-After: the wait comes from the strike count (10, 20, 40, then 60 min).
			Pause("rate_limited", retryAfter);
			return;
		}

		if (status == 503)
		{
			Pause("unavailable", retryAfter ?? UnavailablePause);
			return;
		}

		var challengeRedirect = Contains(finalUrl, "/challenge/") || Contains(location, "/challenge/");
		var loginRedirect = Contains(finalUrl, "/accounts/login") || Contains(location, "/accounts/login");

		if (challengeRedirect)
		{
			if (kind == InstagramRequestKind.Session)
			{
				BlockSession("challenge");
			}
			else
			{
				Pause("challenge", retryAfter ?? DefaultPause);
			}

			return;
		}

		if (loginRedirect)
		{
			// A login wall is the normal answer for a private or age-restricted post when nobody is
			// signed in, so it only counts as a warning when the request itself carried the session.
			if (kind == InstagramRequestKind.Session)
			{
				BlockSession("session_refused");
			}

			return;
		}

		if (kind == InstagramRequestKind.Session && status is 401 or 403)
		{
			BlockSession("session_refused");
		}
	}

	/// <summary>Scans a response body for Instagram's warning text (rate limit, challenge, block).</summary>
	public void InspectBody(InstagramRequestKind kind, string? body)
	{
		if (string.IsNullOrEmpty(body))
		{
			return;
		}

		var sample = body.Length > 120_000 ? body[..120_000] : body;
		if (sample.IndexOf("please wait a few minutes", StringComparison.OrdinalIgnoreCase) >= 0 ||
			sample.IndexOf("we limit how often you can do certain things", StringComparison.OrdinalIgnoreCase) >= 0 ||
			sample.IndexOf("too many requests", StringComparison.OrdinalIgnoreCase) >= 0)
		{
			Pause("rate_limited", null);
			return;
		}

		if (sample.IndexOf("temporarily blocked", StringComparison.OrdinalIgnoreCase) >= 0 ||
			sample.IndexOf("you have been blocked", StringComparison.OrdinalIgnoreCase) >= 0)
		{
			Pause("blocked", BlockedPause);
			return;
		}

		if (sample.IndexOf("challenge_required", StringComparison.OrdinalIgnoreCase) >= 0 ||
			sample.IndexOf("checkpoint_required", StringComparison.OrdinalIgnoreCase) >= 0)
		{
			if (kind == InstagramRequestKind.Session)
			{
				BlockSession("challenge");
			}
			else
			{
				Pause("challenge", null);
			}
		}
	}

	/// <summary>Lets the session path run again after the user checked the account in the Browser tab.</summary>
	public void ResumeSession()
	{
		lock (_lock)
		{
			_sessionBlocked = false;
			_sessionReason = string.Empty;
			SaveLocked();
		}

		_logger.LogInformation("Instagram session path resumed by the user");
	}

	public InstagramGuardStatus GetStatus(bool signedIn, long requestsSent = 0, InstagramRequestStats? requestStats = null)
	{
		lock (_lock)
		{
			var now = DateTimeOffset.UtcNow;
			var paused = _pausedUntil > now;
			var remaining = paused ? _pausedUntil - now : TimeSpan.Zero;
			var sessionBlocked = _sessionBlocked;
			var reason = paused ? _pauseReason : (sessionBlocked ? _sessionReason : string.Empty);
			var message = string.Empty;

			if (paused)
			{
				message = _pauseReason switch
				{
					"rate_limited" => "Instagram sent a rate-limit warning.",
					"challenge" => "Instagram asked for a security check.",
					"blocked" => "Instagram reports a temporary block.",
					"unavailable" => "Instagram is not answering normally.",
					_ => "Instagram asked the app to slow down.",
				};
			}

			if (sessionBlocked)
			{
				var sessionText = _sessionReason == "challenge"
					? "Instagram asked for a security check on your account. Account requests are stopped."
					: "Instagram refused your browser session. Account requests are stopped.";
				message = message.Length > 0 ? message + " " + sessionText : sessionText;
			}

			return new InstagramGuardStatus
			{
				Paused = paused,
				SessionBlocked = sessionBlocked,
				SignedIn = signedIn,
				RequestsSent = requestsSent,
				RequestStats = requestStats,
				Reason = reason,
				Message = message,
				PausedUntilUtc = paused ? _pausedUntil : null,
				RetryAfterSeconds = (int)Math.Ceiling(remaining.TotalSeconds),
				StrikeCount = _strikes,
				LastWarningUtc = _lastWarningAt == default ? null : _lastWarningAt,
				LastWarningReason = _lastWarningReason,
			};
		}
	}

	void ThrowIfBlockedLocked(InstagramRequestKind kind)
	{
		if (_pausedUntil > DateTimeOffset.UtcNow)
		{
			throw new InstagramPausedException("paused");
		}

		if (kind == InstagramRequestKind.Session && _sessionBlocked)
		{
			throw new InstagramPausedException("session_blocked");
		}
	}

	void Pause(string reason, TimeSpan? duration)
	{
		TimeSpan applied;
		lock (_lock)
		{
			var now = DateTimeOffset.UtcNow;
			if (_pausedUntil > now)
			{
				// Several requests can fail at the same moment; only extend, never stack strikes.
				var extended = now + (duration ?? DefaultPause);
				if (extended > _pausedUntil && extended <= now + MaxPause)
				{
					_pausedUntil = extended;
					SaveLocked();
				}

				return;
			}

			if (_lastWarningAt == default || now - _lastWarningAt > RepeatWindow)
			{
				_strikes = 0;
			}

			_strikes = Math.Min(_strikes + 1, 4);
			var wait = duration ?? TimeSpan.FromMinutes(10 * (1 << (_strikes - 1)));
			if (wait <= TimeSpan.Zero)
			{
				wait = DefaultPause;
			}

			if (wait > MaxPause)
			{
				wait = MaxPause;
			}

			applied = wait;
			_pausedUntil = now + wait;
			_pauseReason = reason;
			_lastWarningAt = now;
			_lastWarningReason = reason;
			SaveLocked();
		}

		_logger.LogWarning(
			"Instagram requests paused for {Minutes} min ({Reason}, strike {Strike})",
			Math.Round(applied.TotalMinutes, 1),
			reason,
			_strikes);
	}

	void BlockSession(string reason)
	{
		lock (_lock)
		{
			_sessionBlocked = true;
			_sessionReason = reason;
			_lastWarningAt = DateTimeOffset.UtcNow;
			_lastWarningReason = reason == "challenge" ? "challenge" : "session_refused";
			SaveLocked();
		}

		_logger.LogWarning("Instagram session path stopped ({Reason})", reason);
	}

	static TimeSpan? RetryAfterOf(HttpResponseMessage response)
	{
		var retryAfter = response.Headers.RetryAfter;
		if (retryAfter is null)
		{
			return null;
		}

		if (retryAfter.Delta is { } delta && delta > TimeSpan.Zero)
		{
			return delta;
		}

		if (retryAfter.Date is { } date)
		{
			var wait = date - DateTimeOffset.UtcNow;
			if (wait > TimeSpan.Zero)
			{
				return wait;
			}
		}

		return null;
	}

	static bool Contains(string text, string value) =>
		text.Length > 0 && text.Contains(value, StringComparison.OrdinalIgnoreCase);

	static TimeSpan RandomBetween(int minimumMs, int maximumMs) =>
		TimeSpan.FromMilliseconds(Random.Shared.Next(minimumMs, maximumMs + 1));

	void Load()
	{
		try
		{
			if (!File.Exists(_statePath))
			{
				return;
			}

			var state = JsonSerializer.Deserialize<GuardState>(File.ReadAllText(_statePath));
			if (state is null)
			{
				return;
			}

			lock (_lock)
			{
				_pausedUntil = state.PausedUntilUtc;
				_pauseReason = state.PauseReason ?? string.Empty;
				_strikes = Math.Clamp(state.Strikes, 0, 4);
				_sessionBlocked = state.SessionBlocked;
				_sessionReason = state.SessionReason ?? string.Empty;
				_lastWarningAt = state.LastWarningUtc;
				_lastWarningReason = state.LastWarningReason ?? string.Empty;
			}

			if (state.PausedUntilUtc > DateTimeOffset.UtcNow)
			{
				_logger.LogInformation("Restored an Instagram request pause from disk");
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
		{
			// A broken state file must never stop the app; start with no active stop.
		}
	}

	void SaveLocked()
	{
		try
		{
			var directory = Path.GetDirectoryName(_statePath);
			if (!string.IsNullOrEmpty(directory))
			{
				Directory.CreateDirectory(directory);
			}

			var state = new GuardState
			{
				PausedUntilUtc = _pausedUntil,
				PauseReason = _pauseReason,
				Strikes = _strikes,
				SessionBlocked = _sessionBlocked,
				SessionReason = _sessionReason,
				LastWarningUtc = _lastWarningAt,
				LastWarningReason = _lastWarningReason,
			};
			var temporary = _statePath + ".tmp";
			File.WriteAllText(temporary, JsonSerializer.Serialize(state));
			File.Move(temporary, _statePath, overwrite: true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			// The stop still works in memory; only surviving a restart is lost.
		}
	}

	sealed class GuardState
	{
		public DateTimeOffset PausedUntilUtc { get; set; }

		public string? PauseReason { get; set; }

		public int Strikes { get; set; }

		public bool SessionBlocked { get; set; }

		public string? SessionReason { get; set; }

		public DateTimeOffset LastWarningUtc { get; set; }

		public string? LastWarningReason { get; set; }
	}

	sealed class LaneLease : IDisposable
	{
		SemaphoreSlim? _semaphore;

		public LaneLease(SemaphoreSlim semaphore)
		{
			_semaphore = semaphore;
		}

		public void Dispose()
		{
			Interlocked.Exchange(ref _semaphore, null)?.Release();
		}
	}
}
