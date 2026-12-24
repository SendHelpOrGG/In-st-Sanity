using InStSanity.Services.WebHost;
using Microsoft.Maui.ApplicationModel;

namespace InStSanity.Services.Api;

/// <summary><c>POST /api/toggle-fullscreen</c> — toggles the desktop window between full screen and its previous windowed state.</summary>
public sealed class ToggleFullscreenEndpoint : IApiEndpoint
{
	public string Route => "/api/toggle-fullscreen";

#if WINDOWS
	static Windows.Graphics.RectInt32? _windowedBounds;
	static bool _wasMaximized;
#endif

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
			await MainThread.InvokeOnMainThreadAsync(() =>
			{
				try
				{
					var mauiWindow = Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault();
					if (mauiWindow?.Handler?.PlatformView is Microsoft.UI.Xaml.Window platformWindow)
					{
						var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(platformWindow);
						var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
						var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
						if (appWindow is not null)
						{
							if (appWindow.Presenter.Kind == Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen)
							{
								appWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.Overlapped);
								try
								{
									if (Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported())
									{
										appWindow.TitleBar.ExtendsContentIntoTitleBar = true;
										appWindow.TitleBar.PreferredHeightOption = Microsoft.UI.Windowing.TitleBarHeightOption.Collapsed;
									}
								}
								catch
								{
									// best-effort
								}
								try
								{
									if (_wasMaximized)
									{
										if (appWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter maximized)
											maximized.Maximize();
									}
									else if (_windowedBounds is { } bounds)
									{
										appWindow.MoveAndResize(bounds);
									}
								}
								catch
								{
									// best-effort
								}
								_windowedBounds = null;
								_wasMaximized = false;
								fullscreen = false;
							}
							else
							{
								try
								{
									_wasMaximized = appWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter overlapped && overlapped.State == Microsoft.UI.Windowing.OverlappedPresenterState.Maximized;
									var pos = appWindow.Position;
									var size = appWindow.Size;
									_windowedBounds = new Windows.Graphics.RectInt32(pos.X, pos.Y, size.Width, size.Height);
								}
								catch
								{
									_windowedBounds = null;
									_wasMaximized = false;
								}
								appWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen);
								fullscreen = true;
							}
							ok = true;
						}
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
