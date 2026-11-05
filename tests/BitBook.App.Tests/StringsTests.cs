// SPDX-License-Identifier: GPL-3.0-or-later
using System.Reflection;
using System.Text.RegularExpressions;
using BitBook.App.Localization;

namespace BitBook.App.Tests;

/// <summary>The app's texts (TODO 4.11): the resource file and the <see cref="Strings"/> class name the same texts.</summary>
public sealed partial class StringsTests
{
    [Fact]
    public void EveryTextInTheResourceHasAPropertyAndBack()
    {
        string resx = File.ReadAllText(Path.Combine(Root(), "src", "BitBook.App", "Localization", "Strings.resx"));
        string[] names = [.. DataName().Matches(resx).Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal)];
        string[] properties = [.. typeof(Strings).GetProperties(BindingFlags.Public | BindingFlags.Static).Where(p => p.PropertyType == typeof(string)).Select(p => p.Name).Order(StringComparer.Ordinal)];
        Assert.Equal(names, properties);
        System.Resources.ResourceManager resources = new("BitBook.App.Localization.Strings", typeof(Strings).Assembly);
        Assert.All(properties, p => Assert.NotNull(resources.GetString(p, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void TextsWithValuesAreFilledInTheReadersCulture()
    {
        Assert.Equal("Request sent to Anna", Loc.Format(Strings.RequestSentTo, "Anna"));
        Assert.Equal("Words 3, 7, 19", Loc.Format(Strings.ConfirmWordsPrompt, "3, 7, 19"));
        Assert.Equal("Approved", Strings.Approved);
    }

    private static string Root()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BitBook.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("The repository wasn't found.");
    }

    [GeneratedRegex("<data name=\"(\\w+)\"", RegexOptions.CultureInvariant)]
    private static partial Regex DataName();
}
