namespace PackIt.Menu;

/// <summary>PackIt's icon as a bitmap with transparency, which is what menus need. Each size is drawn once and then kept.</summary>
internal static unsafe class MenuIcon
{
    private static readonly Dictionary<int, nint> Bitmaps = [];

    /// <summary>The bitmap, or 0 if it could not be drawn; the menu then has no picture.</summary>
    public static nint ForCurrentScreen()
    {
        // The menu opens in the window that is being used.
        var dpi = Native.GetDpiForWindow(Native.GetForegroundWindow());
        var size = Native.GetSystemMetricsForDpi(Native.SmallIconWidth, dpi == 0 ? Native.GetDpiForSystem() : dpi);
        lock (Bitmaps)
        {
            if (!Bitmaps.TryGetValue(size, out var bitmap)) Bitmaps[size] = bitmap = Draw(size);
            return bitmap;
        }
    }

    private static nint Draw(int size)
    {
        var icon = Native.LoadImage(Exports.ThisDll, Native.AppIcon, 1, size, size, 0);
        if (icon == 0) return 0;
        var header = new Native.BitmapHeader { Size = (uint)sizeof(Native.BitmapHeader), Width = size, Height = size, Planes = 1, BitsPerPixel = 32 };
        var bitmap = Native.CreateDIBSection(0, &header, 0, out _, 0, 0);
        var canvas = Native.CreateCompatibleDC(0);
        var previous = Native.SelectObject(canvas, bitmap);
        Native.DrawIconEx(canvas, 0, 0, icon, size, size, 0, 0, 3);
        Native.SelectObject(canvas, previous);
        Native.DeleteDC(canvas);
        Native.DestroyIcon(icon);
        return bitmap;
    }
}
