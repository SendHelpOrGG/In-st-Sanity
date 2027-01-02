using System.Text.Json;
using System.Threading;
using InStSanity.Platforms.Windows;
using InStSanity.Services.Browser;
using InStSanity.Services.Downloads;
using InStSanity.Services.Instagram;
using InStSanity.ViewModels;
using Microsoft.Maui.ApplicationModel;

namespace InStSanity;

public partial class MainPage : ContentPage
{
	const string InstagramHomeUrl = "https://www.instagram.com/";
	const long BrowserFolderOpenDuplicateWindowMs = 750;
	static readonly JsonSerializerOptions QueueJsonOptions = new(JsonSerializerDefaults.Web);

	readonly InstagramBrowserWindowService _browserWindow;
	readonly BrowserMediaQueueService _browserMediaQueue;
	readonly InstagramHttp _instagramHttp;
	readonly InstagramResolver _instagramResolver;
	WebView? _instagramBrowserView;
	string? _currentInstagramUrl;
	InstagramBrowserRegion? _instagramBrowserRegion;
	long _lastStickerCursorForwardedAtMs;
	long _lastBrowserFolderOpenRequestAtMs;
	string _lastBrowserFolderOpenAction = string.Empty;
	bool _hasBrowserFolderOpenRequest;
	readonly SemaphoreSlim _browserOverlayMessageGate = new(1, 1);
	string _cachedBrowserOverlayThemeJson = "null";
	DateTime _browserOverlayThemeCachedAtUtc = DateTime.MinValue;

	// Last confirmed identity: the page probe can miss it on pages without the profile
	// markup and the account API can be unavailable, so keep the name instead of flapping.
	const string AccountUsernameKey = "ig_account_username";
	const string AccountFullNameKey = "ig_account_full_name";
	const string AccountPicKey = "ig_account_pic";
	const int StartupNavigationTimeoutSeconds = 15;
	const int StartupUiTimeoutSeconds = 15;
	const string StartupProbeScript = "(()=>{const body=document.body;const app=document.querySelector('.app');const grid=document.getElementById('postGrid');const boot=document.getElementById('lsBoot');const started=window.__instSanityAppStarted===true;const blocked=!!body?.classList.contains('app-startup-blocked');return JSON.stringify({ready:!!(app&&grid&&started&&!boot&&!blocked&&grid.innerHTML.trim()),hasApp:!!app,hasGrid:!!grid,started,boot:!!boot,blocked,hasStartHook:typeof window.startAppAfterLoadingScreen==='function',url:String(location.href||''),error:String(window.__instSanityStartupError||'')})})()";
	const string StartupRecoveryScript = "(()=>{try{document.getElementById('lsBoot')?.remove();document.body?.classList.remove('app-startup-blocked');if(!window.__instSanityAppStarted&&typeof window.startAppAfterLoadingScreen==='function')window.startAppAfterLoadingScreen();return 'recovery-requested'}catch(e){return String(e&&e.message||e)}})()";
	int _startupMonitorGeneration;
	volatile bool _mainWebAppNavigationCompleted;
	string _knownAccountUsername = string.Empty;
	string _knownAccountFullName = string.Empty;
	string _knownAccountPic = string.Empty;

	public MainPage(
		MainPageViewModel viewModel,
		InstagramBrowserWindowService browserWindow,
		BrowserMediaQueueService browserMediaQueue,
		InstagramHttp instagramHttp,
		InstagramResolver instagramResolver)
	{
		InitializeComponent();

		BindingContext = viewModel;
		_browserWindow = browserWindow;
		_browserMediaQueue = browserMediaQueue;
		_instagramHttp = instagramHttp;
		_instagramResolver = instagramResolver;
		browserWindow.OpenRequested += OnInstagramBrowserOpenRequested;
		browserWindow.NavigateRequested += OnInstagramBrowserNavigateRequested;
		browserWindow.CommandRequested += OnInstagramBrowserCommandRequested;
		browserWindow.RegionRequested += OnInstagramBrowserRegionRequested;
		browserWindow.CookieSyncHandler = () => MainThread.InvokeOnMainThreadAsync<bool>(SyncInstagramCookiesAsync);
		browserWindow.SessionRefreshHandler = () => MainThread.InvokeOnMainThreadAsync<bool>(RefreshInstagramAccountSafeAsync);
		browserWindow.LogoutHandler = () => MainThread.InvokeOnMainThreadAsync<bool>(LogoutInstagramAsync);
		browserMediaQueue.StateChanged += OnBrowserMediaQueueStateChanged;
		browserMediaQueue.ItemCompleted += OnBrowserQueueItemCompleted;

		// Links opened by the app UI belong in the system browser (Windows only; the
		// guard keeps the platform-specific intent explicit).
#if WINDOWS
		WebViewBootstrapper.Attach(WebAppView);

		// Restore the last-known account immediately without creating WebView2. The
		// Instagram browser is warmed only after the loading-screen animation completes.
		RestoreKnownAccount();
#endif
		StartStartupNavigationWatchdog();
	}

	async void OnWebAppNavigated(object? sender, WebNavigatedEventArgs e)
	{
		var generation = Interlocked.Increment(ref _startupMonitorGeneration);
		_mainWebAppNavigationCompleted = true;
		System.Diagnostics.Debug.WriteLine(
			$"[In-st-Sanity] main WebView navigated result={e.Result} source={GetWebAppUrlForDiagnostics()}");

		if (e.Result != WebNavigationResult.Success)
		{
			ShowStartupFailure(
				$"Could not load the app UI from {GetWebAppUrlForDiagnostics()} ({e.Result}).\n" +
				"Check the startup log, then retry.");
			return;
		}

		// Let the HTML loading animation show after the document arrives, but verify the
		// host returned this app rather than a successful HTTP error/empty document.
		StartupOverlay.IsVisible = false;
#if WINDOWS
		// The borderless window can leave the WebView2 surface unpainted until it is laid
		// out again; force one layout pass when the app document arrives.
		WebViewBootstrapper.NudgeMainViewLayout(WebAppView);
#endif
		var snapshot = await ReadWebAppStartupSnapshotAsync();
		if (generation != Volatile.Read(ref _startupMonitorGeneration)) return;
		if (snapshot is { HasApp: false })
		{
			ShowStartupFailure(
				$"The local page responded, but the app shell was missing.\n{DescribeStartupSnapshot(snapshot)}");
			return;
		}

		if (snapshot?.Ready != true)
		{
			_ = WatchForAppStartupAsync(generation);
		}
	}

	void StartStartupNavigationWatchdog()
	{
		var generation = Interlocked.Increment(ref _startupMonitorGeneration);
		_mainWebAppNavigationCompleted = false;
		_ = WatchForNavigationAsync(generation);
	}

	async Task WatchForNavigationAsync(int generation)
	{
		await Task.Delay(TimeSpan.FromSeconds(StartupNavigationTimeoutSeconds));
		if (generation != Volatile.Read(ref _startupMonitorGeneration) || _mainWebAppNavigationCompleted) return;
		await MainThread.InvokeOnMainThreadAsync(() =>
		{
			if (generation != Volatile.Read(ref _startupMonitorGeneration) || _mainWebAppNavigationCompleted) return;
			ShowStartupFailure(
				$"The app page did not respond after {StartupNavigationTimeoutSeconds} seconds.\n" +
				$"URL: {GetWebAppUrlForDiagnostics()}\n" +
				"Check the [In-st-Sanity] host line in Visual Studio Output, then retry.");
		});
	}

	async Task WatchForAppStartupAsync(int generation)
	{
		await Task.Delay(TimeSpan.FromSeconds(StartupUiTimeoutSeconds));
		if (generation != Volatile.Read(ref _startupMonitorGeneration)) return;

		var snapshot = await ReadWebAppStartupSnapshotAsync();
		if (snapshot?.Ready == true || generation != Volatile.Read(ref _startupMonitorGeneration)) return;

		// If the local document loaded but its boot animation stalled, dismiss only that
		// animation and invoke the app's normal post-animation entry point as a failsafe.
		if (snapshot is { HasApp: true, HasStartHook: true })
		{
			try
			{
				await MainThread.InvokeOnMainThreadAsync<string>(() => WebAppView.EvaluateJavaScriptAsync(StartupRecoveryScript));
				await Task.Delay(TimeSpan.FromSeconds(1));
				snapshot = await ReadWebAppStartupSnapshotAsync();
			}
			catch (Exception exception)
			{
				System.Diagnostics.Debug.WriteLine(
					$"[In-st-Sanity] startup recovery failed: {exception.GetType().Name}: {exception.Message}");
			}
		}

		if (snapshot?.Ready == true || generation != Volatile.Read(ref _startupMonitorGeneration)) return;
		await MainThread.InvokeOnMainThreadAsync(() =>
		{
			if (generation == Volatile.Read(ref _startupMonitorGeneration))
			{
				ShowStartupFailure(
					$"The app page opened, but its UI did not finish starting.\n{DescribeStartupSnapshot(snapshot)}");
			}
		});
	}

	async Task<WebAppStartupSnapshot?> ReadWebAppStartupSnapshotAsync()
	{
		try
		{
			var raw = await MainThread.InvokeOnMainThreadAsync<string>(
				() => WebAppView.EvaluateJavaScriptAsync(StartupProbeScript));
			var json = raw.Trim();
			if (json.StartsWith('"'))
			{
				json = JsonSerializer.Deserialize<string>(json) ?? json;
			}
			else if (json.StartsWith("{\\\"", StringComparison.Ordinal))
			{
				// Some MAUI WebView handlers remove a returned JS string's outer quotes
				// but leave escaped property quotes, e.g. {\\"ready\\":true}.
				json = JsonSerializer.Deserialize<string>($"\"{json}\"") ?? json;
			}

			using var document = JsonDocument.Parse(json);
			var root = document.RootElement;
			return new WebAppStartupSnapshot(
				GetStartupBoolean(root, "ready"),
				GetStartupBoolean(root, "hasApp"),
				GetStartupBoolean(root, "hasGrid"),
				GetStartupBoolean(root, "started"),
				GetStartupBoolean(root, "boot"),
				GetStartupBoolean(root, "blocked"),
				GetStartupBoolean(root, "hasStartHook"),
				GetStartupString(root, "url"),
				GetStartupString(root, "error"));
		}
		catch (Exception exception)
		{
			System.Diagnostics.Debug.WriteLine(
				$"[In-st-Sanity] startup probe failed: {exception.GetType().Name}: {exception.Message}");
			return null;
		}
	}

	static bool GetStartupBoolean(JsonElement root, string name) =>
		root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

	static string GetStartupString(JsonElement root, string name) =>
		root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
			? value.GetString() ?? string.Empty
			: string.Empty;

	static string DescribeStartupSnapshot(WebAppStartupSnapshot? snapshot) => snapshot is null
		? "The WebView could not inspect the app page. Check the WebView2 error lines in Visual Studio Output."
		: $"app={snapshot.HasApp}, grid={snapshot.HasGrid}, started={snapshot.Started}, " +
		  $"boot={snapshot.BootOverlay}, blocked={snapshot.StartupBlocked}, startHook={snapshot.HasStartHook}, " +
		  $"url={snapshot.Url}" +
		  (string.IsNullOrWhiteSpace(snapshot.Error) ? string.Empty : $", startupError={snapshot.Error}");

	string GetWebAppUrlForDiagnostics() => WebAppView.Source is UrlWebViewSource source
		? source.Url ?? "(URL not set)"
		: "(no URL source)";

	void ShowStartupFailure(string message)
	{
		System.Diagnostics.Debug.WriteLine($"[In-st-Sanity] startup: {message.Replace('\r', ' ').Replace('\n', ' ')}");
		StartupOverlay.IsVisible = true;
		StartupSpinner.IsRunning = false;
		StartupSpinner.IsVisible = false;
		StartupRetryButton.IsVisible = true;
		StartupMessage.Text = message;
	}

	void OnStartupRetryClicked(object? sender, EventArgs e)
	{
		StartStartupNavigationWatchdog();
		StartupOverlay.IsVisible = true;
		StartupMessage.Text = "Retrying the local app page…";
		StartupSpinner.IsVisible = true;
		StartupSpinner.IsRunning = true;
		StartupRetryButton.IsVisible = false;

		try { WebAppView.Reload(); }
		catch (Exception exception)
		{
			ShowStartupFailure($"Could not retry the app page: {exception.Message}");
		}
	}

	sealed record WebAppStartupSnapshot(
		bool Ready,
		bool HasApp,
		bool HasGrid,
		bool Started,
		bool BootOverlay,
		bool StartupBlocked,
		bool HasStartHook,
		string Url,
		string Error);

	void OnInstagramBrowserOpenRequested(object? sender, string requestedUrl)
	{
		var isFirstOpen = _instagramBrowserView is null;
		var targetUrl = requestedUrl.Trim();
		if (targetUrl.Length == 0 && isFirstOpen)
		{
			targetUrl = InstagramHomeUrl;
		}

		Uri? targetUri = null;
		if (targetUrl.Length > 0 &&
			(!Uri.TryCreate(targetUrl, UriKind.Absolute, out targetUri) ||
			 !InstagramBrowserNavigationPolicy.IsAllowed(targetUri)))
		{
			// Nothing valid to show: keep the docked page hidden rather than paging away.
			return;
		}

		EnsureInstagramBrowserView();
		InstagramBrowserOverlay.IsVisible = true;

		if (targetUri is not null &&
			!string.Equals(_currentInstagramUrl, targetUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase))
		{
			NavigateInstagramBrowser(targetUri);
		}

		UpdateBrowserState();
		_ = SyncBrowserQueueToPageAsync(refreshTheme: true);
		_ = RefreshBrowserQueueLimitAsync();
	}

	void OnInstagramBrowserNavigateRequested(object? sender, string url)
	{
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
			!InstagramBrowserNavigationPolicy.IsAllowed(uri))
		{
			return;
		}

		EnsureInstagramBrowserView();
		InstagramBrowserOverlay.IsVisible = true;
		NavigateInstagramBrowser(uri);
		UpdateBrowserState();
		_ = SyncBrowserQueueToPageAsync(refreshTheme: true);
	}

	void OnInstagramBrowserCommandRequested(object? sender, string command)
	{
		switch (command)
		{
			case "back":
				if (_instagramBrowserView?.CanGoBack == true)
				{
					_instagramBrowserView.GoBack();
				}

				UpdateBrowserState();
				break;

			case "forward":
				if (_instagramBrowserView?.CanGoForward == true)
				{
					_instagramBrowserView.GoForward();
				}

				UpdateBrowserState();
				break;

			case "reload":
				_instagramBrowserView?.Reload();
				break;

			case "show":
				EnsureInstagramBrowserView();
				InstagramBrowserOverlay.IsVisible = true;
				UpdateBrowserState();
				_ = SyncBrowserQueueToPageAsync(refreshTheme: true);
				_ = RefreshBrowserQueueLimitAsync();
				break;

			case "hide":
				CloseInstagramBrowser();
				break;

			case "media-overlay-on":
			case "media-overlay-off":
				_ = SyncBrowserQueueToPageAsync();
				break;

			case "logout":
				_ = LogoutInstagramAsync();
				break;
		}
	}

	void OnInstagramBrowserRegionRequested(object? sender, InstagramBrowserRegion region)
	{
		// Dock the native page over the themed viewport of the Browser tab. The region
		// arrives in window-relative device-independent pixels, matching MAUI layout.
		_instagramBrowserRegion = region;
		InstagramBrowserOverlay.Margin = new Thickness(region.Left, region.Top, 0, 0);
		InstagramBrowserOverlay.WidthRequest = Math.Max(1, region.Width);
		InstagramBrowserOverlay.HeightRequest = Math.Max(1, region.Height);
	}

	void EnsureInstagramBrowserView()
	{
		if (_instagramBrowserView is not null)
		{
			return;
		}

		var browserView = new WebView
		{
			HorizontalOptions = LayoutOptions.Fill,
			VerticalOptions = LayoutOptions.Fill,
		};
		browserView.Navigating += OnInstagramBrowserNavigating;
		browserView.Navigated += OnInstagramBrowserNavigated;
		InstagramBrowserHost.Content = browserView;
		_instagramBrowserView = browserView;

#if WINDOWS
		WebViewBootstrapper.AttachInstagramBrowser(browserView, OnBrowserOverlayMessage);
		// Instagram navigates with history.pushState, which never raises Navigated;
		// without this the address bar would freeze on the URL the browser opened with.
		_ = WebViewBootstrapper.TrackSourceChangesAsync(browserView, url =>
		{
			if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && InstagramBrowserNavigationPolicy.IsAllowed(uri))
			{
				_currentInstagramUrl = uri.AbsoluteUri;
				UpdateBrowserState();
			}
		});

		_ = WatchInstagramBrowserUrlAsync(browserView);
#endif
	}

	/// <summary>
	/// Instagram moves between pages without real navigations, so event-driven URL
	/// tracking can miss hops (profile clicks especially). Reading the live location
	/// once a second keeps the address bar truthful no matter how the page moved.
	/// </summary>
	async Task WatchInstagramBrowserUrlAsync(WebView view)
	{
		var ticks = 0;
		while (_instagramBrowserView == view)
		{
			await Task.Delay(1000);
			if (_instagramBrowserView != view)
			{
				return;
			}

			string json;
			try
			{
				var core = await WebViewBootstrapper.WaitForCoreWebView2Async(view, TimeSpan.FromMilliseconds(400));
				if (core is null)
				{
					continue;
				}

				json = await WebViewBootstrapper.ExecOnUiAsync(core, "location.href");
			}
			catch
			{
				continue;
			}

			if (Uri.TryCreate(WebViewBootstrapper.TryUnwrapScriptJson(json), UriKind.Absolute, out var uri) &&
				InstagramBrowserNavigationPolicy.IsAllowed(uri) &&
				!string.Equals(_currentInstagramUrl, uri.AbsoluteUri, StringComparison.OrdinalIgnoreCase))
			{
				_currentInstagramUrl = uri.AbsoluteUri;
				UpdateBrowserState();

				// Instagram navigates like a single-page app, so opening your profile
				// never raises Navigated; re-probe right away to pick the name up.
				_ = RefreshInstagramAccountSafeAsync();
			}

			ticks++;
			if (ticks % 300 == 0)
			{
				// Keep the identity fresh without needing a navigation to trigger it.
				// Five minutes, not twenty seconds: a slow background probe is enough.
				_ = RefreshInstagramAccountSafeAsync();
			}
		}
	}

	void NavigateInstagramBrowser(Uri uri)
	{
		if (_instagramBrowserView is null || !InstagramBrowserNavigationPolicy.IsAllowed(uri))
		{
			return;
		}

		_currentInstagramUrl = uri.AbsoluteUri;
		_instagramBrowserView.Source = new UrlWebViewSource { Url = uri.AbsoluteUri };
	}

	void OnInstagramBrowserNavigating(object? sender, WebNavigatingEventArgs e)
	{
		if (Uri.TryCreate(e.Url, UriKind.Absolute, out var httpUri) &&
			httpUri.Scheme == Uri.UriSchemeHttp &&
			InstagramBrowserNavigationPolicy.IsAllowed(InstagramBrowserAddressParser.ToHttpsUri(httpUri)))
		{
			e.Cancel = true;
			NavigateInstagramBrowser(InstagramBrowserAddressParser.ToHttpsUri(httpUri));
			return;
		}

		if (!Uri.TryCreate(e.Url, UriKind.Absolute, out var uri) ||
			!InstagramBrowserNavigationPolicy.IsAllowed(uri))
		{
			// External sites open in the system browser; Instagram and Meta pages stay here.
			e.Cancel = true;
			if (Uri.TryCreate(e.Url, UriKind.Absolute, out var externalUri) &&
				(externalUri.Scheme == Uri.UriSchemeHttp || externalUri.Scheme == Uri.UriSchemeHttps))
			{
				_ = OpenExternalUriAsync(externalUri);
			}

			return;
		}

		_currentInstagramUrl = uri.AbsoluteUri;
	}

	void OnInstagramBrowserNavigated(object? sender, WebNavigatedEventArgs e)
	{
		if (Uri.TryCreate(e.Url, UriKind.Absolute, out var uri) &&
			InstagramBrowserNavigationPolicy.IsAllowed(uri))
		{
			_currentInstagramUrl = uri.AbsoluteUri;
		}

		UpdateBrowserState();
		_ = RefreshInstagramAccountSafeAsync();
		_ = SyncBrowserQueueToPageAsync(refreshTheme: true);
	}

	void UpdateBrowserState()
	{
		_browserWindow.SetOpenState(
			InstagramBrowserOverlay.IsVisible,
			_currentInstagramUrl ?? InstagramHomeUrl,
			_instagramBrowserView?.CanGoBack == true,
			_instagramBrowserView?.CanGoForward == true);
	}

	void OnBrowserMediaQueueStateChanged(BrowserMediaQueueSnapshot snapshot)
	{
		MainThread.BeginInvokeOnMainThread(() => _ = SyncBrowserQueueToPageAsync());
	}

	void OnBrowserQueueItemCompleted(BrowserQueueItemCompleted completed)
	{
		MainThread.BeginInvokeOnMainThread(() => _ = RecordBrowserQueueDownloadHistoryAsync(completed));
	}

	void OnBrowserOverlayMessage(string source, string message)
	{
		if (GetOverlayMessageAction(message) == "cursor-position")
		{
			if (IsTrustedInstagramBrowserSource(source) && TryReadBrowserCursorPosition(message, out var x, out var y))
			{
				MainThread.BeginInvokeOnMainThread(() => ForwardBrowserCursorToSticker(x, y));
			}
			return;
		}

		MainThread.BeginInvokeOnMainThread(() => _ = ProcessBrowserOverlayMessageAsync(source, message));
	}

	async Task ProcessBrowserOverlayMessageAsync(string source, string message)
	{
		if (GetOverlayMessageAction(message) != "toggle-media")
		{
			ProcessBrowserOverlayMessage(source, message);
			return;
		}

		await _browserOverlayMessageGate.WaitAsync();
		try
		{
			// The queue limit is a Settings value. Refresh it before a selection so a
			// changed limit applies without an app restart.
			await RefreshBrowserQueueLimitAsync();
			ProcessBrowserOverlayMessage(source, message);
		}
		finally
		{
			_browserOverlayMessageGate.Release();
		}
	}

	static string GetOverlayMessageAction(string message)
	{
		try
		{
			using var document = JsonDocument.Parse(message);
			return document.RootElement.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.String
				? action.GetString() ?? string.Empty
				: string.Empty;
		}
		catch (JsonException)
		{
			return string.Empty;
		}
	}

	static string? GetOverlayRequestId(string message)
	{
		try
		{
			using var document = JsonDocument.Parse(message);
			var root = document.RootElement;
			if (root.ValueKind != JsonValueKind.Object ||
				!root.TryGetProperty("requestId", out var requestId) ||
				requestId.ValueKind != JsonValueKind.String)
			{
				return null;
			}

			var value = requestId.GetString();
			return !string.IsNullOrWhiteSpace(value) && value.Length <= 80 ? value : null;
		}
		catch (JsonException)
		{
			return null;
		}
	}

	static bool IsTrustedInstagramBrowserSource(string? source)
	{
		if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
			uri.Port != 443 || uri.UserInfo.Length != 0)
		{
			return false;
		}

		var host = uri.IdnHost;
		return host.Equals("www.instagram.com", StringComparison.OrdinalIgnoreCase) ||
			host.Equals("instagram.com", StringComparison.OrdinalIgnoreCase);
	}

	static bool TryReadBrowserCursorPosition(string message, out double x, out double y)
	{
		x = 0;
		y = 0;
		try
		{
			using var document = JsonDocument.Parse(message);
			var root = document.RootElement;
			return root.ValueKind == JsonValueKind.Object &&
				root.TryGetProperty("v", out var version) && version.ValueKind == JsonValueKind.Number &&
				version.TryGetInt32(out var versionNumber) && versionNumber == 1 &&
				root.TryGetProperty("x", out var xValue) && xValue.ValueKind == JsonValueKind.Number && xValue.TryGetDouble(out x) && double.IsFinite(x) &&
				root.TryGetProperty("y", out var yValue) && yValue.ValueKind == JsonValueKind.Number && yValue.TryGetDouble(out y) && double.IsFinite(y);
		}
		catch (JsonException)
		{
			return false;
		}
	}

	void ForwardBrowserCursorToSticker(double cursorX, double cursorY)
	{
		var region = _instagramBrowserRegion;
		if (!InstagramBrowserOverlay.IsVisible || region is null ||
			!double.IsFinite(region.Left) || !double.IsFinite(region.Top) ||
			!double.IsFinite(region.Width) || !double.IsFinite(region.Height) || region.Width <= 0 || region.Height <= 0 ||
			cursorX < -2 || cursorY < -2 || cursorX > region.Width + 2 || cursorY > region.Height + 2)
		{
			return;
		}

		var now = Environment.TickCount64;
		if (now - _lastStickerCursorForwardedAtMs < 30) return;
		_lastStickerCursorForwardedAtMs = now;
		var appX = region.Left + Math.Clamp(cursorX, 0, region.Width);
		var appY = region.Top + Math.Clamp(cursorY, 0, region.Height);
		_ = UpdateStickerCursorInWebAppAsync(appX, appY);
	}

	async Task UpdateStickerCursorInWebAppAsync(double x, double y)
	{
		try
		{
			var coordinates = JsonSerializer.Serialize(new[] { x, y });
			var script = $"(()=>{{const p={coordinates};window.updateStickerEyesFromExternalCursor?.(p[0],p[1]);return true}})()";
			await WebAppView.EvaluateJavaScriptAsync(script);
		}
		catch
		{
			// The main app WebView may be navigating or closing; the next pointer move retries.
		}
	}

	void ProcessBrowserOverlayMessage(string source, string message)
	{
		var overlayAction = GetOverlayMessageAction(message);
		if (overlayAction is "open-download-folder" or "open-video-folder")
		{
			if (IsTrustedInstagramBrowserSource(source) && TryAcceptBrowserFolderOpenAction(overlayAction))
			{
				if (overlayAction == "open-video-folder") _ = OpenVideoFolderFromBrowserAsync();
				else _ = OpenDownloadFolderFromBrowserAsync();
			}
			return;
		}

		var command = _browserMediaQueue.HandleOverlayMessage(source, message);
		switch (command.Action)
		{
			case BrowserMediaOverlayAction.Ready:
				_ = SyncBrowserQueueToPageAsync();
				break;
			case BrowserMediaOverlayAction.StartDownload:
				_ = StartBrowserQueueDownloadAsync();
				break;
			case BrowserMediaOverlayAction.Rejected:
			{
				var errorRequestId = overlayAction == "toggle-media" ? GetOverlayRequestId(message) : null;
				AppDiagnostics.Write("browser-queue.rejected",
					$"action={overlayAction}; error={command.Error}; queue={_browserMediaQueue.GetSnapshot().Items.Count}; limit={_browserMediaQueue.MaxItems}");
				_ = SyncBrowserQueueToPageAsync(command.Error, errorRequestId: errorRequestId);
				break;
			}
		}
	}

	bool TryAcceptBrowserFolderOpenAction(string action)
	{
		var now = Environment.TickCount64;
		if (_hasBrowserFolderOpenRequest &&
			now - _lastBrowserFolderOpenRequestAtMs < BrowserFolderOpenDuplicateWindowMs)
		{
			System.Diagnostics.Debug.WriteLine(
				$"[In-st-Sanity] suppressed duplicate Browser folder-open action={action} previous={_lastBrowserFolderOpenAction}");
			return false;
		}

		_lastBrowserFolderOpenAction = action;
		_lastBrowserFolderOpenRequestAtMs = now;
		_hasBrowserFolderOpenRequest = true;
		return true;
	}

	async Task OpenDownloadFolderFromBrowserAsync()
	{
		try
		{
			await WebAppView.EvaluateJavaScriptAsync("window.openDownloadFolder?.()");
		}
		catch
		{
			// The main app WebView can be navigating while the native Browser is open.
		}
	}

	async Task OpenVideoFolderFromBrowserAsync()
	{
		try
		{
			await WebAppView.EvaluateJavaScriptAsync("window.openConfiguredVideoFolder?.()");
		}
		catch
		{
			// The main app WebView can be navigating while the native Browser is open.
		}
	}

	async Task StartBrowserQueueDownloadAsync()
	{
#if WINDOWS
		try
		{
			var core = await WebViewBootstrapper.WaitForCoreWebView2Async(WebAppView, TimeSpan.FromSeconds(5));
			if (core is null)
			{
				await SyncBrowserQueueToPageAsync("bridge_unavailable");
				return;
			}
			var raw = await WebViewBootstrapper.ExecOnUiAsync(core,
				"(()=>{try{const folders=window.getBrowserQueueFolderPreferences?.();if(!folders)return '{}';return JSON.stringify({photoFolder:String(folders.photoFolder||''),videoFolder:String(folders.videoFolder||''),separateVideoFolder:folders.separateVideoFolder===true,settingsReady:folders.settingsReady===true,noDuplicates:window.isNoDuplicatesEnabled?.()!==false})}catch(e){return '{}'}})()");
			var json = WebViewBootstrapper.TryUnwrapScriptJson(raw);
			using var preferences = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
			var root = preferences.RootElement;
			var settingsReady = root.TryGetProperty("settingsReady", out var settingsReadyValue) && settingsReadyValue.ValueKind == JsonValueKind.True;
			if (!settingsReady)
			{
				await SyncBrowserQueueToPageAsync("download_folders_unavailable");
				return;
			}
			var photoFolder = TryGetPreferenceString(root, "photoFolder") ?? "~/Pictures/Instagram";
			var separateVideoFolder = root.TryGetProperty("separateVideoFolder", out var separateValue) && separateValue.ValueKind == JsonValueKind.True;
			var videoFolder = separateVideoFolder ? TryGetPreferenceString(root, "videoFolder")?.Trim() : photoFolder;
			if (separateVideoFolder && string.IsNullOrWhiteSpace(videoFolder))
			{
				await SyncBrowserQueueToPageAsync("video_folder_unavailable");
				return;
			}
			var noDuplicates = !root.TryGetProperty("noDuplicates", out var duplicateValue) || duplicateValue.ValueKind != JsonValueKind.False;
			// The Saved Posts resolver endpoint refreshes the native WebView session before
			// resolving. The Browser queue calls the resolver directly, so sync it here too.
			await _browserWindow.EnsureSessionCookiesAsync(force: true);
			await Task.Run(() => _browserMediaQueue.DownloadAsync(photoFolder, videoFolder, noDuplicates));
		}
		catch
		{
			// Keep the selected media queued so a later retry can recover from a bridge error.
			await SyncBrowserQueueToPageAsync("bridge_unavailable");
		}
#else
		await Task.CompletedTask;
#endif
	}

	async Task RefreshBrowserQueueLimitAsync()
	{
#if WINDOWS
		try
		{
			var core = await WebViewBootstrapper.WaitForCoreWebView2Async(WebAppView, TimeSpan.FromSeconds(2));
			if (core is null) return;
			var raw = await WebViewBootstrapper.ExecOnUiAsync(core, "String(window.getBrowserQueueLimit?.()??'')");
			if (int.TryParse(WebViewBootstrapper.TryUnwrapScriptJson(raw)?.Trim(), out var limit))
			{
				_browserMediaQueue.SetMaxItems(limit);
			}
		}
		catch
		{
			// Keep the current queue limit when the app page is not ready.
		}
#else
		await Task.CompletedTask;
#endif
	}

	async Task SyncBrowserQueueToPageAsync(string? error = null, bool refreshTheme = false, string? errorRequestId = null)
	{
#if WINDOWS
		var view = _instagramBrowserView;
		if (view is null) return;
		try
		{
			var core = await WebViewBootstrapper.WaitForCoreWebView2Async(view, TimeSpan.FromSeconds(2));
			if (core is null) return;
			var snapshot = _browserMediaQueue.GetSnapshot();
			var pageSnapshot = new
			{
				items = snapshot.Items.Select(item => new
				{
					item.Key,
					item.Shortcode,
					item.SlideIndex,
					item.QueuePhotoIndex,
					item.ContentCount,
					item.IsVideo,
					item.ThumbnailUrl,
					item.Filename,
					item.Error,
					item.IsDownloaded,
					item.WasSkipped,
				}),
				isDownloading = snapshot.IsDownloading,
				currentIndex = snapshot.CurrentIndex,
				total = snapshot.Total,
				status = snapshot.Status,
				hasBeenOpened = snapshot.HasBeenOpened,
				maxItems = _browserMediaQueue.MaxItems,
				mediaOverlayEnabled = _browserWindow.GetState().MediaOverlayEnabled,
			};
			var snapshotJson = JsonSerializer.Serialize(pageSnapshot, QueueJsonOptions);
			var errorJson = JsonSerializer.Serialize(error, QueueJsonOptions);
			var errorRequestIdJson = JsonSerializer.Serialize(errorRequestId, QueueJsonOptions);
			var themeJson = await GetBrowserOverlayThemeJsonAsync(refreshTheme);
			var script = $"window.__instSanityReceiveQueueState?.({snapshotJson},{errorJson},{themeJson},{errorRequestIdJson})";
			await WebViewBootstrapper.ExecOnUiAsync(core, script);
		}
		catch
		{
			// The WebView can navigate or close while a queue update is being delivered.
		}
#endif
	}

	async Task<string> GetBrowserOverlayThemeJsonAsync(bool forceRefresh = false)
	{
#if WINDOWS
		if (!forceRefresh && DateTime.UtcNow - _browserOverlayThemeCachedAtUtc < TimeSpan.FromSeconds(10))
		{
			return _cachedBrowserOverlayThemeJson;
		}
		try
		{
			var core = await WebViewBootstrapper.WaitForCoreWebView2Async(WebAppView, TimeSpan.FromSeconds(2));
			if (core is null)
			{
				_cachedBrowserOverlayThemeJson = "null";
				_browserOverlayThemeCachedAtUtc = DateTime.UtcNow;
				return _cachedBrowserOverlayThemeJson;
			}
			var raw = await WebViewBootstrapper.ExecOnUiAsync(core,
				"(()=>{const s=getComputedStyle(document.body),v=(n,f)=>s.getPropertyValue(n).trim()||f;return JSON.stringify({panel:v('--t-sidebar-bg','rgba(17,24,32,.97)'),border:v('--t-line','#ffffff30'),ink:v('--t-ink','#f8fafc'),muted:v('--t-muted','#9fb1c1'),accent:v('--t-accent','#99f6e4'),accent2:v('--t-accent2','#2dd4bf'),buttonBg:v('--t-btn-bg','linear-gradient(135deg,#99f6e4,#2dd4bf)'),buttonInk:v('--t-btn-ink','#091318')})})()");
			var json = WebViewBootstrapper.TryUnwrapScriptJson(raw);
			if (string.IsNullOrWhiteSpace(json))
			{
				_cachedBrowserOverlayThemeJson = "null";
				_browserOverlayThemeCachedAtUtc = DateTime.UtcNow;
				return _cachedBrowserOverlayThemeJson;
			}
			using var document = JsonDocument.Parse(json);
			_cachedBrowserOverlayThemeJson = document.RootElement.GetRawText();
			_browserOverlayThemeCachedAtUtc = DateTime.UtcNow;
			return _cachedBrowserOverlayThemeJson;
		}
		catch
		{
			_cachedBrowserOverlayThemeJson = "null";
			_browserOverlayThemeCachedAtUtc = DateTime.UtcNow;
			return _cachedBrowserOverlayThemeJson;
		}
#else
		return "null";
#endif
	}

	async Task RecordBrowserQueueDownloadHistoryAsync(BrowserQueueItemCompleted completed)
	{
#if WINDOWS
		try
		{
			var core = await WebViewBootstrapper.WaitForCoreWebView2Async(WebAppView, TimeSpan.FromSeconds(5));
			if (core is null) return;
			var item = completed.Item;
			var result = completed.Result;
			var historyItem = new
			{
				shortcode = item.Shortcode,
				contentIndex = item.SlideIndex,
				photoIndex = (int?)null,
				videoIndex = (int?)null,
				contentCount = item.ContentCount,
				filename = result.Filename,
				browserQueue = true,
			};
			var file = new
			{
				ok = result.Ok,
				skipped = result.Skipped,
				downloadedAtUtc = result.DownloadedAtUtc,
				filename = result.Filename,
			};
			string script;
			if (item.IsVideo)
			{
				var videoRecord = new
				{
					shortcode = item.Shortcode,
					contentIndex = item.SlideIndex,
					videoIndex = (int?)null,
					contentCount = item.ContentCount,
					downloadedAtUtc = result.DownloadedAtUtc,
					filename = result.Filename,
					browserQueue = true,
				};
				script = $"window.__recordVideoDownloadHistory?.({JsonSerializer.Serialize(videoRecord, QueueJsonOptions)})";
			}
			else
			{
				script = $"window.__recordPhotoDownloadHistory?.({JsonSerializer.Serialize(historyItem, QueueJsonOptions)},{JsonSerializer.Serialize(file, QueueJsonOptions)})";
			}
			await WebViewBootstrapper.ExecOnUiAsync(core, script);
		}
		catch
		{
			// Saving a history mark is best-effort and never changes the download result.
		}
#endif
	}

	static string? TryGetPreferenceString(JsonElement root, string name) =>
		root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
			? value.GetString()
			: null;

	/// <summary>Background refresh wrapper: an Instagram stop or a closing page must never throw out of a fire-and-forget task.</summary>
	async Task<bool> RefreshInstagramAccountSafeAsync()
	{
		try
		{
			return await RefreshInstagramAccountAsync();
		}
		catch
		{
			return false;
		}
	}

	async Task<bool> RefreshInstagramAccountAsync()
	{
#if WINDOWS
		if (_instagramBrowserView is null)
		{
			EnsureInstagramBrowserView();
			if (_currentInstagramUrl is null)
			{
				NavigateInstagramBrowser(new Uri(InstagramHomeUrl));
			}
		}

		if (_instagramBrowserView is null)
		{
			return false;
		}

		var snapshot = await WebViewBootstrapper.ProbeAccountAsync(_instagramBrowserView);
		if (snapshot is null)
		{
			return false;
		}

		var loggedIn = snapshot.LoggedIn;
		var username = snapshot.Username;
		var fullName = snapshot.FullName;
		var profilePicUrl = snapshot.ProfilePicUrl;
		var cookiesSynced = true;
		if (loggedIn)
		{
			cookiesSynced = await SyncInstagramCookiesAsync();
			if (!cookiesSynced)
			{
				// Never let the resolver keep using a previous account's cookies after a
				// transition if the current WebView profile could not be copied.
				_instagramHttp.ClearInstagramCookies();
			}

			// The account identity comes only from the Instagram page itself (DOM or the
			// page's own same-origin request). The app never calls Instagram's private
			// account API with the copied session cookies: that mixes one browser session
			// with a second client and is a known unusual-activity signal.

			if (fullName.Length == 0)
			{
				fullName = username;
			}

			if (username.Length == 0)
			{
				username = _knownAccountUsername;
			}

			if (fullName.Length == 0)
			{
				fullName = _knownAccountFullName;
			}

			if (profilePicUrl.Length == 0)
			{
				profilePicUrl = _knownAccountPic;
			}

			if (username.Length > 0)
			{
				_knownAccountUsername = username;
				_knownAccountFullName = fullName;
				_knownAccountPic = profilePicUrl;
			}
		}
		else
		{
			_instagramHttp.ClearInstagramCookies();
			_knownAccountUsername = string.Empty;
			_knownAccountFullName = string.Empty;
			_knownAccountPic = string.Empty;
		}

		if (loggedIn && username.Length > 0)
		{
			SaveKnownAccount(username, fullName, profilePicUrl);
		}
		else if (!loggedIn)
		{
			ClearKnownAccount();
		}

		var previousAccount = _browserWindow.GetState();
		var identityChanged = previousAccount.LoggedIn != loggedIn ||
			(loggedIn && !string.Equals(previousAccount.Username, username, StringComparison.OrdinalIgnoreCase));
		if (previousAccount.LoggedIn &&
			(!loggedIn || !string.Equals(previousAccount.Username, username, StringComparison.OrdinalIgnoreCase)))
		{
			_browserMediaQueue.ResetForLogout();
		}
		if (identityChanged)
		{
			_instagramResolver.ClearCache();
		}

		_browserWindow.SetAccount(loggedIn, username, fullName, profilePicUrl);
		return !loggedIn || cookiesSynced;
#else
		await Task.CompletedTask;
		return false;
#endif
	}

	void RestoreKnownAccount()
	{
		try
		{
			var username = Preferences.Default.Get(AccountUsernameKey, string.Empty);
			if (username.Length == 0)
			{
				return;
			}

			_knownAccountUsername = username;
			_knownAccountFullName = Preferences.Default.Get(AccountFullNameKey, string.Empty);
			_knownAccountPic = Preferences.Default.Get(AccountPicKey, string.Empty);
			_browserWindow.SetAccount(
				true,
				username,
				_knownAccountFullName.Length > 0 ? _knownAccountFullName : username,
				_knownAccountPic);
		}
		catch
		{
			// best-effort cache of the last confirmed identity
		}
	}

	void SaveKnownAccount(string username, string fullName, string profilePicUrl)
	{
		try
		{
			Preferences.Default.Set(AccountUsernameKey, username);
			Preferences.Default.Set(AccountFullNameKey, fullName);
			Preferences.Default.Set(AccountPicKey, profilePicUrl);
		}
		catch
		{
			// best-effort cache of the last confirmed identity
		}
	}

	void ClearKnownAccount()
	{
		try
		{
			Preferences.Default.Remove(AccountUsernameKey);
			Preferences.Default.Remove(AccountFullNameKey);
			Preferences.Default.Remove(AccountPicKey);
		}
		catch
		{
			// best-effort cache of the last confirmed identity
		}
	}

	async Task<bool> LogoutInstagramAsync()
	{
#if WINDOWS
		// The WebView2 profile persists across runs, so an old Instagram session may exist
		// before any browser page was opened in this one. Create the view if needed, then
		// clear the cookies before acknowledging logout to the web layer.
		EnsureInstagramBrowserView();
		if (_instagramBrowserView is null)
		{
			return false;
		}

		_browserMediaQueue.ResetForLogout();
		await WebViewBootstrapper.ClearInstagramSessionAsync(_instagramBrowserView);
		_knownAccountUsername = string.Empty;
		_knownAccountFullName = string.Empty;
		_knownAccountPic = string.Empty;
		ClearKnownAccount();
		_instagramHttp.ClearInstagramCookies();
		_instagramResolver.ClearCache();
		_browserWindow.SetAccount(false, string.Empty, string.Empty, string.Empty);
		UpdateBrowserState();
		return true;
#else
		await Task.CompletedTask;
		return false;
#endif
	}

	async Task<bool> SyncInstagramCookiesAsync()
	{
#if WINDOWS
		// The WebView2 profile is the login surface; the resolver reads the same session
		// through InstagramHttp so restricted posts resolve as the signed-in account.
		EnsureInstagramBrowserView();
		if (_instagramBrowserView is null)
		{
			return false;
		}

		var cookies = await WebViewBootstrapper.CopyInstagramCookiesAsync(_instagramBrowserView);
		if (cookies is null)
		{
			return false;
		}

		_instagramHttp.ApplySessionCookies(cookies);
		return true;
#else
		await Task.CompletedTask;
		return false;
#endif
	}

	static async Task OpenExternalUriAsync(Uri uri)
	{
		try
		{
			await Launcher.Default.OpenAsync(uri);
		}
		catch
		{
			// Do not surface shell-launch errors over the Instagram page.
		}
	}

	void CloseInstagramBrowser()
	{
		InstagramBrowserOverlay.IsVisible = false;
		UpdateBrowserState();
		WebAppView.Focus();
	}

	protected override bool OnBackButtonPressed()
	{
		if (InstagramBrowserOverlay.IsVisible)
		{
			CloseInstagramBrowser();
			return true;
		}

		return base.OnBackButtonPressed();
	}
}
