using InStSanity.Platforms.Windows;
using InStSanity.Services.Api;
using InStSanity.Services.Browser;
using InStSanity.Services.Downloads;
using InStSanity.Services.Images;
using InStSanity.Services.Instagram;
using InStSanity.Services.WebHost;
using InStSanity.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.LifecycleEvents;
#if WINDOWS
using Microsoft.UI;
using Microsoft.UI.Windowing;
using WinRT.Interop;
#endif

namespace InStSanity;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
#if WINDOWS
		// Must run before the first WebView2 is created.
		WindowsWebViewEnvironment.Configure();
#endif

		var builder = MauiApp.CreateBuilder();

		builder.UseMauiApp<App>();

#if DEBUG
		builder.Logging.AddDebug();
#endif

#if WINDOWS
		// The desktop app uses a fixed-size, borderless window with no native title bar
		// or drag area. The web UI carries its own window controls; Settings -> App size
		// selects the fixed window scale while keeping the 16:10 shape.
		builder.ConfigureLifecycleEvents(events =>
		{
			events.AddWindows(windows => windows.OnWindowCreated(platformWindow =>
			{
				try
				{
					platformWindow.ExtendsContentIntoTitleBar = false;
					var handle = WindowNative.GetWindowHandle(platformWindow);
					var id = Win32Interop.GetWindowIdFromWindow(handle);
					var appWindow = AppWindow.GetFromWindowId(id);
					if (appWindow is null)
						return;

					// The web UI carries the app branding; keep the native caption text empty.
					appWindow.Title = string.Empty;

					// The taskbar must show the imp app icon. ApplicationIcon covers the exe;
					// this pins the window itself to the same .ico.
					try
					{
						var iconPath = Path.Combine(AppContext.BaseDirectory, "appicon.ico");
						if (File.Exists(iconPath))
							appWindow.SetIcon(iconPath);
					}
					catch
					{
						// The icon is cosmetic; never block window creation over it.
					}

					AppWindowSizing.ApplyPreset(appWindow, AppWindowSizing.GetSavedPreset());

					// Full screen and back can make WinUI re-apply the native frame. Reapply
					// the saved corner style and frame cleanup after each presenter or size change.
					try
					{
						appWindow.Changed += (_, args) =>
						{
							if (args.DidPresenterChange || args.DidSizeChange)
								AppWindowSizing.ReapplyCornerStyle(appWindow);
						};
					}
					catch
					{
						// best-effort; the window stays usable if the event cannot be attached.
					}

					// WinUI 3 can leave the client area white after the borderless presenter
					// is applied at startup while the WebView2 page keeps running, and it can
					// drop the window from the taskbar. One low-priority pass after creation
					// keeps the taskbar button, shows the window if it stayed hidden, and
					// forces a real resize so the page paints again. The pass is scheduled
					// here so it also runs when the first Activated event never arrives.
					var startupRepairScheduled = false;
					void ScheduleStartupRepair()
					{
						if (startupRepairScheduled)
							return;
						startupRepairScheduled = true;

						var dispatcher = platformWindow.DispatcherQueue;
						if (dispatcher is null)
							return;
						dispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
						{
							try
							{
								await Task.Delay(250);
								var taskbar = AppWindowSizing.EnsureTaskbarWindow(appWindow);
								AppWindowSizing.NudgeRepaint(appWindow);
								AppDiagnostics.Write("window.show",
									$"presenter={appWindow.Presenter.Kind}; taskbar={taskbar}; repaint-nudge=done; size={appWindow.Size.Width}x{appWindow.Size.Height}; {AppWindowSizing.DescribeWindow(appWindow)}");
							}
							catch (Exception exception)
							{
								AppDiagnostics.WriteException("window.repaint-nudge-failed", exception);
							}
						});
					}

					// Re-check once on first activation in case MAUI maps its own presenter
					// or size after the window-created hook. ApplyPreset changes the
					// attached presenter in place for windowed sizes.
					var sizingApplied = false;
					platformWindow.Activated += (_, _) =>
					{
						if (sizingApplied)
							return;
						sizingApplied = true;
						AppWindowSizing.ApplyPreset(appWindow, AppWindowSizing.GetSavedPreset());
						ScheduleStartupRepair();
					};

					ScheduleStartupRepair();
				}
				catch
				{
					// best-effort; the web app stays usable even if native sizing fails.
				}
			}));
		});
#endif

		// ── Web layer hosting (see docs/hybrid-port-plan.md) ────────────────────
		// The ported UI is the original web app served by an in-process loopback host.
		// It talks to that host exactly as it talked to its own local backend, so its
		// /api/* calls never leave the machine.
		builder.Services.AddSingleton<InstagramGate>();
		builder.Services.AddSingleton<CacheSettingsStore>();
		builder.Services.AddSingleton<ResolvedPostStore>();
		builder.Services.AddSingleton<InstagramHttp>();
		builder.Services.AddSingleton<SaveFreeClient>();
		builder.Services.AddSingleton<InstagramResolver>();
		builder.Services.AddSingleton<MediaCache>();
		builder.Services.AddSingleton<InstagramBrowserWindowService>();
		builder.Services.AddSingleton<SelectedMediaDownloadService>();
		builder.Services.AddSingleton<BrowserMediaQueueService>();
		builder.Services.AddSingleton<IFolderPickerService, WindowsFolderPickerService>();
		builder.Services.AddSingleton<INativeFilePickerService, WindowsNativeFilePickerService>();
		builder.Services.AddSingleton<NativePickedFileStore>();
		builder.Services.AddSingleton<IDownloadFolderOpener, WindowsDownloadFolderOpener>();
		builder.Services.AddSingleton<PhotoResizeService>();

		// /api/image and /api/download-photo share one implementation, differing only in
		// how the payload is presented.
		builder.Services.AddSingleton<IApiEndpoint>(services => new MediaProxyEndpoint(
			services.GetRequiredService<InstagramHttp>(),
			services.GetRequiredService<MediaCache>(),
			services.GetRequiredService<CacheSettingsStore>(),
			services.GetRequiredService<ILogger<MediaProxyEndpoint>>(),
			"/api/image"));

		builder.Services.AddSingleton<IApiEndpoint>(services => new MediaProxyEndpoint(
			services.GetRequiredService<InstagramHttp>(),
			services.GetRequiredService<MediaCache>(),
			services.GetRequiredService<CacheSettingsStore>(),
			services.GetRequiredService<ILogger<MediaProxyEndpoint>>(),
			"/api/download-photo",
			asAttachment: true));

		builder.Services.AddSingleton<IApiEndpoint, DownloadSelectedEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, DownloadHistoryEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, SortMediaEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, PickNativeFilesEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, NativePickedFileContentEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, ResizeNativeFileUploadEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, ResizeUploadEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, ResizeConvertEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, OpenDownloadFolderEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, ExitAppEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, CollapseWindowEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, ToggleFullscreenEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, WindowSizeEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, WindowCornersEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, OpenInstagramBrowserEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, InstagramBrowserViewEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, InstagramSessionEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, InstagramLogoutEndpoint>();

		// The resolve routes are what turn an imported URL into a cover image, an owner,
		// a caption and a carousel. SaveFreeClient is the fallback for posts Instagram
		// refuses to serve logged out (ported from fetch_via_savefree in server.py). Without them every card keeps an empty coverUrl and
		// the grid's "server unreachable" note comes on — see InstagramResolver.
		builder.Services.AddSingleton<IApiEndpoint, BrowseFolderEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, ResolvePostEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, ResolveBatchEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, ResolveOwnersEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, CachedPostsEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, CachedSummariesEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, CacheEndpoint>();
		builder.Services.AddSingleton<IApiEndpoint, InstagramStatusEndpoint>();

		// The visible Instagram browser is hosted natively by MainPage and opened via
		// OpenInstagramBrowserEndpoint. The Browser page drives it through
		// InstagramBrowserViewEndpoint and reads account state from InstagramSessionEndpoint;
		// InstagramLogoutEndpoint clears the persistent profile session. Instagram
		// credentials are entered only on Instagram; the session routes merely reflect
		// what the user did there. Other unregistered API routes continue to return 501
		// from LoopbackHost.

		builder.Services.AddSingleton<LoopbackHost>();

		// ── MVVM ────────────────────────────────────────────────────────────────
		//   App ← MainPage ← MainPageViewModel ← LoopbackHost
		//
		// AppShell.xaml (the native side-panel shell built earlier) is intentionally not
		// registered: the web layer draws its own shell. See the note in AppShell.xaml.
		builder.Services.AddSingleton<MainPageViewModel>();
		builder.Services.AddSingleton<MainPage>();

		return builder.Build();
	}
}
