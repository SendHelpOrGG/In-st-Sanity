using System.Text.Json;

namespace InStSanity.Services.Instagram;

/// <summary>One cached resolve or failure, as saved on disk.</summary>
public sealed class StoredResolve
{
	/// <summary>Format version of the record; old wrong removed verdicts are ignored.</summary>
	public int Version { get; set; }

	public DateTimeOffset SavedAt { get; set; }

	public DateTimeOffset ExpiresAt { get; set; }

	public ResolvedPost? Post { get; set; }

	public string Reason { get; set; } = string.Empty;

	/// <summary>True when the anonymous lookup hit a wall and the signed-in session could see it.</summary>
	public bool NeedsSession { get; set; }

	public bool SessionResolved { get; set; }
}

/// <summary>
/// Plain JSON files on disk for resolved posts, one file per shortcode.
/// </summary>
/// <remarks>
/// No database: each entry is a small JSON document under
/// <c>%LocalAppData%\InStSanity\ResolvedPosts</c>. The memory cache in
/// <see cref="InstagramResolver"/> fronts this store, so a restart, a re-import or a page change
/// reuses what was already fetched instead of asking Instagram again. Writes go through a
/// temporary file and a move, so a crash mid-write cannot leave a half entry behind.
/// </remarks>
public sealed class ResolvedPostStore
{
	/// <summary>Bumped when a remembered failure verdict is no longer trusted.</summary>
	public const int CurrentVersion = 3;

	static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true,
	};

	readonly CacheSettingsStore _settings;

	public ResolvedPostStore(CacheSettingsStore settings)
	{
		_settings = settings;
		Directory = Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
			"InStSanity",
			"ResolvedPosts");
	}

	public string Directory { get; }

	public async Task<StoredResolve?> ReadAsync(string shortcode, CancellationToken cancellationToken)
	{
		var path = PathFor(shortcode);
		if (path.Length == 0)
		{
			return null;
		}

		try
		{
			if (!File.Exists(path))
			{
				return null;
			}

			var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
			var entry = JsonSerializer.Deserialize<StoredResolve>(text, JsonOptions);
			return IsStaleRemoved(entry) ? null : entry;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
		{
			return null;
		}
	}

	public async Task WriteAsync(string shortcode, StoredResolve entry, CancellationToken cancellationToken)
	{
		var path = PathFor(shortcode);
		if (path.Length == 0)
		{
			return;
		}

		var temporary = path + ".tmp";
		try
		{
			System.IO.Directory.CreateDirectory(Directory);
			entry.Version = CurrentVersion;
			var json = JsonSerializer.Serialize(entry, JsonOptions);
			await File.WriteAllTextAsync(temporary, json, cancellationToken).ConfigureAwait(false);
			File.Move(temporary, path, overwrite: true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			TryDelete(temporary);
		}
	}

	public async Task<IReadOnlyList<StoredResolve>> ReadAllAsync(CancellationToken cancellationToken)
	{
		var entries = new List<StoredResolve>();
		if (!System.IO.Directory.Exists(Directory))
		{
			return entries;
		}

		string[] files;
		try
		{
			files = System.IO.Directory.GetFiles(Directory, "*.json");
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return entries;
		}

		foreach (var file in files)
		{
			cancellationToken.ThrowIfCancellationRequested();
			try
			{
				var text = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
				var entry = JsonSerializer.Deserialize<StoredResolve>(text, JsonOptions);
				if (entry is not null && !IsStaleRemoved(entry))
				{
					entries.Add(entry);
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
			{
				// skip a broken entry
			}
		}

		return entries;
	}

	public int Count() => GetFiles("*.json").Length;

	/// <summary>Total size of the resolved-post records in bytes.</summary>
	public long TotalBytes()
	{
		long total = 0;
		foreach (var file in GetFiles("*.json"))
		{
			try
			{
				var info = new FileInfo(file);
				if (info.Exists)
				{
					total += info.Length;
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				// skip an unreadable file
			}
		}

		return total;
	}

	/// <summary>
	/// Deletes records that are past their own expiry or older than the user's storage time,
	/// and drops temp files left by a crashed write.
	/// </summary>
	public async Task PurgeExpiredAsync(CancellationToken cancellationToken)
	{
		var now = DateTimeOffset.UtcNow;
		foreach (var file in GetFiles("*.json"))
		{
			cancellationToken.ThrowIfCancellationRequested();
			try
			{
				var text = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
				var entry = JsonSerializer.Deserialize<StoredResolve>(text, JsonOptions);
				// A remembered "post removed" answer stays on disk until the cache is cleared.
				var rememberedRemoved = entry is { Post: null, Reason: "post_removed" };
				var staleRemoved = IsStaleRemoved(entry);
				if (entry is null || staleRemoved || (!rememberedRemoved && !_settings.IsFresh(entry.SavedAt, entry.ExpiresAt, now)))
				{
					TryDelete(file);
				}
			}
			catch (JsonException)
			{
				TryDelete(file);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				// keep going
			}
		}

		foreach (var temporary in GetFiles("*.tmp"))
		{
			TryDelete(temporary);
		}
	}

	/// <summary>Deletes every resolved-post record. Returns how many files were removed.</summary>
	public int Clear()
	{
		var removed = 0;
		foreach (var pattern in new[] { "*.json", "*.tmp" })
		{
			foreach (var file in GetFiles(pattern))
			{
				if (TryDelete(file))
				{
					removed++;
				}
			}
		}

		return removed;
	}

	static bool IsStaleRemoved(StoredResolve? entry) =>
		entry is { Post: null, Reason: "post_removed" } && entry.Version < CurrentVersion;

	string[] GetFiles(string pattern)
	{
		try
		{
			return System.IO.Directory.Exists(Directory)
				? System.IO.Directory.GetFiles(Directory, pattern, SearchOption.TopDirectoryOnly)
				: Array.Empty<string>();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return Array.Empty<string>();
		}
	}

	string PathFor(string shortcode)
	{
		if (string.IsNullOrWhiteSpace(shortcode))
		{
			return string.Empty;
		}

		var safe = new string(shortcode
			.Select(character => char.IsLetterOrDigit(character) || character is '_' or '-' ? character : '_')
			.ToArray())
			.ToLowerInvariant();

		return safe.Length == 0 ? string.Empty : Path.Combine(Directory, safe + ".json");
	}

	static bool TryDelete(string path)
	{
		try
		{
			if (File.Exists(path))
			{
				File.Delete(path);
				return true;
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			// ignored
		}

		return false;
	}
}
