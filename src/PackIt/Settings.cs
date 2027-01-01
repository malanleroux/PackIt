using Microsoft.Win32;

namespace PackIt;

/// <summary>Whether PackIt is dark. The numbers are what is saved.</summary>
internal enum DarkMode { Off = 0, On = 1, System = 2 }

/// <summary>What PackIt remembers for this user between one start and the next.</summary>
internal static class Settings
{
    private const string Key = @"HKEY_CURRENT_USER\Software\PackIt", WindowsColours = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    /// <summary>What the user chose. Until then, PackIt does as Windows does.</summary>
    public static DarkMode DarkMode
    {
        get => Registry.GetValue(Key, nameof(DarkMode), null) is int value && Enum.IsDefined((DarkMode)value) ? (DarkMode)value : DarkMode.System;
        set => Registry.SetValue(Key, nameof(DarkMode), (int)value);
    }

    /// <summary>Whether PackIt should be dark now. A Windows contrast theme has colours of its own.</summary>
    public static bool IsDark => DarkMode switch
    {
        DarkMode.On => true,
        DarkMode.Off => false,
        _ => !SystemInformation.HighContrast && Registry.GetValue(WindowsColours, "AppsUseLightTheme", 1) is 0,
    };

    public static bool ShowPreview
    {
        get => Registry.GetValue(Key, nameof(ShowPreview), 0) is 1;
        set => Registry.SetValue(Key, nameof(ShowPreview), value ? 1 : 0);
    }

    public static void Delete() => Registry.CurrentUser.DeleteSubKeyTree(@"Software\PackIt", throwOnMissingSubKey: false);
}
