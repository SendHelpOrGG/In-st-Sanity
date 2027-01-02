namespace InStSanity.Services.Downloads;

/// <summary>Outcome of one <see cref="MediaFolderSorter.Sort"/> run.</summary>
public sealed record SortMediaResult(
	bool Ok,
	string? Error,
	string SourceFolder,
	string TargetFolder,
	int ScannedCount,
	int SortedCount,
	int SkippedCount,
	int UnsortedCount,
	int FailedCount,
	int FolderCount);

/// <summary>
/// Sorts downloaded media files into one folder per account name. File names written by the
/// app start with the account name: <c>account_shortcode_phN.ext</c> for photos and
/// <c>account_shortcode_vN.ext</c> for videos.
/// </summary>
public static class MediaFolderSorter
{
	const int ShortcodeLength = 11;
	const string SortedFolderSuffix = " (sorted)";

	static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
	{
		".jpg", ".jpeg", ".png", ".webp", ".gif", ".avif", ".heic", ".heif", ".bmp", ".tif", ".tiff", ".jfif",
		".mp4", ".mov", ".webm", ".mkv", ".avi", ".m4v", ".3gp", ".mpeg", ".mpg",
	};

	static readonly HashSet<string> ReservedFolderNames = new(StringComparer.OrdinalIgnoreCase)
	{
		"CON", "PRN", "AUX", "NUL",
		"COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
		"LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
	};

	/// <summary>
	/// Sorts the top-level media files of <paramref name="requestedFolder"/>. With
	/// <paramref name="copyToNewFolder"/> true the files are copied into
	/// <c>&lt;folder&gt; (sorted)</c> next to the source folder (the originals stay). Otherwise
	/// the files are moved into account folders inside the source folder. Files that already
	/// exist in the destination are skipped, and files whose name has no account prefix stay
	/// untouched.
	/// </summary>
	public static SortMediaResult Sort(string? requestedFolder, bool copyToNewFolder, CancellationToken cancellationToken = default)
	{
		string sourceFolder;
		try
		{
			sourceFolder = Path.GetFullPath(SelectedMediaDownloadService.ResolveFolder(requestedFolder));
		}
		catch (Exception exception) when (IsFolderFailure(exception))
		{
			return Failure("invalid_folder", requestedFolder ?? string.Empty, string.Empty);
		}

		if (!Directory.Exists(sourceFolder))
		{
			return Failure("folder_not_found", sourceFolder, sourceFolder);
		}

		string targetBase;
		if (copyToNewFolder)
		{
			var trimmed = sourceFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			var parent = Path.GetDirectoryName(trimmed);
			var name = Path.GetFileName(trimmed);
			if (string.IsNullOrWhiteSpace(parent) || string.IsNullOrWhiteSpace(name))
			{
				return Failure("invalid_folder", sourceFolder, sourceFolder);
			}

			targetBase = Path.Combine(parent, name + SortedFolderSuffix);
		}
		else
		{
			targetBase = sourceFolder;
		}

		try
		{
			Directory.CreateDirectory(targetBase);
		}
		catch (Exception exception) when (IsFolderFailure(exception))
		{
			return Failure("folder_unavailable", sourceFolder, targetBase);
		}

		List<string> files;
		try
		{
			files = Directory.EnumerateFiles(sourceFolder, "*", SearchOption.TopDirectoryOnly)
				.OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
				.ToList();
		}
		catch (Exception exception) when (IsFolderFailure(exception))
		{
			return Failure("folder_unavailable", sourceFolder, targetBase);
		}

		int scanned = 0, sorted = 0, skipped = 0, unsorted = 0, failed = 0;
		var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var sourcePath in files)
		{
			cancellationToken.ThrowIfCancellationRequested();

			var fileName = Path.GetFileName(sourcePath);
			if (string.IsNullOrWhiteSpace(fileName) || !MediaExtensions.Contains(Path.GetExtension(fileName)))
			{
				continue;
			}

			scanned++;
			if (!TryGetAccountFolder(fileName, out var accountFolder))
			{
				unsorted++;
				continue;
			}

			var destinationFolder = Path.Combine(targetBase, accountFolder);
			var destinationPath = Path.Combine(destinationFolder, fileName);
			if (string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(destinationPath), StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			if (File.Exists(destinationPath))
			{
				skipped++;
				continue;
			}

			try
			{
				Directory.CreateDirectory(destinationFolder);
				folders.Add(accountFolder);
				if (copyToNewFolder)
				{
					File.Copy(sourcePath, destinationPath, overwrite: false);
				}
				else
				{
					File.Move(sourcePath, destinationPath);
				}

				sorted++;
			}
			catch (Exception exception) when (IsFolderFailure(exception))
			{
				failed++;
			}
		}

		return new SortMediaResult(true, null, sourceFolder, targetBase, scanned, sorted, skipped, unsorted, failed, folders.Count);
	}

	/// <summary>Returns the account folder name (for example <c>Namda</c>) for a media file name.</summary>
	public static bool TryGetAccountFolder(string fileName, out string folderName)
	{
		folderName = string.Empty;
		var stem = Path.GetFileNameWithoutExtension(fileName);
		if (string.IsNullOrWhiteSpace(stem))
		{
			return false;
		}

		// With "No duplicates" off the app appends " (2)", " (3)", and so on.
		var duplicateStart = stem.LastIndexOf(" (", StringComparison.Ordinal);
		if (duplicateStart > 0 && stem.EndsWith(')') &&
			int.TryParse(stem.AsSpan(duplicateStart + 2, stem.Length - duplicateStart - 3), out _))
		{
			stem = stem[..duplicateStart];
		}

		// Edited and resized copies keep the account_shortcode base name.
		if (stem.EndsWith("_resized", StringComparison.OrdinalIgnoreCase))
		{
			stem = stem[..^"_resized".Length];
		}
		else if (stem.EndsWith("_edited", StringComparison.OrdinalIgnoreCase))
		{
			stem = stem[..^"_edited".Length];
		}

		if (!TryReadNumberedMarker(stem, "_ph", out var prefix) && !TryReadNumberedMarker(stem, "_v", out prefix))
		{
			return false;
		}

		if (!TrySplitAccountAndShortcode(prefix, out var account))
		{
			return false;
		}

		folderName = FormatAccountFolder(account);
		return folderName.Length > 0;
	}

	static bool TryReadNumberedMarker(string stem, string marker, out string prefix)
	{
		prefix = string.Empty;
		var separator = stem.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
		if (separator <= 0)
		{
			return false;
		}

		var remainder = stem.AsSpan(separator + marker.Length);
		if (remainder.Length == 0 || !int.TryParse(remainder, out var number) || number <= 0)
		{
			return false;
		}

		prefix = stem[..separator];
		return prefix.Length > 0;
	}

	static bool TrySplitAccountAndShortcode(string prefix, out string account)
	{
		account = string.Empty;

		// Current Instagram shortcodes are 11 characters, so prefer the underscore directly
		// before the last 11 characters. Account names can contain underscores too.
		if (prefix.Length > ShortcodeLength && prefix[^(ShortcodeLength + 1)] == '_')
		{
			var shortcode = prefix[^ShortcodeLength..];
			var candidate = prefix[..^(ShortcodeLength + 1)];
			if (IsValidShortcode(shortcode) && IsValidAccount(candidate))
			{
				account = candidate;
				return true;
			}
		}

		// Older or shorter shortcodes: use the first underscore as the split point.
		var firstSeparator = prefix.IndexOf('_');
		if (firstSeparator > 0)
		{
			var candidate = prefix[..firstSeparator];
			var shortcode = prefix[(firstSeparator + 1)..];
			if (IsValidAccount(candidate) && IsValidShortcode(shortcode))
			{
				account = candidate;
				return true;
			}
		}

		return false;
	}

	static bool IsValidAccount(string value)
	{
		if (value.Length == 0 || value.Length > 80)
		{
			return false;
		}

		foreach (var character in value)
		{
			if (!char.IsLetterOrDigit(character) && character != '_' && character != '-' && character != '.')
			{
				return false;
			}
		}

		return value.Trim('.', ' ').Length > 0;
	}

	static bool IsValidShortcode(string value)
	{
		if (value.Length == 0 || value.Length > 64)
		{
			return false;
		}

		foreach (var character in value)
		{
			if (!char.IsLetterOrDigit(character) && character != '_' && character != '-')
			{
				return false;
			}
		}

		return true;
	}

	static string FormatAccountFolder(string account)
	{
		var trimmed = account.Trim('.', ' ');
		if (trimmed.Length == 0)
		{
			return string.Empty;
		}

		var name = char.ToUpperInvariant(trimmed[0]) + trimmed[1..];
		name = name.TrimEnd('.', ' ');
		if (name.Length == 0)
		{
			return string.Empty;
		}

		var stem = name.Split('.')[0];
		if (ReservedFolderNames.Contains(stem))
		{
			name += "_";
		}

		return name;
	}

	static bool IsFolderFailure(Exception exception) =>
		exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or InvalidOperationException or System.Security.SecurityException;

	static SortMediaResult Failure(string error, string sourceFolder, string targetFolder) =>
		new(false, error, sourceFolder, targetFolder, 0, 0, 0, 0, 0, 0);
}
