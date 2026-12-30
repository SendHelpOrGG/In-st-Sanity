using InStSanity.Platforms.Windows;
using InStSanity.Services.WebHost;
using Microsoft.Maui.ApplicationModel;

namespace InStSanity.Services.Api;

/// <summary><c>POST /api/toggle-fullscreen</c> — toggles the desktop window between full screen and its fixed windowed size.</summary>
public sealed class ToggleFullscreenEndpoint : IApiEndpoint
{
	public string Route => "/api/toggle-fullscreen";

	public async Task<HttpResponseInfo> HandleAsync(
		HttpRequestInfo request,
		CancellationToken cancellationToken)
	{
		if (request.Method != "POST")
		{
			return HttpResponseInfo.Error("method_not_allowed", 405);
		}

		cancellationToken.ThrowIfCancellationRequested();

		var fullscreen = false;
		var ok = false;
#if WINDOWS
		try
		{
			await MainThread.InvokeOnMainThreadAsync(async () =>
			{
				try
				{
					var appWindow = AppWindowSizing.GetMainAppWindow();
					if (appWindow is null)
						return;

					if (appWindow.Presenter.Kind == Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen)
					{
						var windowed = AppWindowSizing.GetLastWindowedPreset();
						// Leave full screen the same way the top bar drag does, so WinUI restores
						// the windowed window itself and the frame stays clean on Windows 10.
						ok = await AppWindowSizing.ExitFullScreenAsync(appWindow, windowed);
						if (ok)
							AppWindowSizing.SavePreset(windowed);
						fullscreen = false;
					}
					else
					{
						// Remove the rounded clip before the presenter changes so the full
						// screen window is not cut to the old windowed size.
						AppWindowSizing.ClearCornerRegion(appWindow);
						appWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen);
						AppWindowSizing.ReapplyCornerStyle(appWindow);
						ok = appWindow.Presenter.Kind == Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen;
						fullscreen = ok;
					}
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
#endif
		return HttpResponseInfo.Json(new { ok, fullscreen });
	}
}
