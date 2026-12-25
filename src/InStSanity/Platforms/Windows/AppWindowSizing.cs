#if WINDOWS
using System.Runtime.InteropServices;
using Microsoft.Maui.Devices;
using Microsoft.Maui.Storage;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace InStSanity.Platforms.Windows;

/// <summary>
/// Fixed-size window presets and the borderless, non-resizable presenter used by the
/// desktop app. The window has no native title bar, cannot be dragged, and is always
/// centered in the primary display's work area at the saved 16:10 size.
/// </summary>
public static class AppWindowSizing
{
	public const string PreferenceKey = "app_window_size";
	public const string DefaultPreset = "medium";
	public const double BaseWidthDip = 1440;
	public const double BaseHeightDip = 900;
	const double ScreenMarginDip = 16;

	public sealed record Preset(string Id, string Label, double Scale);

	public static readonly Preset[] Presets =
	{
		new("small", "Small", 0.8),
		new("medium", "Medium", 1.0),
		new("large", "Large", 1.2),
		new("xlarge", "Extra large", 1.4),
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

	const int VK_LBUTTON = 0x01;

	[DllImport("user32.dll")]
	static extern uint GetDpiForWindow(IntPtr hwnd);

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

	public static string NormalizePreset(string? id) => FindPreset(id)?.Id ?? DefaultPreset;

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

	public static void SavePreset(string? id)
	{
		try
		{
			Preferences.Default.Set(PreferenceKey, NormalizePreset(id));
		}
		catch
		{
			// best-effort; the current window still changes even if saving fails.
		}
	}

	/// <summary>Approximate startup size in DIPs, before the native window hook clamps it to the work area.</summary>
	public static (double Width, double Height) GetStartupDipSize(string? id)
	{
		var preset = FindPreset(NormalizePreset(id)) ?? Presets[1];
		var width = BaseWidthDip * preset.Scale;
		var height = BaseHeightDip * preset.Scale;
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
			var size = ComputePixelSize(appWindow, preset.Scale, scale);
			var workArea = GetPrimaryWorkArea(appWindow);
			var x = workArea.X + Math.Max(0, (workArea.Width - size.Width) / 2);
			var y = workArea.Y + Math.Max(0, (workArea.Height - size.Height) / 2);
			appWindow.MoveAndResize(new RectInt32(x, y, size.Width, size.Height));
			return true;
		}
		catch
		{
			return false;
		}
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
		var size = ComputePixelSize(appWindow, preset.Scale, scale);
		if (scale <= 0)
			scale = 1;
		return (Math.Round(size.Width / scale), Math.Round(size.Height / scale));
	}

	static (int Width, int Height) ComputePixelSize(AppWindow appWindow, double presetScale, double dpiScale)
	{
		var workArea = GetPrimaryWorkArea(appWindow);
		var margin = (int)Math.Round(ScreenMarginDip * dpiScale);
		var maxWidth = Math.Max(480, workArea.Width - margin * 2);
		var maxHeight = Math.Max(300, workArea.Height - margin * 2);
		var ratio = BaseWidthDip / BaseHeightDip;

		var width = BaseWidthDip * presetScale * dpiScale;
		var height = BaseHeightDip * presetScale * dpiScale;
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
