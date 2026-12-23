using System.Text.Json;

namespace InStSanity.Services.Instagram;

/// <summary>One cached resolve or failure, as saved on disk.</summary>
public sealed class StoredResolve
{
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
	static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true,
	};

	public ResolvedPostStore()
	{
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
			return JsonSerializer.Deserialize<StoredResolve>(text, JsonOptions);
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
				if (entry is not null)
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

	public int Count()
	{
		try
		{
			return System.IO.Directory.Exists(Directory)
				? System.IO.Directory.GetFiles(Directory, "*.json").Length
				: 0;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return 0;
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
}
