using System.Text.Json;
using InStSanity.Platforms.Windows;
using InStSanity.Services.WebHost;
using Microsoft.Maui.ApplicationModel;

namespace InStSanity.Services.Api;

/// <summary>
/// <c>GET/POST /api/window-corners</c> — reads or changes the rounded corners of the
/// desktop window. The setting is saved on this PC and applies at the next start too.
/// </summary>
public sealed class WindowCornersEndpoint : IApiEndpoint
{
	public string Route => "/api/window-corners";

	public async Task<HttpResponseInfo> HandleAsync(
		HttpRequestInfo request,
		CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		if (request.Method == "GET")
		{
			return await BuildStateAsync(null, null, cancellationToken);
		}

		if (request.Method != "POST")
		{
			return HttpResponseInfo.Error("method_not_allowed", 405);
		}

		if (request.Body.Length == 0 || request.Body.Length > 4096)
		{
			return HttpResponseInfo.Error("invalid_request", 400);
		}

		bool? enabled = null;
		int? radius = null;
		try
		{
			using var document = JsonDocument.Parse(request.Body, new JsonDocumentOptions { MaxDepth = 8 });
			if (document.RootElement.ValueKind != JsonValueKind.Object)
			{
				return HttpResponseInfo.Error("invalid_request", 400);
			}

			if (document.RootElement.TryGetProperty("enabled", out var enabledValue))
			{
				if (enabledValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
				{
					return HttpResponseInfo.Error("invalid_request", 400);
				}
				enabled = enabledValue.GetBoolean();
			}

			if (document.RootElement.TryGetProperty("radius", out var radiusValue))
			{
				if (radiusValue.ValueKind != JsonValueKind.Number || !radiusValue.TryGetInt32(out var parsedRadius))
				{
					return HttpResponseInfo.Error("invalid_request", 400);
				}
				radius = parsedRadius;
			}
		}
		catch (JsonException)
		{
			return HttpResponseInfo.Error("invalid_request", 400);
		}

		if (enabled is null && radius is null)
		{
			return HttpResponseInfo.Error("invalid_request", 400);
		}

#if WINDOWS
		return await BuildStateAsync(enabled, radius, cancellationToken);
#else
		await Task.CompletedTask;
		return HttpResponseInfo.Json(new { ok = false, desktop = false });
#endif
	}

	static async Task<HttpResponseInfo> BuildStateAsync(
		bool? newEnabled,
		int? newRadius,
		CancellationToken cancellationToken)
	{
#if WINDOWS
		var ok = false;
		var enabled = AppWindowSizing.GetRoundCorners();
		var radius = AppWindowSizing.GetCornerRadius();
		try
		{
			await MainThread.InvokeOnMainThreadAsync(() =>
			{
				try
				{
					var appWindow = AppWindowSizing.GetMainAppWindow();
					if (appWindow is null)
						return;

					if (newEnabled is not null || newRadius is not null)
					{
						enabled = newEnabled ?? AppWindowSizing.GetRoundCorners();
						radius = AppWindowSizing.ClampCornerRadius(newRadius ?? AppWindowSizing.GetCornerRadius());
						AppWindowSizing.SaveCornerStyle(enabled, radius);
						AppWindowSizing.ApplyCornerStyle(appWindow, enabled, radius);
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

		return HttpResponseInfo.Json(new
		{
			ok = true,
			desktop = true,
			enabled,
			radius,
			minRadius = AppWindowSizing.MinCornerRadiusDip,
			maxRadius = AppWindowSizing.MaxCornerRadiusDip,
		});
#else
		await Task.CompletedTask;
		return HttpResponseInfo.Json(new { ok = false, desktop = false });
#endif
	}
}
