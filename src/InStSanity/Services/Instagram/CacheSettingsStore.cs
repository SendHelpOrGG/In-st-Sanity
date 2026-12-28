using System.Text.Json;

namespace InStSanity.Services.Instagram;

/// <summary>
/// The user's post-cache settings: how long resolved post records and cached media stay on disk,
/// and whether the media cache keeps previews only or full photos and videos too.
/// </summary>
/// <remarks>
/// Stored as one small JSON file under <c>%LocalAppData%\InStSanity</c> so the value survives
/// restarts and is shared by <see cref="InstagramResolver"/>, <see cref="ResolvedPostStore"/>
/// and <see cref="MediaCache"/>. A value of <c>0</c> keeps the cache until the user clears it.
/// </remarks>
public sealed class CacheSettingsStore
{
	/// <summary>Storage time used before the user picks a value.</summary>
	public const int DefaultRetentionDays = 7;

	/// <summary>Values the Cache settings page offers. 0 keeps the cache until it is cleared.</summary>
	public static readonly int[] RetentionDayOptions = { 1, 3, 7, 14, 30, 90, 0 };

	/// <summary>Cached media mode that keeps only resized previews.</summary>
	public const string MediaThumbsOnly = "thumbs";

	/// <summary>Cached media mode that keeps previews and full photos and videos.</summary>
	public const string MediaThumbsAndFull = "full";

	/// <summary>Values the Cache settings page offers for cached media.</summary>
	public static readonly string[] MediaModeOptions = { MediaThumbsOnly, MediaThumbsAndFull };

	static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true,
	};

	readonly object _gate = new();
	int _retentionDays = DefaultRetentionDays;
	string _mediaMode = MediaThumbsOnly;
	bool _needsLegacyMediaCleanup;

	public CacheSettingsStore()
	{
		Directory = Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
			"InStSanity");
		FilePath = Path.Combine(Directory, "cache-settings.json");
		Load();
	}

	public string Directory { get; }

	public string FilePath { get; }

	/// <summary>Days a cached entry stays fresh; 0 means until the cache is cleared.</summary>
	public int RetentionDays
	{
		get
		{
			lock (_gate)
			{
				return _retentionDays;
			}
		}
	}

	/// <summary>The storage window, or null when the cache is kept until it is cleared.</summary>
	public TimeSpan? Retention
	{
		get
		{
			lock (_gate)
			{
				return _retentionDays > 0 ? TimeSpan.FromDays(_retentionDays) : null;
			}
		}
	}

	/// <summary>What kind of media files stay in the media cache: previews only, or previews and full files.</summary>
	public string MediaMode
	{
		get
		{
			lock (_gate)
			{
				return _mediaMode;
			}
		}
	}

	/// <summary>True when full photos and videos may be stored in the media cache.</summary>
	public bool CacheFullMedia
	{
		get
		{
			lock (_gate)
			{
				return _mediaMode == MediaThumbsAndFull;
			}
		}
	}

	/// <summary>True once after an upgrade from a version that stored a full-size file beside every preview.</summary>
	public bool LegacyMediaCleanupPending
	{
		get
		{
			lock (_gate)
			{
				return _needsLegacyMediaCleanup;
			}
		}
	}

	public static bool IsAllowedRetention(int days) => days == 0 || (days >= 1 && days <= 3650);

	public static bool IsAllowedMediaMode(string? mode) => mode is MediaThumbsOnly or MediaThumbsAndFull;

	public bool TrySetMediaMode(string? mode)
	{
		if (!IsAllowedMediaMode(mode))
		{
			return false;
		}

		lock (_gate)
		{
			_mediaMode = mode!;
			_needsLegacyMediaCleanup = false;
			Save();
		}

		return true;
	}

	/// <summary>Marks the one-time cleanup of old mixed media cache files as done.</summary>
	public void MarkLegacyMediaCleaned()
	{
		lock (_gate)
		{
			if (_needsLegacyMediaCleanup)
			{
				_needsLegacyMediaCleanup = false;
				Save();
			}
		}
	}

	public bool TrySetRetentionDays(int days)
	{
		if (!IsAllowedRetention(days))
		{
			return false;
		}

		lock (_gate)
		{
			_retentionDays = days;
			Save();
		}

		return true;
	}

	/// <summary>When an entry saved at <paramref name="savedAt"/> expires under the current setting.</summary>
	public DateTimeOffset? ExpiryFor(DateTimeOffset savedAt)
		=> Retention is { } retention ? savedAt + retention : null;

	/// <summary>
	/// True while an entry is inside its own expiry and inside the current storage window,
	/// so lowering the storage time also drops entries written before the change.
	/// </summary>
	public bool IsFresh(DateTimeOffset savedAt, DateTimeOffset expiresAt, DateTimeOffset now)
	{
		if (expiresAt <= now)
		{
			return false;
		}

		return Retention is not { } retention || now < savedAt + retention;
	}

	void Load()
	{
		try
		{
			if (!File.Exists(FilePath))
			{
				return;
			}

			var text = File.ReadAllText(FilePath);
			var stored = JsonSerializer.Deserialize<StoredCacheSettings>(text, JsonOptions);
			if (stored is not null)
			{
				if (IsAllowedRetention(stored.RetentionDays))
				{
					_retentionDays = stored.RetentionDays;
				}

				if (IsAllowedMediaMode(stored.MediaMode))
				{
					_mediaMode = stored.MediaMode!;
				}
				else
				{
					// Settings from a version before the Stored media option. Its media cache mixed
					// full-size originals with previews, so clear it once on the next cache read.
					_needsLegacyMediaCleanup = true;
				}
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
		{
			_retentionDays = DefaultRetentionDays;
		}
	}

	void Save()
	{
		var temporary = FilePath + ".tmp";
		try
		{
			System.IO.Directory.CreateDirectory(Directory);
			var json = JsonSerializer.Serialize(new StoredCacheSettings { RetentionDays = _retentionDays, MediaMode = _mediaMode }, JsonOptions);
			File.WriteAllText(temporary, json);
			File.Move(temporary, FilePath, overwrite: true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			TryDelete(temporary);
		}
	}

	static void TryDelete(string path)
	{
		try
		{
			if (File.Exists(path))
			{
				File.Delete(path);
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			// ignored
		}
	}

	sealed class StoredCacheSettings
	{
		public int RetentionDays { get; set; } = DefaultRetentionDays;

		public string MediaMode { get; set; } = string.Empty;
	}
}
