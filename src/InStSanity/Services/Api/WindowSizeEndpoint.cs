using System.Text.Json;
using InStSanity.Platforms.Windows;
using InStSanity.Services.WebHost;
using Microsoft.Maui.ApplicationModel;

namespace InStSanity.Services.Api;

/// <summary>
/// <c>GET/POST /api/window-size</c> — reads or changes the fixed desktop window size preset.
/// The window keeps its 16:10 shape and is capped to fit the primary display's work area.
/// </summary>
public sealed class WindowSizeEndpoint : IApiEndpoint
{
	public string Route => "/api/window-size";

	public async Task<HttpResponseInfo> HandleAsync(
		HttpRequestInfo request,
		CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		if (request.Method == "GET")
		{
			return await BuildStateAsync(null, cancellationToken);
		}

		if (request.Method != "POST")
		{
			return HttpResponseInfo.Error("method_not_allowed", 405);
		}

		if (request.Body.Length == 0 || request.Body.Length > 4096)
		{
			return HttpResponseInfo.Error("invalid_request", 400);
		}

		string? requestedSize;
		try
		{
			using var document = JsonDocument.Parse(request.Body, new JsonDocumentOptions { MaxDepth = 8 });
			if (document.RootElement.ValueKind != JsonValueKind.Object ||
				!document.RootElement.TryGetProperty("size", out var sizeValue) ||
				sizeValue.ValueKind != JsonValueKind.String)
			{
				return HttpResponseInfo.Error("invalid_request", 400);
			}

			requestedSize = sizeValue.GetString();
		}
		catch (JsonException)
		{
			return HttpResponseInfo.Error("invalid_request", 400);
		}

#if WINDOWS
		var preset = AppWindowSizing.FindPreset(requestedSize);
		if (preset is null)
		{
			return HttpResponseInfo.Error("unknown_size", 400);
		}

		return await BuildStateAsync(preset.Id, cancellationToken);
#else
		await Task.CompletedTask;
		return HttpResponseInfo.Json(new { ok = false, desktop = false });
#endif
	}

	static async Task<HttpResponseInfo> BuildStateAsync(string? newPresetId, CancellationToken cancellationToken)
	{
#if WINDOWS
		var ok = false;
		var size = AppWindowSizing.GetSavedPreset();
		var width = 0.0;
		var height = 0.0;
		var fullscreen = false;
		var presets = new List<object>();
		try
		{
			await MainThread.InvokeOnMainThreadAsync(() =>
			{
				try
				{
					var appWindow = AppWindowSizing.GetMainAppWindow();
					if (appWindow is null)
						return;

					if (newPresetId is not null)
					{
						size = AppWindowSizing.NormalizePreset(newPresetId);
						AppWindowSizing.SavePreset(size);
						if (appWindow.Presenter.Kind != Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen)
						{
							if (!AppWindowSizing.ApplyFixedWindow(appWindow, size))
								return;
						}
					}

					fullscreen = appWindow.Presenter.Kind == Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen;
					var effective = AppWindowSizing.GetEffectiveDipSize(appWindow, size);
					width = effective.Width;
					height = effective.Height;
					foreach (var preset in AppWindowSizing.Presets)
					{
						var presetSize = AppWindowSizing.GetEffectiveDipSize(appWindow, preset.Id);
						presets.Add(new { id = preset.Id, label = preset.Label, width = presetSize.Width, height = presetSize.Height });
					}
					ok = true;
				}
				catch
				{
					// best-effort
				}
			});
		}
		catch
		{
			// best-effort
		}

		if (!ok)
		{
			return HttpResponseInfo.Json(new { ok = false, desktop = false });
		}

		return HttpResponseInfo.Json(new { ok = true, size, width, height, fullscreen, presets });
#else
		await Task.CompletedTask;
		return HttpResponseInfo.Json(new { ok = false, desktop = false });
#endif
	}
}
