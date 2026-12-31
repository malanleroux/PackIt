using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace PackIt.Menu;

// The interfaces must list all their methods, in this order.

[GeneratedComInterface, Guid("00000001-0000-0000-C000-000000000046")]
internal unsafe partial interface IClassFactory
{
    [PreserveSig] int CreateInstance(nint outer, Guid* interfaceId, nint* result);
    void LockServer(int locked);
}

[GeneratedComInterface, Guid("000214E8-0000-0000-C000-000000000046")]
internal partial interface IShellExtInit
{
    void Initialize(nint folder, nint data, nint progId);
}

[GeneratedComInterface, Guid("000214E4-0000-0000-C000-000000000046")]
internal partial interface IContextMenu
{
    [PreserveSig] int QueryContextMenu(nint menu, uint position, uint firstId, uint lastId, uint flags);
    void InvokeCommand(nint request);
    [PreserveSig] int GetCommandString(nuint id, uint kind, nint reserved, nint text, uint length);
}

/// <summary>The Windows functions and structures that the menu needs.</summary>
internal static unsafe partial class Native
{
    public const uint HasId = 0x2, HasSubmenu = 0x4, HasText = 0x40, HasBitmap = 0x80;
    public const ushort FileNames = 15;
    public const uint InMemory = 1;
    public const int SmallIconWidth = 49;
    public const nint AppIcon = 32512;

#pragma warning disable CS0649 // Windows fills these in, or they are only here to put the others in the right place.
    public struct MenuItem
    {
        public uint Size, Fields, Type, State, Id;
        public nint Submenu, CheckedBitmap, UncheckedBitmap;
        public nuint Data;
        public char* Text;
        public uint TextLength;
        public nint Bitmap;
    }

    public struct InvokeInfo
    {
        public uint Size, Flags;
        public nint Window, Verb, Parameters, Folder;
        public int Show;
        public uint HotKey;
        public nint Icon;
    }

    public struct DataFormat
    {
        public ushort Format;
        public nint Device;
        public uint Aspect;
        public int Index;
        public uint Medium;
    }

    public struct DataMedium
    {
        public uint Medium;
        public nint Handle, Owner;
    }

    public struct DropHeader
    {
        public uint NamesOffset;
        public int X, Y, InFrame, IsUnicode;
    }

    public struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitsPerPixel;
        public uint Compression, ImageSize;
        public int HorizontalResolution, VerticalResolution;
        public uint ColorsUsed, ColorsImportant;
    }
#pragma warning restore CS0649

    [LibraryImport("user32.dll")] public static partial nint CreatePopupMenu();
    [LibraryImport("user32.dll")] public static partial int DestroyMenu(nint menu);
    [LibraryImport("user32.dll")] public static partial int GetMenuItemCount(nint menu);
    [LibraryImport("user32.dll")] public static partial nint GetSubMenu(nint menu, int position);
    [LibraryImport("user32.dll", EntryPoint = "GetMenuStringW")] public static partial int GetMenuString(nint menu, uint item, char* text, int length, uint flags);
    [LibraryImport("user32.dll", EntryPoint = "AppendMenuW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int AppendMenu(nint menu, uint flags, nuint id, string text);
    [LibraryImport("user32.dll", EntryPoint = "InsertMenuItemW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool InsertMenuItem(nint menu, uint position, [MarshalAs(UnmanagedType.Bool)] bool byPosition, MenuItem* item);
    [LibraryImport("user32.dll")] public static partial nint GetForegroundWindow();
    [LibraryImport("user32.dll")] public static partial uint GetDpiForWindow(nint window);
    [LibraryImport("user32.dll")] public static partial uint GetDpiForSystem();
    [LibraryImport("user32.dll")] public static partial int GetSystemMetricsForDpi(int index, uint dpi);
    [LibraryImport("user32.dll", EntryPoint = "LoadImageW")] public static partial nint LoadImage(nint dll, nint name, uint type, int width, int height, uint flags);
    [LibraryImport("user32.dll")] public static partial int DrawIconEx(nint canvas, int x, int y, nint icon, int width, int height, uint step, nint brush, uint flags);
    [LibraryImport("user32.dll")] public static partial int DestroyIcon(nint icon);
    [LibraryImport("gdi32.dll")] public static partial nint CreateDIBSection(nint canvas, BitmapHeader* header, uint usage, out nint pixels, nint section, uint offset);
    [LibraryImport("gdi32.dll")] public static partial nint CreateCompatibleDC(nint canvas);
    [LibraryImport("gdi32.dll")] public static partial nint SelectObject(nint canvas, nint thing);
    [LibraryImport("gdi32.dll")] public static partial int DeleteDC(nint canvas);
    [LibraryImport("kernel32.dll")] public static partial nint GlobalLock(nint memory);
    [LibraryImport("kernel32.dll")] public static partial int GlobalUnlock(nint memory);
    [LibraryImport("kernel32.dll")] public static partial nuint GlobalSize(nint memory);
    [LibraryImport("kernel32.dll", EntryPoint = "GetDriveTypeW", StringMarshalling = StringMarshalling.Utf16)] public static partial uint GetDriveType(string root);
    [LibraryImport("ole32.dll")] public static partial int CoCreateInstance(Guid* id, nint outer, uint where, Guid* interfaceId, out nint result);
    [LibraryImport("ole32.dll")] public static partial void ReleaseStgMedium(DataMedium* medium);
    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetModuleHandleEx(uint flags, nint address, out nint module);
    [LibraryImport("shell32.dll")] public static partial int SHGetPathFromIDListEx(nint folder, char* path, uint length, int options);
    [LibraryImport("shell32.dll", EntryPoint = "ShellExecuteW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint ShellExecute(nint window, string? verb, string file, string? parameters, string? folder, int show);
}
