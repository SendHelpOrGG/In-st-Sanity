using System.Text.Json;
using InStSanity.Services.Downloads;
using InStSanity.Services.WebHost;
using Microsoft.Extensions.Logging;

namespace InStSanity.Services.Api;

/// <summary>
/// <c>POST /api/sort-media</c> — sorts media files into one folder per account name.
/// Body: <c>{"folder":"~/Pictures/Instagram","copyToNewFolder":true}</c>. With
/// <c>copyToNewFolder</c> true the files are copied into <c>&lt;folder&gt; (sorted)</c> next to
/// the source folder; with false they are moved into account folders inside the source folder.
/// </summary>
public sealed class SortMediaEndpoint : IApiEndpoint
{
	readonly ILogger<SortMediaEndpoint> _logger;

	public SortMediaEndpoint(ILogger<SortMediaEndpoint> logger)
	{
		_logger = logger;
	}

	public string Route => "/api/sort-media";

	public async Task<HttpResponseInfo> HandleAsync(HttpRequestInfo request, CancellationToken cancellationToken)
	{
		if (request.Method != "POST")
		{
			return HttpResponseInfo.Error("method_not_allowed", 405);
		}

		if (request.Body.Length == 0 || request.Body.Length > 4096)
		{
			return HttpResponseInfo.Error("invalid_request", 400);
		}

		string? folder = null;
		var copyToNewFolder = true;
		try
		{
			using var document = JsonDocument.Parse(request.Body, new JsonDocumentOptions { MaxDepth = 8 });
			var root = document.RootElement;
			if (root.ValueKind != JsonValueKind.Object)
			{
				return HttpResponseInfo.Error("invalid_request", 400);
			}

			if (root.TryGetProperty("folder", out var folderValue))
			{
				if (folderValue.ValueKind == JsonValueKind.String)
				{
					folder = folderValue.GetString();
				}
				else if (folderValue.ValueKind != JsonValueKind.Null)
				{
					return HttpResponseInfo.Error("invalid_request", 400);
				}
			}

			if (root.TryGetProperty("copyToNewFolder", out var copyValue))
			{
				if (copyValue.ValueKind == JsonValueKind.True)
				{
					copyToNewFolder = true;
				}
				else if (copyValue.ValueKind == JsonValueKind.False)
				{
					copyToNewFolder = false;
				}
				else
				{
					return HttpResponseInfo.Error("invalid_request", 400);
				}
			}
		}
		catch (JsonException)
		{
			return HttpResponseInfo.Error("invalid_request", 400);
		}

		try
		{
			var result = await Task.Run(() => MediaFolderSorter.Sort(folder, copyToNewFolder, cancellationToken), cancellationToken).ConfigureAwait(false);
			return HttpResponseInfo.Json(new
			{
				ok = result.Ok,
				error = result.Error,
				sourceFolder = result.SourceFolder,
				targetFolder = result.TargetFolder,
				scannedCount = result.ScannedCount,
				sortedCount = result.SortedCount,
				skippedCount = result.SkippedCount,
				unsortedCount = result.UnsortedCount,
				failedCount = result.FailedCount,
				folderCount = result.FolderCount,
			});
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (Exception exception)
		{
			_logger.LogWarning(exception, "Sorting media files failed");
			return HttpResponseInfo.Json(new
			{
				ok = false,
				error = "sort_failed",
				sourceFolder = string.Empty,
				targetFolder = string.Empty,
				scannedCount = 0,
				sortedCount = 0,
				skippedCount = 0,
				unsortedCount = 0,
				failedCount = 0,
				folderCount = 0,
			});
		}
	}
}
