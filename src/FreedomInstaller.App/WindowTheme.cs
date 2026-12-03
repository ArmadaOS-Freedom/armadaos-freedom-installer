using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace FreedomInstaller.App;

internal static class WindowTheme
{
    /// <summary>DWMWA_USE_IMMERSIVE_DARK_MODE：让原生标题栏跟随主题；调用失败不影响任何功能。</summary>
    private const int DwmUseImmersiveDarkMode = 20;

    /// <summary>
    /// 载入一份主题字典。正常情况下读取打包进程序集的 Themes/*.xaml；
    /// 如果资源没能编进程序集，则退回内置调色板，保证界面不会因为主题问题启动失败。
    /// </summary>
    internal static ResourceDictionary LoadPalette(bool dark)
    {
        var relative = dark ? "/FreedomInstaller.App;component/Themes/Dark.xaml" : "/FreedomInstaller.App;component/Themes/Light.xaml";
        try
        {
            return new ResourceDictionary { Source = new Uri(relative, UriKind.Relative) };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return BuildFallbackPalette(dark);
        }
    }

    /// <summary>内置调色板，键名与色值同 Themes/*.xaml 保持一致。</summary>
    private static ResourceDictionary BuildFallbackPalette(bool dark)
    {
        var pairs = dark
            ? new[]
            {
                ("CanvasBrush", "#17191D"),
                ("SurfaceBrush", "#22252A"),
                ("SurfaceAltBrush", "#1B1E22"),
                ("InkBrush", "#F3F4F6"),
                ("MutedBrush", "#A1A6B0"),
                ("AccentBrush", "#B8E46B"),
                ("AccentHoverBrush", "#C9ED8A"),
                ("AccentInkBrush", "#10130A"),
                ("AccentSoftBrush", "#2A3320"),
                ("LinuxSegmentBrush", "#8FB6D2"),
                ("StrokeBrush", "#363A42"),
                ("WarnBrush", "#E3B341"),
                ("DangerBrush", "#F07178"),
                ("HoverBrush", "#2B2F35"),
                ("SelectedBrush", "#2E3525"),
                ("FocusBrush", "#B8E46B"),
                ("ScrollThumbBrush", "#4A4F58"),
            }
            : new[]
            {
                ("CanvasBrush", "#F5F6FA"),
                ("SurfaceBrush", "#FFFFFF"),
                ("SurfaceAltBrush", "#EFF1F6"),
                ("InkBrush", "#111827"),
                ("MutedBrush", "#6B7280"),
                ("AccentBrush", "#6366F1"),
                ("AccentHoverBrush", "#4F46E5"),
                ("AccentInkBrush", "#FFFFFF"),
                ("AccentSoftBrush", "#ECEEFE"),
                ("LinuxSegmentBrush", "#8FB6D2"),
                ("StrokeBrush", "#E4E7EF"),
                ("WarnBrush", "#B45309"),
                ("DangerBrush", "#B91C1C"),
                ("HoverBrush", "#EEF0F6"),
                ("SelectedBrush", "#E5E8FB"),
                ("FocusBrush", "#6366F1"),
                ("ScrollThumbBrush", "#C7CCD8"),
            };

        var dictionary = new ResourceDictionary();
        foreach (var (key, value) in pairs)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
            brush.Freeze();
            dictionary[key] = brush;
        }

        return dictionary;
    }

    /// <summary>原生标题栏跟随主题；DWM 属性不可用时静默跳过，不打扰用户。</summary>
    internal static void ApplyNativeTitleBar(Window window, bool dark)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            var value = dark ? 1 : 0;
            _ = DwmSetWindowAttribute(handle, DwmUseImmersiveDarkMode, ref value, sizeof(int));
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // 旧系统上没有该入口：标题栏保持系统默认外观。
        }
    }

    [DllImport("dwmapi.dll", SetLastError = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
