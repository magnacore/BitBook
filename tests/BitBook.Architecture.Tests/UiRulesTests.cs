// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace BitBook.Architecture.Tests;

/// <summary>
/// The UI rules (src/BitBook.App/AGENTS.md, DESIGN.md §3–§4): the shared UI stays platform-neutral (TODO 4.3e), views
/// use tokens only (4.3g), and the colour resources are exactly the generated tokens (4.3f).
/// </summary>
public sealed partial class UiRulesTests
{
    private const string App = "src/BitBook.App";

    /// <summary>
    /// APIs only a desktop has (processes, the registry, native interop, desktop-only Avalonia parts): the shared UI
    /// reaches them through a platform service that the head implements.
    /// </summary>
    private static readonly string[] DesktopOnly =
    [
        "System.Diagnostics.Process", "Process.Start", "ProcessStartInfo", "Microsoft.Win32", "DllImport", "LibraryImport",
        "NativeLibrary", "Avalonia.Win32", "Avalonia.X11", "Avalonia.Native", "Avalonia.FreeDesktop", "Avalonia.Desktop",
        "TrayIcon", "NativeMenu", "UsePlatformDetect", "Environment.SpecialFolder",
    ];

    /// <summary>The packages the shared UI may use: each is pure managed code that runs on every head.</summary>
    private static readonly string[] AllowedPackages = ["Avalonia", "Avalonia.Themes.Fluent", "CommunityToolkit.Mvvm", "QRCoder", "ZXing.Net"];

    [Fact]
    public void SharedUiUsesNoDesktopOnlyApi()
    {
        List<string> found = [];
        foreach (string file in Directory.EnumerateFiles(RepositoryRoot.PathOf(App), "*.cs", SearchOption.AllDirectories).Where(NotBuildOutput))
        {
            string code = File.ReadAllText(file);
            found.AddRange(DesktopOnly.Where(api => code.Contains(api, StringComparison.Ordinal)).Select(api => $"{Relative(file)}: {api}"));
        }

        Assert.Empty(found);
    }

    [Fact]
    public void SharedUiReferencesOnlyPortablePackages()
    {
        XDocument project = XDocument.Load(RepositoryRoot.PathOf($"{App}/BitBook.App.csproj"));
        string[] packages = [.. project.Descendants("PackageReference").Select(p => (string?)p.Attribute("Include") ?? string.Empty)];
        Assert.All(packages, p => Assert.Contains(p, AllowedPackages));
    }

    [Fact]
    public void ViewsUseNoHardCodedColoursOrFontSizes()
    {
        List<string> found = [];
        foreach (string file in Directory.EnumerateFiles(RepositoryRoot.PathOf(App), "*.axaml", SearchOption.AllDirectories).Where(NotBuildOutput))
        {
            if (Relative(file).StartsWith($"{App}/Theme/", StringComparison.Ordinal))
            {
                continue;
            }

            string xaml = Comment().Replace(File.ReadAllText(file), string.Empty);
            found.AddRange(HexColour().Matches(xaml).Select(m => $"{Relative(file)}: {m.Value}"));
            found.AddRange(LiteralFontSize().Matches(xaml).Select(m => $"{Relative(file)}: {m.Value}"));
            found.AddRange(LiteralBrush().Matches(xaml).Select(m => $"{Relative(file)}: {m.Value}"));
        }

        Assert.Empty(found);
    }

    [Fact]
    public void ViewsTakeTheirTextFromTheStringsResource()
    {
        List<string> found = [];
        foreach (string file in Directory.EnumerateFiles(RepositoryRoot.PathOf(App), "*.axaml", SearchOption.AllDirectories).Where(NotBuildOutput))
        {
            string xaml = Comment().Replace(File.ReadAllText(file), string.Empty);
            found.AddRange(LiteralText().Matches(xaml).Where(m => !Technical(m.Groups[2].Value)).Select(m => $"{Relative(file)}: {m.Value}"));
            found.AddRange(LiteralFormat().Matches(xaml).Where(m => !Technical(m.Groups[1].Value)).Select(m => $"{Relative(file)}: {m.Value}"));
        }

        Assert.Empty(found);
        Assert.Matches(LiteralText(), "<Button Content=\"Delete\" />");
        Assert.DoesNotMatch(LiteralText(), "<Button Content=\"{x:Static l:Strings.Delete}\" />");
        Assert.Matches(LiteralFormat(), "Text=\"{Binding Count, StringFormat='{0} friends'}\"");
    }

    [Fact]
    public void TheRuleFindsHardCodedValues()
    {
        Assert.Matches(HexColour(), "<Border Background=\"#FF0000\" />");
        Assert.Matches(LiteralFontSize(), "<TextBlock FontSize=\"14\" />");
        Assert.Matches(LiteralBrush(), "<TextBlock Foreground=\"Red\" />");
        Assert.DoesNotMatch(LiteralBrush(), "<TextBlock Foreground=\"{DynamicResource OnSurface}\" />");
        Assert.DoesNotMatch(LiteralBrush(), "<Border Background=\"Transparent\" />");
    }

    [Fact]
    public void ColourResourcesAreTheGeneratedTokens()
    {
        Dictionary<string, (string Light, string Dark)> tokens = [];
        foreach (Match m in TokenRow().Matches(File.ReadAllText(RepositoryRoot.PathOf("docs/design/color-tokens.md"))))
        {
            tokens[m.Groups[1].Value] = (m.Groups[2].Value, m.Groups[3].Value);
        }

        Assert.True(tokens.Count >= 35, $"only {tokens.Count} token rows were read");
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XDocument colours = XDocument.Load(RepositoryRoot.PathOf($"{App}/Theme/Colors.axaml"));
        Dictionary<string, Dictionary<string, string>> schemes = colours.Root!.Descendants()
            .Where(e => e.Name.LocalName == "ResourceDictionary" && e.Attribute(x + "Key") is not null)
            .ToDictionary(
                e => (string)e.Attribute(x + "Key")!,
                e => e.Elements().Where(b => b.Name.LocalName == "SolidColorBrush").ToDictionary(b => (string)b.Attribute(x + "Key")!, b => (string)b.Attribute("Color")!));
        foreach ((string role, (string light, string dark)) in tokens)
        {
            Assert.Equal(light, schemes["Light"][role]);
            Assert.Equal(dark, schemes["Dark"][role]);
            Assert.All(schemes.Values, scheme => Assert.True(scheme.ContainsKey(role), $"{role} is missing from a scheme"));
        }

        foreach (XElement colour in colours.Root.Descendants().Where(e => e.Name.LocalName == "Color"))
        {
            string key = (string)colour.Attribute(x + "Key")!;
            string scheme = (string)colour.Parent!.Attribute(x + "Key")!;
            Assert.Equal(schemes[scheme][key[..^"Color".Length]], colour.Value);
        }
    }

    /// <summary>Not words for people: links, URL schemes, emoji and symbols.</summary>
    private static bool Technical(string value)
    {
        return value.StartsWith("bitbook:", StringComparison.Ordinal) || value.StartsWith("https://", StringComparison.Ordinal)
            || !value.Any(char.IsAsciiLetter);
    }

    private static bool NotBuildOutput(string path)
    {
        string relative = Relative(path);
        return !relative.Contains("/bin/", StringComparison.Ordinal) && !relative.Contains("/obj/", StringComparison.Ordinal);
    }

    private static string Relative(string path)
    {
        return Path.GetRelativePath(RepositoryRoot.Directory.FullName, path).Replace('\\', '/');
    }

    [GeneratedRegex("(?<![\\w.])(Text|Content|PlaceholderText|Watermark|AutomationProperties\\.Name|ToolTip\\.Tip|OnContent|OffContent|Title)=\"([^\"{][^\"]*)\"", RegexOptions.CultureInvariant)]
    private static partial Regex LiteralText();

    [GeneratedRegex("StringFormat='([^']*)'", RegexOptions.CultureInvariant)]
    private static partial Regex LiteralFormat();

    [GeneratedRegex("<!--.*?-->", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Comment();

    [GeneratedRegex("\"#[0-9A-Fa-f]{3,8}\"", RegexOptions.CultureInvariant)]
    private static partial Regex HexColour();

    [GeneratedRegex("FontSize=\"[0-9.]+\"", RegexOptions.CultureInvariant)]
    private static partial Regex LiteralFontSize();

    [GeneratedRegex("\\b(?:Foreground|Background|BorderBrush|Fill|Stroke|Color)=\"(?!\\{|Transparent\")[^\"]+\"", RegexOptions.CultureInvariant)]
    private static partial Regex LiteralBrush();

    [GeneratedRegex(@"^\| `(\w+)` \| `(#[0-9A-F]{6})` \| `(#[0-9A-F]{6})` \|$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex TokenRow();
}
