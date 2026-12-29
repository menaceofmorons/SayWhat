using SayWhat.Core.Settings;

namespace SayWhat.App.Theme;

public static class ThemeResolver
{
    public static ViewTheme Resolve(ViewTheme requested, bool windowsUsesLightTheme) => requested switch
    {
        ViewTheme.FollowWindows => windowsUsesLightTheme ? ViewTheme.Light : ViewTheme.Dark,
        _ => requested,
    };
}
