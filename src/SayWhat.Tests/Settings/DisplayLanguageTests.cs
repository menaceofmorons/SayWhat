using System.Globalization;
using SayWhat.Core.Settings;
using SayWhat.Platform.Windows.Settings;

namespace SayWhat.Tests.Settings;

public sealed class DisplayLanguageTests
{
    [Fact]
    public void SelectableTargets_AreExactlyTheDesignList() =>
        Assert.Equal(
            "en af ar cs da de es fi fr hi hu id it nl ro ru sv uk vi zh".Split(' '),
            SettingsLanguages.SelectableTargets);

    [Theory]
    [InlineData("en-US", "en")]
    [InlineData("uk-UA", "uk")]
    [InlineData("zh-CN", "zh")]
    [InlineData("zh-Hant-TW", "zh")]
    [InlineData("DE", "de")]
    [InlineData("ja-JP", "en")]
    [InlineData("ko-KR", "en")]
    [InlineData("pt-BR", "en")]
    [InlineData("", "en")]
    public void DefaultTarget_UsesTheSelectablePrimarySubtag(string display, string target) =>
        Assert.Equal(target, SettingsLanguages.DefaultTarget(display));

    [Fact]
    public void Windows_ReportsTheDisplayCultureName()
    {
        var language = new WindowsDisplayLanguage(() => CultureInfo.GetCultureInfo("fr-CA"));

        Assert.Equal("fr-CA", language.Name);
    }

    [Fact]
    public void Windows_DefaultsToTheCurrentDisplayCulture() =>
        Assert.Equal(CultureInfo.CurrentUICulture.Name, new WindowsDisplayLanguage().Name);
}
