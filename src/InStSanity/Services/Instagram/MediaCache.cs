using System.Security.Cryptography;
using System.Text;

namespace InStSanity.Services.Instagram;

/// <summary>
/// On-disk cache for media pulled from Instagram's CDN.
/// </summary>
/// <remarks>
/// Covers are requested repeatedly (grid, detail view, full-size view), and CDN URLs are
/// signed and expire, so caching by URL keeps navigation instant and survives expired links
/// for anything already downloaded. Resized thumbnails are stored under the same URL plus
/// a width tag, so a repeat grid visit never re-decodes the original. Files older than the
/// user's storage time in <see cref="CacheSettingsStore"/> are dropped, and the whole cache
/// can be cleared from Settings.
/// </remarks>
public sealed class MediaCache
{
	readonly CacheSettingsStore _settings;

	public MediaCache(CacheSettingsStore settings)
	{
		_settings = settings;
		Directory = Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
			"InStSanity",
			"MediaCache");
	}

	/// <summary>Folder the cached payloads live in (created on first write).</summary>
	public string Directory { get; }

	public Task<byte[]?> TryReadAsync(Uri uri, CancellationToken cancellationToken)
		=> TryReadAsync(uri, 0, cancellationToken);

	public async Task<byte[]?> TryReadAsync(Uri uri, int width, CancellationToken cancellationToken)
	{
		var path = PathFor(uri, width);

		try
		{
			if (!File.Exists(path))
			{
				return null;
			}

			if (IsExpired(path))
			{
				TryDelete(path);
				return null;
			}

			return await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
		}
		catch (IOException)
		{
			return null;
		}
		catch (UnauthorizedAccessException)
		{
			return null;
		}
	}

	public Task WriteAsync(Uri uri, byte[] payload, CancellationToken cancellationToken)
		=> WriteAsync(uri, 0, payload, cancellationToken);

	public async Task WriteAsync(Uri uri, int width, byte[] payload, CancellationToken cancellationToken)
	{
		if (payload.Length == 0)
		{
			return;
		}

		var path = PathFor(uri, width);
		var temporary = path + ".tmp";

		try
		{
			System.IO.Directory.CreateDirectory(Directory);
			await File.WriteAllBytesAsync(temporary, payload, cancellationToken).ConfigureAwait(false);
			File.Move(temporary, path, overwrite: true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			// The cache is best-effort: a failure here must never break a request.
			TryDelete(temporary);
		}
	}

	public string PathFor(Uri uri) => PathFor(uri, 0);

	public string PathFor(Uri uri, int width)
	{
		var key = width > 0 ? $"{uri.AbsoluteUri}#w={width}" : uri.AbsoluteUri;
		var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))
			.ToLowerInvariant();

		return Path.Combine(Directory, hash);
	}

	/// <summary>Number of cached media files on disk.</summary>
	public int Count() => GetFiles().Length;

	/// <summary>Total size of the cached media files in bytes.</summary>
	public long TotalBytes()
	{
		long total = 0;
		foreach (var file in GetFiles())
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

	/// <summary>Deletes cached media files older than the storage time and any half-written temp files.</summary>
	public int PurgeExpired()
	{
		var removed = 0;
		foreach (var file in GetFiles())
		{
			try
			{
				if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || IsExpired(file))
				{
					File.Delete(file);
					removed++;
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				// keep going
			}
		}

		return removed;
	}

	/// <summary>Deletes every cached media file. Returns how many files were removed.</summary>
	public int Clear()
	{
		var removed = 0;
		foreach (var file in GetFiles())
		{
			if (TryDelete(file))
			{
				removed++;
			}
		}

		return removed;
	}

	bool IsExpired(string path)
	{
		if (_settings.Retention is not { } retention)
		{
			return false;
		}

		try
		{
			return DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > retention;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
		{
			return false;
		}
	}

	string[] GetFiles()
	{
		try
		{
			return System.IO.Directory.Exists(Directory)
				? System.IO.Directory.GetFiles(Directory, "*", SearchOption.TopDirectoryOnly)
				: Array.Empty<string>();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return Array.Empty<string>();
		}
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
		catch (IOException)
		{
			// ignored
		}
		catch (UnauthorizedAccessException)
		{
			// ignored
		}

		return false;
	}
}
