using System.IO;
using System.Windows;
using SayWhat.App.Theme;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Settings;

namespace SayWhat.App.Shell;

public sealed class ShellAppearance
{
    public const string FontSizeKey = "Shell.FontSize";

    // TUNE: font size at 100 %, the KillRight Medium size the text-size steps are percentages of.
    public const double BaseFontSize = 13;

    private const double LargestFontSize = 35791;

    private readonly Action<AppSettings> save;
    private readonly ResourceDictionary resources;
    private readonly Func<bool> windowsUsesLightTheme;
    private readonly DiagnosticsLog diagnostics;
    private AppSettings settings;
    private ResourceDictionary? brushes;

    public ShellAppearance(
        AppSettings settings,
        Action<AppSettings> save,
        ResourceDictionary resources,
        Func<bool> windowsUsesLightTheme,
        DiagnosticsLog diagnostics)
    {
        this.settings = settings;
        this.save = save;
        this.resources = resources;
        this.windowsUsesLightTheme = windowsUsesLightTheme;
        this.diagnostics = diagnostics;
        Shown = settings.View;
        Preview(Shown);
    }

    public event Action<ViewSettings>? Changed;

    public ViewSettings Saved => settings.View;

    public ViewSettings Shown { get; private set; }

    public bool Apply(ViewSettings view)
    {
        Preview(view);
        return Save();
    }

    public void Preview(ViewSettings view)
    {
        var theme = ThemeResolver.Resolve(view.Theme, windowsUsesLightTheme());
        ApplyBrushes(theme);
        resources[FontSizeKey] = Math.Min(BaseFontSize * view.TextSizePercent / 100, LargestFontSize);
        Shown = view;
        Changed?.Invoke(view);
    }

    public bool Save()
    {
        var updated = settings with { View = Shown };
        try
        {
            save(updated);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            diagnostics.RecordError(nameof(ShellAppearance), exception.GetType().Name);
            diagnostics.Flush();
            return false;
        }

        settings = updated;
        return true;
    }

    public void Revert() => Preview(Saved);

    private void ApplyBrushes(ViewTheme theme)
    {
        var source = new Uri($"/SayWhat;component/Theme/Brushes.{theme}.xaml", UriKind.Relative);
        var next = (ResourceDictionary)System.Windows.Application.LoadComponent(source);
        if (brushes is not null)
        {
            resources.MergedDictionaries.Remove(brushes);
        }

        resources.MergedDictionaries.Add(next);
        brushes = next;
    }
}
