using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace PackIt;

/// <summary>Windows' own icons and type names by file extension, cached in an image list.</summary>
internal sealed class ShellIcons
{
    private const uint UseFileAttributes = 0x10, Icon = 0x100, SmallIcon = 0x1, TypeName = 0x400;
    private readonly Dictionary<string, string> _typeNames = new(StringComparer.OrdinalIgnoreCase);

    public ImageList Images { get; } = new() { ColorDepth = ColorDepth.Depth32Bit, ImageSize = SystemInformation.SmallIconSize };

    /// <summary>Returns the image key and the description, such as "Text Document".</summary>
    public (string Key, string Type) Get(string name, bool isFolder)
    {
        var key = isFolder ? "<folder>" : Path.GetExtension(name).ToLowerInvariant() is { Length: > 0 } ext ? ext : "<none>";
        if (_typeNames.TryGetValue(key, out var type)) return (key, type);
        SHGetFileInfo(isFolder ? "folder" : "file" + (key == "<none>" ? "" : key), isFolder ? 0x10u : 0x80u,
            out var info, (uint)Marshal.SizeOf<FileInfoData>(), UseFileAttributes | Icon | SmallIcon | TypeName);
        if (info.IconHandle != 0)
        {
            using (var icon = System.Drawing.Icon.FromHandle(info.IconHandle)) Images.Images.Add(key, icon.ToBitmap());
            DestroyIcon(info.IconHandle);
        }
        return (key, _typeNames[key] = info.Type ?? "");
    }

    /// <summary>Draws a symbol from the icon font that ships with Windows 10 and 11. In dark mode the colour is made brighter.</summary>
    public static Bitmap Glyph(char symbol, Color color, int size)
    {
        if (Application.IsDarkModeEnabled) color = Color.FromArgb(Brighter(color.R), Brighter(color.G), Brighter(color.B));
        var bitmap = new Bitmap(size, size);
        using var g = Graphics.FromImage(bitmap);
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        using var font = new Font("Segoe MDL2 Assets", size * 0.78f, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(color);
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(symbol.ToString(), font, brush, new RectangleF(0, 0, size, size), format);
        return bitmap;
    }

    private static int Brighter(byte part) => part + (255 - part) * 45 / 100;

    /// <summary>Draws a toolbar as Windows does, except that disabled icons stay visible in dark mode.</summary>
    public sealed class ToolRenderer : ToolStripSystemRenderer
    {
        protected override void OnRenderItemImage(ToolStripItemImageRenderEventArgs e)
        {
            if (e.Image is null || e.Item.Enabled || !Application.IsDarkModeEnabled)
            {
                base.OnRenderItemImage(e);
                return;
            }
            using var faded = new ImageAttributes();
            faded.SetColorMatrix(new ColorMatrix { Matrix33 = 0.45f });
            e.Graphics.DrawImage(e.Image, e.ImageRectangle, 0, 0, e.Image.Width, e.Image.Height, GraphicsUnit.Pixel, faded);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            if (e.Item is { Enabled: false } && Application.IsDarkModeEnabled) e.ArrowColor = SystemColors.GrayText;
            base.OnRenderArrow(e);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileInfoData
    {
        public nint IconHandle;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string Type;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfo(string path, uint attributes, out FileInfoData info, uint size, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint handle);
}
