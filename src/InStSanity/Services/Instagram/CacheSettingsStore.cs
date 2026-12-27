using System.Text.Json;

namespace InStSanity.Services.Instagram;

/// <summary>
/// The user's post-cache setting: how long resolved post records and cached media stay on disk.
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

	static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true,
	};

	readonly object _gate = new();
	int _retentionDays = DefaultRetentionDays;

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

	public static bool IsAllowedRetention(int days) => days == 0 || (days >= 1 && days <= 3650);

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
			if (stored is not null && IsAllowedRetention(stored.RetentionDays))
			{
				_retentionDays = stored.RetentionDays;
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
			var json = JsonSerializer.Serialize(new StoredCacheSettings { RetentionDays = _retentionDays }, JsonOptions);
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
	}
}
