#if WINDOWS
using System.Runtime.InteropServices;
using Microsoft.Maui.Devices;
using Microsoft.Maui.Storage;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace InStSanity.Platforms.Windows;

/// <summary>
/// Exact window size presets and the borderless, non-resizable presenter used by the
/// desktop app. Windowed presets have no native title bar, cannot be dragged, and are
/// centered in the primary display's work area at the saved size.
/// </summary>
public static class AppWindowSizing
{
	public const string PreferenceKey = "app_window_size";
	public const string RoundCornersPreferenceKey = "app_window_round_corners_v3";
	public const string CornerRadiusPreferenceKey = "app_window_corner_radius_v3";
	public const int MinCornerRadiusDip = 4;
	public const int MaxCornerRadiusDip = 40;
	public const int DefaultCornerRadiusDip = 30;
	public const bool DefaultRoundCorners = false;
	public const string LastWindowedPreferenceKey = "app_window_last_windowed";
	public const string DefaultPreset = "w1440";
	public const string FullScreenPreset = "fullscreen";
	public const double BaseWidthDip = 1440;
	public const double BaseHeightDip = 900;
	const double ScreenMarginDip = 16;

	public sealed record Preset(string Id, string Label, double WidthDip, double HeightDip)
	{
		public bool IsFullScreen => WidthDip <= 0 || HeightDip <= 0;
	}

	public static readonly Preset[] Presets =
	{
		new("w1280", "1280 × 800", 1280, 800),
		new("w1440", "1440 × 900", 1440, 900),
		new("w1600", "1600 × 1000", 1600, 1000),
		new("w1920", "1920 × 1200", 1920, 1200),
		new("w2560", "2560 × 1600", 2560, 1600),
		new(FullScreenPreset, "Full screen", 0, 0),
	};

	const int GWL_EXSTYLE = -20;
	const long WS_EX_TOOLWINDOW = 0x00000080L;
	const long WS_EX_APPWINDOW = 0x00040000L;
	const uint SWP_NOSIZE = 0x0001;
	const uint SWP_NOMOVE = 0x0002;
	const uint SWP_NOZORDER = 0x0004;
	const uint SWP_NOACTIVATE = 0x0010;
	const uint SWP_FRAMECHANGED = 0x0020;
	const uint SWP_SHOWWINDOW = 0x0040;
	const int SW_SHOWNORMAL = 1;
	const int SW_MINIMIZE = 6;

	const int VK_LBUTTON = 0x01;
	const int GWL_STYLE = -16;
	const long WS_BORDER = 0x00800000L;
	const long WS_DLGFRAME = 0x00400000L;
	const long WS_CAPTION = 0x00C00000L;
	const long WS_THICKFRAME = 0x00040000L;
	const long WS_MAXIMIZEBOX = 0x00010000L;
	const long FrameStyleMask = WS_BORDER | WS_DLGFRAME | WS_CAPTION | WS_THICKFRAME | WS_MAXIMIZEBOX;
	const uint WM_STYLECHANGING = 0x007C;
	const uint WM_NCDESTROY = 0x0082;
	const int DWMWA_NCRENDERING_POLICY = 2;
	// DWMNCRP_USEWINDOWSTYLE=0, DWMNCRP_ENABLED=1, DWMNCRP_DISABLED=2.
	const int DWMNCRP_DISABLED = 2;
	const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
	const int DWMWA_BORDER_COLOR = 34;
	const int DWMWCP_DONOTROUND = 1;
	const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);

	[DllImport("user32.dll")]
	static extern uint GetDpiForWindow(IntPtr hwnd);

	[DllImport("dwmapi.dll")]
	static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

	[DllImport("gdi32.dll")]
	static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);

	[StructLayout(LayoutKind.Sequential)]
	struct STYLESTRUCT
	{
		public long styleOld;
		public long styleNew;
	}

	[UnmanagedFunctionPointer(CallingConvention.Winapi)]
	delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData);

	[DllImport("comctl32.dll")]
	static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, IntPtr dwRefData);

	[DllImport("comctl32.dll")]
	static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);

	[DllImport("comctl32.dll")]
	static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

	static readonly UIntPtr FrameSubclassId = new(0x4953);
	static readonly SubclassProc FrameSubclassProc = OnFrameSubclassMessage;
	static readonly object FrameSubclassGate = new();
	static readonly HashSet<IntPtr> FrameSubclassWindows = new();

	[DllImport("gdi32.dll")]
	static extern bool DeleteObject(IntPtr handle);

	[DllImport("user32.dll")]
	static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);

	[DllImport("user32.dll")]
	static extern bool GetCursorPos(out POINT point);

	[DllImport("user32.dll")]
	static extern short GetAsyncKeyState(int virtualKey);

	[StructLayout(LayoutKind.Sequential)]
	struct POINT
	{
		public int X;
		public int Y;
	}

	[DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
	static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

	[DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
	static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr newValue);

	[DllImport("user32.dll")]
	static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

	[DllImport("user32.dll")]
	static extern bool ShowWindow(IntPtr hwnd, int command);

	[DllImport("user32.dll")]
	static extern bool IsWindowVisible(IntPtr hwnd);

	public static Preset? FindPreset(string? id)
	{
		var trimmed = id?.Trim();
		if (string.IsNullOrEmpty(trimmed))
			return null;
		return Presets.FirstOrDefault(preset => string.Equals(preset.Id, trimmed, StringComparison.OrdinalIgnoreCase));
	}

	public static string NormalizePreset(string? id)
	{
		var preset = FindPreset(id);
		if (preset is not null)
			return preset.Id;

		// Older versions saved scale names instead of exact sizes.
		return id?.Trim().ToLowerInvariant() switch
		{
			"small" => "w1280",
			"medium" => "w1440",
			"large" => "w1600",
			"xlarge" => "w1920",
			_ => DefaultPreset,
		};
	}

	public static string GetSavedPreset()
	{
		try
		{
			return NormalizePreset(Preferences.Default.Get(PreferenceKey, DefaultPreset));
		}
		catch
		{
			return DefaultPreset;
		}
	}

	/// <summary>The last windowed preset, used when Full screen is closed again.</summary>
	public static string GetLastWindowedPreset()
	{
		try
		{
			var saved = NormalizePreset(Preferences.Default.Get(LastWindowedPreferenceKey, DefaultPreset));
			return string.Equals(saved, FullScreenPreset, StringComparison.OrdinalIgnoreCase) ? DefaultPreset : saved;
		}
		catch
		{
			return DefaultPreset;
		}
	}

	public static void SavePreset(string? id)
	{
		try
		{
			var normalized = NormalizePreset(id);
			Preferences.Default.Set(PreferenceKey, normalized);
			if (!string.Equals(normalized, FullScreenPreset, StringComparison.OrdinalIgnoreCase))
				Preferences.Default.Set(LastWindowedPreferenceKey, normalized);
		}
		catch
		{
			// best-effort; the current window still changes even if saving fails.
		}
	}

	public static int ClampCornerRadius(int radius) =>
		Math.Clamp(radius, MinCornerRadiusDip, MaxCornerRadiusDip);

	public static bool GetRoundCorners()
	{
		try
		{
			return Preferences.Default.Get(RoundCornersPreferenceKey, DefaultRoundCorners);
		}
		catch
		{
			return DefaultRoundCorners;
		}
	}

	public static int GetCornerRadius()
	{
		try
		{
			return ClampCornerRadius(Preferences.Default.Get(CornerRadiusPreferenceKey, DefaultCornerRadiusDip));
		}
		catch
		{
			return DefaultCornerRadiusDip;
		}
	}

	public static void SaveCornerStyle(bool enabled, int radius)
	{
		try
		{
			Preferences.Default.Set(RoundCornersPreferenceKey, enabled);
			Preferences.Default.Set(CornerRadiusPreferenceKey, ClampCornerRadius(radius));
		}
		catch
		{
			// best-effort; the window still changes even if saving fails.
		}
	}

	/// <summary>Approximate startup size in DIPs, before the native window hook clamps it to the work area.</summary>
	public static (double Width, double Height) GetStartupDipSize(string? id)
	{
		var preset = FindPreset(NormalizePreset(id)) ?? Presets[1];
		var width = preset.IsFullScreen ? BaseWidthDip : preset.WidthDip;
		var height = preset.IsFullScreen ? BaseHeightDip : preset.HeightDip;
		try
		{
			var display = DeviceDisplay.Current.MainDisplayInfo;
			if (display.Density > 0 && display.Width > 0 && display.Height > 0)
			{
				var maxWidth = Math.Max(640, display.Width / display.Density - 32);
				var maxHeight = Math.Max(400, display.Height / display.Density - 80);
				var fit = Math.Min(1.0, Math.Min(maxWidth / width, maxHeight / height));
				if (fit < 1.0)
				{
					width *= fit;
					height *= fit;
				}
			}
		}
		catch
		{
			// Fall back to the unclamped preset size.
		}

		return (Math.Round(width), Math.Round(height));
	}

	/// <summary>Returns the main app window. Call this on the UI thread.</summary>
	public static AppWindow? GetMainAppWindow()
	{
		try
		{
			var mauiWindow = Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault();
			if (mauiWindow?.Handler?.PlatformView is Microsoft.UI.Xaml.Window platformWindow)
			{
				var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(platformWindow);
				var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
				return AppWindow.GetFromWindowId(windowId);
			}
		}
		catch
		{
			// best-effort
		}

		return null;
	}

	/// <summary>Applies the fixed borderless, non-resizable presenter and centers the window at the preset size.</summary>
	public static bool ApplyFixedWindow(AppWindow appWindow, string? id)
	{
		try
		{
			var preset = FindPreset(NormalizePreset(id)) ?? Presets[1];
			if (preset.IsFullScreen)
				preset = FindPreset(GetLastWindowedPreset()) ?? Presets[1];

			// Leave full screen through the same native move the top bar drag uses. WinUI
			// then restores the windowed window itself, which keeps the frame clean on
			// Windows 10. The presenter fallback below runs only when that restore fails.
			if (appWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
				LeaveFullScreenByMove(appWindow);

			// Change the already attached OverlappedPresenter in place. Calling SetPresenter with
			// a new presenter again (for example inside the first Activated event) makes WinUI
			// leave the window white while the WebView2 page keeps running in the background.
			// SetPresenter is only needed when another presenter (full screen) is still active.
			OverlappedPresenter presenter;
			if (appWindow.Presenter is OverlappedPresenter active)
			{
				presenter = active;
			}
			else
			{
				presenter = OverlappedPresenter.Create();
				appWindow.SetPresenter(presenter);
			}

			presenter.IsResizable = false;
			presenter.IsMaximizable = false;
			presenter.IsMinimizable = true;
			if (presenter.HasBorder || presenter.HasTitleBar)
			{
				try
				{
					presenter.SetBorderAndTitleBar(false, false);
				}
				catch
				{
					try
					{
						presenter.SetBorderAndTitleBar(true, false);
					}
					catch
					{
						// Keep the presenter fixed; only the title bar fallback failed.
					}
				}
			}

			var scale = GetScale(appWindow);
			var size = ComputePixelSize(appWindow, preset, scale);
			var workArea = GetPrimaryWorkArea(appWindow);
			var x = workArea.X + Math.Max(0, (workArea.Width - size.Width) / 2);
			var y = workArea.Y + Math.Max(0, (workArea.Height - size.Height) / 2);
			appWindow.MoveAndResize(new RectInt32(x, y, size.Width, size.Height));
			ApplyCornerStyle(appWindow, GetRoundCorners(), GetCornerRadius());
			return true;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>Applies a window size preset, including Full screen, and reports whether it took effect.</summary>
	public static bool ApplyPreset(AppWindow appWindow, string? id)
	{
		var preset = FindPreset(NormalizePreset(id)) ?? Presets[1];
		if (preset.IsFullScreen)
		{
			try
			{
				if (appWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen)
				{
					// Remove the rounded clip before the presenter changes. A clip left
					// from windowed mode keeps the full screen window cut to the old size.
					ClearCornerRegion(appWindow);
					appWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
				}
				ApplyCornerStyle(appWindow, GetRoundCorners(), GetCornerRadius());
				return appWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
			}
			catch
			{
				return false;
			}
		}

		return ApplyFixedWindow(appWindow, preset.Id);
	}

	static bool _fullScreenMoveNudge;

	/// <summary>
	/// Moves the full screen window one pixel with SetWindowPos, the same native call one
	/// tick of the top bar drag makes. WinUI answers that move by leaving full screen and
	/// restoring its own windowed window. That restore keeps the frame clean on Windows 10,
	/// while SetPresenter on a new presenter can leave the thin top line. Returns true when
	/// the window is no longer full screen.
	/// </summary>
	public static bool LeaveFullScreenByMove(AppWindow appWindow)
	{
		try
		{
			if (appWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen)
				return true;

			var hwnd = Win32Interop.GetWindowFromWindowId(appWindow.Id);
			if (hwnd == IntPtr.Zero)
				return false;

			var position = appWindow.Position;
			_fullScreenMoveNudge = !_fullScreenMoveNudge;
			var x = position.X + (_fullScreenMoveNudge ? 1 : -1);
			SetWindowPos(hwnd, IntPtr.Zero, x, position.Y, 0, 0,
				SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
			return appWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>
	/// Leaves full screen with the native move the top bar drag uses. The drag timer
	/// repeats the move every 15 ms, so this repeats it when WinUI restores the windowed
	/// window on a later message. If WinUI still keeps full screen after that,
	/// ApplyFixedWindow uses its presenter fallback.
	/// </summary>
	public static Task<bool> ExitFullScreenAsync(AppWindow appWindow, string? windowedId)
	{
		var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		var target = string.IsNullOrEmpty(windowedId) ? GetLastWindowedPreset() : windowedId;
		try
		{
			if (LeaveFullScreenByMove(appWindow))
			{
				completion.SetResult(ApplyFixedWindow(appWindow, target));
				return completion.Task;
			}

			var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
			if (queue is null)
			{
				completion.SetResult(ApplyFixedWindow(appWindow, target));
				return completion.Task;
			}

			var attempts = 0;
			var timer = queue.CreateTimer();
			timer.Interval = TimeSpan.FromMilliseconds(15);
			timer.IsRepeating = true;
			timer.Tick += (_, _) =>
			{
				attempts++;
				if (!LeaveFullScreenByMove(appWindow) && attempts < 20)
					return;
				timer.Stop();
				completion.TrySetResult(ApplyFixedWindow(appWindow, target));
			};
			timer.Start();
		}
		catch
		{
			completion.TrySetResult(false);
		}
		return completion.Task;
	}

	/// <summary>
	/// Forces one real resize pass on the window. WinUI 3 can leave the client area white after
	/// the borderless presenter is applied during startup; a resize makes WebView2 lay out and
	/// paint its page again. Call this once after the window is shown.
	/// </summary>
	public static void NudgeRepaint(AppWindow appWindow)
	{
		try
		{
			// A full screen presenter has no borderless client area to repaint.
			if (appWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
				return;

			var size = appWindow.Size;
			if (size.Width <= 2 || size.Height <= 2)
				return;

			var position = appWindow.Position;
			appWindow.MoveAndResize(new RectInt32(position.X, position.Y, size.Width - 1, size.Height));
			appWindow.MoveAndResize(new RectInt32(position.X, position.Y, size.Width, size.Height));
		}
		catch
		{
			// best-effort repaint nudge
		}
	}

	/// <summary>
	/// Keeps the main window in the taskbar and Alt+Tab. WinUI 3 can drop the window from the
	/// taskbar when the borderless presenter is applied during startup. This clears the
	/// tool-window style, marks the window as an app window and shows it if it stayed hidden.
	/// </summary>
	public static bool EnsureTaskbarWindow(AppWindow appWindow)
	{
		try
		{
			var hwnd = Win32Interop.GetWindowFromWindowId(appWindow.Id);
			if (hwnd == IntPtr.Zero)
				return false;

			var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
			var wantedExStyle = (exStyle & ~WS_EX_TOOLWINDOW) | WS_EX_APPWINDOW;
			if (wantedExStyle != exStyle)
				SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(wantedExStyle));

			SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
				SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED | SWP_SHOWWINDOW);
			if (!IsWindowVisible(hwnd))
				ShowWindow(hwnd, SW_SHOWNORMAL);

			return IsWindowVisible(hwnd);
		}
		catch
		{
			return false;
		}
	}

	/// <summary>Minimizes the window, including while it is in full screen.</summary>
	public static bool MinimizeWindow(AppWindow appWindow)
	{
		try
		{
			if (appWindow.Presenter is OverlappedPresenter presenter)
			{
				presenter.Minimize();
				return true;
			}

			// A full-screen presenter is not an OverlappedPresenter, so Minimize() is not
			// available there. The native window command works in both modes.
			var hwnd = Win32Interop.GetWindowFromWindowId(appWindow.Id);
			if (hwnd == IntPtr.Zero)
			{
				return false;
			}

			return ShowWindow(hwnd, SW_MINIMIZE);
		}
		catch
		{
			return false;
		}
	}

	static Microsoft.UI.Dispatching.DispatcherQueueTimer? _dragTimer;
	static IntPtr _dragHwnd;
	static POINT _dragStartCursor;
	static RectInt32 _dragStartRect;

	/// <summary>
	/// Starts a pointer drag of the borderless window from the web top bar. The window
	/// follows the cursor only while the left mouse button stays down: the drag ends when
	/// the page reports the release or when Windows reports the button is up.
	/// </summary>
	public static bool BeginWindowDrag()
	{
		try
		{
			var appWindow = GetMainAppWindow();
			if (appWindow is null)
				return false;

			var hwnd = Win32Interop.GetWindowFromWindowId(appWindow.Id);
			if (hwnd == IntPtr.Zero || !GetCursorPos(out var cursor))
				return false;

			EndWindowDrag();
			_dragHwnd = hwnd;
			_dragStartCursor = cursor;
			var position = appWindow.Position;
			var size = appWindow.Size;
			_dragStartRect = new RectInt32(position.X, position.Y, size.Width, size.Height);

			var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
			if (queue is null)
			{
				EndWindowDrag();
				return false;
			}

			var timer = queue.CreateTimer();
			timer.Interval = TimeSpan.FromMilliseconds(15);
			timer.IsRepeating = true;
			timer.Tick += (_, _) => TickWindowDrag();
			_dragTimer = timer;
			timer.Start();
			return true;
		}
		catch
		{
			EndWindowDrag();
			return false;
		}
	}

	/// <summary>Stops the pointer drag; the window stays where it is.</summary>
	public static void EndWindowDrag()
	{
		try
		{
			_dragTimer?.Stop();
		}
		catch
		{
			// best-effort
		}

		_dragTimer = null;
		_dragHwnd = IntPtr.Zero;
	}

	static void TickWindowDrag()
	{
		try
		{
			// A released button must always end the drag, even if the page missed it.
			if (_dragHwnd == IntPtr.Zero || (GetAsyncKeyState(VK_LBUTTON) & 0x8000) == 0)
			{
				EndWindowDrag();
				return;
			}

			if (!GetCursorPos(out var cursor))
				return;

			var x = _dragStartRect.X + (cursor.X - _dragStartCursor.X);
			var y = _dragStartRect.Y + (cursor.Y - _dragStartCursor.Y);
			SetWindowPos(_dragHwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
		}
		catch
		{
			EndWindowDrag();
		}
	}

	/// <summary>
	/// Turns off the Windows 11 frame outline and system corner rounding, then clips the
	/// borderless window to a rounded rectangle with the saved radius. The radius is in
	/// DIPs, so the corners keep the same look at any display scale. Full screen windows
	/// have no region, and square corners use no region either.
	/// </summary>
	public static void ReapplyCornerStyle(AppWindow appWindow)
	{
		ApplyCornerStyle(appWindow, GetRoundCorners(), GetCornerRadius());
	}

	/// <summary>Removes any rounded window clip. Call this before switching to full screen.</summary>
	public static void ClearCornerRegion(AppWindow appWindow)
	{
		try
		{
			var hwnd = Win32Interop.GetWindowFromWindowId(appWindow.Id);
			if (hwnd != IntPtr.Zero)
				SetWindowRgn(hwnd, IntPtr.Zero, true);
		}
		catch
		{
			// best-effort
		}
	}

	public static void ApplyCornerStyle(AppWindow appWindow, bool roundCorners, int radiusDip)
	{
		try
		{
			var hwnd = Win32Interop.GetWindowFromWindowId(appWindow.Id);
			if (hwnd == IntPtr.Zero)
				return;

			RemoveWindows10WindowFrame(hwnd);
			if (!IsWindows11OrLater())
				ScheduleWindows10FrameCleanup(hwnd);

			var corner = DWMWCP_DONOTROUND;
			DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
			var border = DWMWA_COLOR_NONE;
			DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));

			var size = appWindow.Size;
			var clippedRadius = ClampCornerRadius(radiusDip);
			if (appWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen ||
				!roundCorners || clippedRadius <= 0 || size.Width <= 0 || size.Height <= 0)
			{
				SetWindowRgn(hwnd, IntPtr.Zero, true);
				return;
			}

			var scale = GetScale(appWindow);
			var diameter = (int)Math.Round(clippedRadius * scale * 2);
			var maxDiameter = Math.Min(size.Width, size.Height);
			if (diameter > maxDiameter)
				diameter = maxDiameter;
			if (diameter <= 0)
			{
				SetWindowRgn(hwnd, IntPtr.Zero, true);
				return;
			}

			var region = CreateRoundRectRgn(0, 0, size.Width + 1, size.Height + 1, diameter, diameter);
			if (region == IntPtr.Zero)
				return;
			// SetWindowRgn owns the region when it succeeds; delete it only on failure.
			if (SetWindowRgn(hwnd, region, true) == 0)
				DeleteObject(region);
		}
		catch
		{
			// Cosmetic only; the window stays borderless if the frame attributes are unavailable.
		}
	}

	/// <summary>
	/// Windows 10 has no border color attribute, so a borderless window can keep a thin
	/// light frame line. Remove the frame styles and turn off non-client frame drawing
	/// there. Windows 11 uses the newer attribute path above and keeps its frame
	/// handling, so this runs only on Windows 10 and older builds.
	/// </summary>
	static bool IsWindows11OrLater() => Environment.OSVersion.Version.Build >= 22000;

	/// <summary>
	/// Presenter changes (full screen and back) can make WinUI re-apply the frame
	/// styles after a single cleanup pass. Repeat the Windows 10 cleanup a few
	/// times shortly after a change so the outline stays removed.
	/// </summary>
	static void ScheduleWindows10FrameCleanup(IntPtr hwnd)
	{
		try
		{
			var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
			if (queue is null)
				return;

			foreach (var delay in new[] { 60, 200, 500 })
			{
				_ = Task.Run(async () =>
				{
					await Task.Delay(delay);
					queue.TryEnqueue(() => RemoveWindows10WindowFrame(hwnd));
				});
			}
		}
		catch
		{
			// best-effort
		}
	}

	static void RemoveWindows10WindowFrame(IntPtr hwnd)
	{
		try
		{
			if (IsWindows11OrLater())
				return;

			AttachWindows10FrameGuard(hwnd);

			var style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
			var wanted = style & ~FrameStyleMask;
			if (wanted != style)
			{
				SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(wanted));
				SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
					SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
			}

			var policy = DWMNCRP_DISABLED;
			DwmSetWindowAttribute(hwnd, DWMWA_NCRENDERING_POLICY, ref policy, sizeof(int));
		}
		catch
		{
			// Cosmetic only; the window stays usable if the legacy frame cannot be removed.
		}
	}

	/// <summary>
	/// WinUI re-applies WS_THICKFRAME when a presenter returns from full screen. That
	/// style alone, without a caption, makes Windows draw a thin light bar at the top
	/// of the window. Block the frame styles in WM_STYLECHANGING so they never return.
	/// </summary>
	static void AttachWindows10FrameGuard(IntPtr hwnd)
	{
		if (hwnd == IntPtr.Zero)
			return;

		lock (FrameSubclassGate)
		{
			if (FrameSubclassWindows.Contains(hwnd))
				return;
			if (SetWindowSubclass(hwnd, FrameSubclassProc, FrameSubclassId, IntPtr.Zero))
				FrameSubclassWindows.Add(hwnd);
		}
	}

	static IntPtr OnFrameSubclassMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, IntPtr refData)
	{
		if (msg == WM_STYLECHANGING && lParam != IntPtr.Zero && !IsWindows11OrLater())
		{
			var styles = Marshal.PtrToStructure<STYLESTRUCT>(lParam);
			var wanted = styles.styleNew & ~FrameStyleMask;
			if (wanted != styles.styleNew)
			{
				styles.styleNew = wanted;
				Marshal.StructureToPtr(styles, lParam, false);
			}
		}
		else if (msg == WM_NCDESTROY)
		{
			RemoveWindowSubclass(hwnd, FrameSubclassProc, FrameSubclassId);
			lock (FrameSubclassGate)
			{
				FrameSubclassWindows.Remove(hwnd);
			}
		}

		return DefSubclassProc(hwnd, msg, wParam, lParam);
	}

	/// <summary>Window state summary for the diagnostics log.</summary>
	public static string DescribeWindow(AppWindow appWindow)
	{
		try
		{
			var hwnd = Win32Interop.GetWindowFromWindowId(appWindow.Id);
			var exStyle = hwnd == IntPtr.Zero ? 0 : GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
			var visible = hwnd != IntPtr.Zero && IsWindowVisible(hwnd);
			var presenter = appWindow.Presenter;
			var chrome = presenter is OverlappedPresenter overlapped
				? $"border={overlapped.HasBorder}; titlebar={overlapped.HasTitleBar}"
				: "border=n/a; titlebar=n/a";
			var position = appWindow.Position;
			return $"visible={visible}; exStyle=0x{exStyle:X}; {chrome}; position={position.X},{position.Y}";
		}
		catch
		{
			return "window-state=unavailable";
		}
	}

	/// <summary>Current on-screen size of a preset, converted back to DIPs for the settings readout.</summary>
	public static (double Width, double Height) GetEffectiveDipSize(AppWindow appWindow, string? id)
	{
		var preset = FindPreset(NormalizePreset(id)) ?? Presets[1];
		var scale = GetScale(appWindow);
		if (scale <= 0)
			scale = 1;
		if (preset.IsFullScreen)
		{
			var workArea = GetPrimaryWorkArea(appWindow);
			return (Math.Round(workArea.Width / scale), Math.Round(workArea.Height / scale));
		}
		var size = ComputePixelSize(appWindow, preset, scale);
		return (Math.Round(size.Width / scale), Math.Round(size.Height / scale));
	}

	static (int Width, int Height) ComputePixelSize(AppWindow appWindow, Preset preset, double dpiScale)
	{
		if (preset.IsFullScreen)
			preset = Presets[1];
		var workArea = GetPrimaryWorkArea(appWindow);
		var margin = (int)Math.Round(ScreenMarginDip * dpiScale);
		var maxWidth = Math.Max(480, workArea.Width - margin * 2);
		var maxHeight = Math.Max(300, workArea.Height - margin * 2);
		var widthDip = preset.WidthDip > 0 ? preset.WidthDip : BaseWidthDip;
		var heightDip = preset.HeightDip > 0 ? preset.HeightDip : BaseHeightDip;
		var ratio = widthDip / heightDip;

		var width = widthDip * dpiScale;
		var height = heightDip * dpiScale;
		if (width > maxWidth || height > maxHeight)
		{
			var fit = Math.Min(maxWidth / width, maxHeight / height);
			width *= fit;
			height *= fit;
		}

		// Re-derive the other side from 16:10 so rounding never changes the aspect ratio.
		var pixelWidth = (int)Math.Round(width);
		var pixelHeight = (int)Math.Round(pixelWidth / ratio);
		if (pixelHeight > maxHeight)
		{
			pixelHeight = maxHeight;
			pixelWidth = (int)Math.Round(pixelHeight * ratio);
		}
		if (pixelWidth > maxWidth)
		{
			pixelWidth = maxWidth;
			pixelHeight = (int)Math.Round(pixelWidth / ratio);
		}

		return (Math.Max(480, pixelWidth), Math.Max(300, pixelHeight));
	}

	static RectInt32 GetPrimaryWorkArea(AppWindow appWindow)
	{
		try
		{
			var displayArea = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary);
			if (displayArea is not null)
				return displayArea.WorkArea;
		}
		catch
		{
			// Fall back to a standard 1080p work area below.
		}

		return new RectInt32(0, 0, 1920, 1040);
	}

	static double GetScale(AppWindow appWindow)
	{
		try
		{
			var hwnd = Win32Interop.GetWindowFromWindowId(appWindow.Id);
			if (hwnd != IntPtr.Zero)
			{
				var dpi = GetDpiForWindow(hwnd);
				if (dpi >= 48)
					return dpi / 96.0;
			}
		}
		catch
		{
			// Fall back to 100% scaling.
		}

		return 1.0;
	}
}
#endif
