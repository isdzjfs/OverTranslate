using OverTranslate.Services;
using OverTranslate.Views.Settings;
using Xunit;

namespace OverTranslate.Tests;

public class CaptureTranslationFontTests
{
    [Fact]
    public void EmptySelectionKeepsTheShippedFontStack()
    {
        Assert.Equal(
            CaptureTranslationFont.DefaultFamilySource,
            CaptureTranslationFont.SourceFor(""));
    }

    [Fact]
    public void SelectedFontComesFirstAndRetainsGlyphFallbacks()
    {
        Assert.Equal(
            "Microsoft YaHei UI, Microsoft JhengHei, Segoe UI, Sans-Serif",
            CaptureTranslationFont.SourceFor(" Microsoft YaHei UI "));
    }

    [Theory]
    [InlineData("Microsoft JhengHei", "Microsoft JhengHei, Segoe UI, Sans-Serif")]
    [InlineData("Segoe UI", "Segoe UI, Microsoft JhengHei, Sans-Serif")]
    public void SelectingAnExistingFallbackDoesNotDuplicateIt(string selected, string expected)
    {
        Assert.Equal(expected, CaptureTranslationFont.SourceFor(selected));
    }

    [Fact]
    public void CustomFontRetainsTheTargetsNativeGlyphFallback()
    {
        Assert.Equal("Microsoft YaHei, Segoe UI, Sans-Serif", CaptureTranslationFont.SourceFor("", "ZH-HANS"));
        Assert.Equal("Consolas, Yu Gothic UI, Segoe UI, Sans-Serif", CaptureTranslationFont.SourceFor("Consolas", "JA"));
    }

    [Theory]
    [InlineData("RU", LocalizationService.English, "Segoe UI, Microsoft JhengHei, Sans-Serif")]
    [InlineData("VI", LocalizationService.SimplifiedChinese, "Segoe UI, Microsoft YaHei, Sans-Serif")]
    [InlineData("FA", LocalizationService.Japanese, "Segoe UI, Yu Gothic UI, Sans-Serif")]
    public void NonCjkTargetsPreserveUpstreamFallbackChain(string target, string uiLanguage, string expectedDefault)
    {
        Assert.Equal(expectedDefault, CaptureTranslationFont.SourceFor("", target, uiLanguage));
        Assert.Equal($"Consolas, {expectedDefault}", CaptureTranslationFont.SourceFor("Consolas", target, uiLanguage));
        Assert.Equal(expectedDefault, CaptureTranslationFont.SourceFor("Segoe UI", target, uiLanguage));
        Assert.Equal(
            $"Consolas, {expectedDefault}",
            CaptureTranslationFont.Resolve("Consolas", target, uiLanguage).Source);
    }

    [Fact]
    public void FontOptionsMatchInstalledFamilyCaseInsensitivelyForSelectedValue()
    {
        var (options, selectedValue) = SettingsPage.BuildFontFamilyOptions(
            ["Consolas", "Segoe UI"], " segoe ui ", "Default");

        Assert.Equal(["", "Consolas", "Segoe UI"], options.Select(o => o.Value));
        Assert.Equal("Segoe UI", selectedValue);
        Assert.Contains(options, o => Equals(o.Value, selectedValue));
    }

    [Fact]
    public void FontOptionsKeepUninstalledFamilyVisibleAndSelected()
    {
        var (options, selectedValue) = SettingsPage.BuildFontFamilyOptions(
            ["Consolas", "Segoe UI"], "RemovedFont", "Default");

        Assert.Equal(["", "RemovedFont", "Consolas", "Segoe UI"], options.Select(o => o.Value));
        Assert.Equal("RemovedFont", selectedValue);
    }

    [Fact]
    public void FontOptionsSelectDefaultWhenEmpty()
    {
        var (options, selectedValue) = SettingsPage.BuildFontFamilyOptions(
            ["Consolas", "Segoe UI"], "  ", "Default");

        Assert.Equal(["", "Consolas", "Segoe UI"], options.Select(o => o.Value));
        Assert.Equal("", selectedValue);
        Assert.Equal("Default", options[0].Display);
    }
}
