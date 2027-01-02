namespace InStSanity.Services.Browser;

/// <summary>
/// Session-only in-memory copy of media prefetched for queued Browser items.
/// Separate from the Settings cache: entries never touch disk and disappear when
/// the item is removed, saved, logged out, or the app closes.
/// </summary>
public sealed class BrowserQueuePrefetchStore
{
	sealed class Entry
	{
		public byte[]? PhotoBytes;
		public string? VideoUrl;
	}

	readonly object _gate = new();
	readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
	long _photoBytes;

	/// <summary>Total size of the photos held in memory, in bytes.</summary>
	public long PhotoBytes
	{
		get { lock (_gate) return _photoBytes; }
	}

	public void SetPhoto(string key, byte[] bytes)
	{
		if (string.IsNullOrEmpty(key) || bytes is not { Length: > 0 }) return;
		lock (_gate)
		{
			if (!_entries.TryGetValue(key, out var entry))
			{
				entry = new Entry();
				_entries[key] = entry;
			}
			if (entry.PhotoBytes is { Length: > 0 } previous) _photoBytes -= previous.Length;
			entry.PhotoBytes = bytes;
			_photoBytes += bytes.Length;
		}
	}

	public byte[]? GetPhoto(string key)
	{
		if (string.IsNullOrEmpty(key)) return null;
		lock (_gate)
		{
			return _entries.TryGetValue(key, out var entry) ? entry.PhotoBytes : null;
		}
	}

	public void SetVideoUrl(string key, string url)
	{
		if (string.IsNullOrEmpty(key) || string.IsNullOrWhiteSpace(url)) return;
		lock (_gate)
		{
			if (!_entries.TryGetValue(key, out var entry))
			{
				entry = new Entry();
				_entries[key] = entry;
			}
			entry.VideoUrl = url;
		}
	}

	public string? GetVideoUrl(string key)
	{
		if (string.IsNullOrEmpty(key)) return null;
		lock (_gate)
		{
			return _entries.TryGetValue(key, out var entry) ? entry.VideoUrl : null;
		}
	}

	public void Remove(string key)
	{
		if (string.IsNullOrEmpty(key)) return;
		lock (_gate)
		{
			if (_entries.Remove(key, out var entry) && entry.PhotoBytes is { Length: > 0 } previous)
			{
				_photoBytes -= previous.Length;
			}
		}
	}

	public void Clear()
	{
		lock (_gate)
		{
			_entries.Clear();
			_photoBytes = 0;
		}
	}
}
