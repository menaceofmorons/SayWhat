using System.Globalization;
using SayWhat.Core.Settings;

namespace SayWhat.Platform.Windows.Settings;

public sealed class WindowsDisplayLanguage : IDisplayLanguage
{
    private readonly Func<CultureInfo> _displayCulture;

    public WindowsDisplayLanguage()
        : this(() => CultureInfo.CurrentUICulture)
    {
    }

    public WindowsDisplayLanguage(Func<CultureInfo> displayCulture)
    {
        _displayCulture = displayCulture;
    }

    public string Name => _displayCulture().Name;
}
