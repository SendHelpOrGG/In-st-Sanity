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

	[DllImport("user32.dll")]
	static extern uint GetDpiForWindow(IntPtr hwnd);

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
