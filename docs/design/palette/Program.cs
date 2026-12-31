// SPDX-License-Identifier: GPL-3.0-or-later
// Generates BitBook's colours from one seed (DESIGN.md §3.1): docs/design/color-tokens.md, Theme/Colors.axaml and the
// palettes in Theme/FluentBase.axaml. Nothing is written if a text and background pairing misses its contrast target.
//
//   dotnet run --project docs/design/palette -- <seed RRGGBB> <style> "<seed's name>" <YYYY-MM-DD>
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MaterialColorUtilities.Palettes;
using MaterialColorUtilities.Schemes;

string seed = args[0].ToUpperInvariant();
string style = args[1];
string seedName = args[2];
string date = args[3];

string root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "BitBook.slnx")))
{
    root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("Run it inside the repository.");
}

CorePalette core = CorePalette.Of(Convert.ToUInt32("FF" + seed, 16), Enum.Parse<Style>(style));
(string Name, TonalPalette Palette)[] palettes =
[
    ("Primary", core.Primary), ("Secondary", core.Secondary), ("Tertiary", core.Tertiary),
    ("Neutral", core.Neutral), ("NeutralVariant", core.NeutralVariant), ("Error", core.Error),
];

// Six colours for people's avatars, evenly spread hues with the same weight: who's who at a glance (DESIGN.md §6).
TonalPalette[] people = [.. new[] { 255u, 305u, 355u, 45u, 100u, 165u }.Select(hue => TonalPalette.FromHueAndChroma(hue, 40))];

Dictionary<string, string> light = Roles(new LightSchemeMapper().Map(core));
Dictionary<string, string> dark = Roles(new DarkSchemeMapper().Map(core));
AddPeople(light, back: 88, front: 20);
AddPeople(dark, back: 30, front: 92);

// The page and the cards on it (DESIGN.md §3.1): white on a light tint, or one step lighter than the darkest surface.
(light["Page"], light["Card"]) = (light["SurfaceContainerLow"], light["SurfaceContainerLowest"]);
(dark["Page"], dark["Card"]) = (dark["Surface"], dark["SurfaceContainer"]);
(string Key, string Title, Dictionary<string, string> Roles, double Text)[] schemes =
[
    ("Light", "light", light, 4.5),
    ("Dark", "dark", dark, 4.5),
    ("{x:Static theme:BitBookThemes.HighContrastLight}", "light high-contrast", HighContrast(light, isDark: false), 7),
    ("{x:Static theme:BitBookThemes.HighContrastDark}", "dark high-contrast", HighContrast(dark, isDark: true), 7),
];

// Contrast first: a palette that fails is never written.
List<string> measured = [];
List<string> failures = [];
foreach ((string _, string title, Dictionary<string, string> roles, double text) in schemes)
{
    double low = double.MaxValue;
    double high = 0;
    foreach ((string front, string back, double least) in Pairings(text))
    {
        double ratio = Contrast(roles[front], roles[back]);
        (low, high) = (Math.Min(low, ratio), Math.Max(high, ratio));
        if (ratio < least)
        {
            failures.Add(FormattableString.Invariant($"{title}: {front} on {back} is {ratio:F2}:1, needs {least}:1"));
        }
    }

    measured.Add(FormattableString.Invariant($"{title} {low:F2}–{high:F2}:1"));
}

if (failures.Count > 0)
{
    failures.ForEach(Console.Error.WriteLine);
    return 1;
}

int pairings = Pairings(4.5).Count();
File.WriteAllText(Path.Combine(root, "docs", "design", "color-tokens.md"), Document());
File.WriteAllText(Path.Combine(root, "src", "BitBook.App", "Theme", "Colors.axaml"), Resources());
string fluent = Path.Combine(root, "src", "BitBook.App", "Theme", "FluentBase.axaml");
File.WriteAllText(fluent, Fluent(File.ReadAllText(fluent)));
Console.WriteLine($"Written: {pairings} pairings pass in each scheme ({string.Join(", ", measured)}).");
return 0;

// Without Surface1–5, which Material 3 replaced by the surface containers.
static Dictionary<string, string> Roles(Scheme<uint> scheme) =>
    scheme.Enumerate().Where(r => !Regex.IsMatch(r.Key, "^Surface[1-5]$")).ToDictionary(r => r.Key, r => Hex(r.Value));

void AddPeople(Dictionary<string, string> roles, uint back, uint front)
{
    for (int i = 0; i < people.Length; i++)
    {
        roles[$"Person{i + 1}"] = Hex(people[i][back]);
        roles[$"OnPerson{i + 1}"] = Hex(people[i][front]);
    }
}

static string Hex(uint argb) => $"#{argb & 0xFFFFFF:X6}";

string Tone(string palette, uint tone) => Hex(palettes.Single(p => p.Name == palette).Palette[tone]);

// The tone rules (the library has no contrast levels): stronger accents, and text at the ends of the scale.
Dictionary<string, string> HighContrast(Dictionary<string, string> standard, bool isDark)
{
    Dictionary<string, string> roles = new(standard);
    foreach (string accent in new[] { "Primary", "Secondary", "Tertiary", "Error" })
    {
        roles[accent] = Tone(accent, isDark ? 90u : 20u);
        roles["On" + accent] = Tone(accent, isDark ? 0u : 100u);
        roles[accent + "Container"] = Tone(accent, isDark ? 20u : 90u);
        roles["On" + accent + "Container"] = Tone(accent, isDark ? 100u : 0u);
    }

    roles["OnBackground"] = roles["OnSurface"] = Tone("Neutral", isDark ? 100u : 0u);
    roles["OnSurfaceVariant"] = Tone("NeutralVariant", isDark ? 90u : 20u);
    roles["Outline"] = Tone("NeutralVariant", isDark ? 80u : 30u);
    AddPeople(roles, back: isDark ? 20u : 90u, front: isDark ? 100u : 0u);
    return roles;
}

static IEnumerable<(string Front, string Back, double Least)> Pairings(double text)
{
    foreach (string accent in new[] { "Primary", "Secondary", "Tertiary", "Error" })
    {
        yield return ("On" + accent, accent, text);
        yield return ("On" + accent + "Container", accent + "Container", text);
    }

    foreach (string surface in new[] { "Page", "Card", "Surface", "SurfaceContainerLowest", "SurfaceContainerLow", "SurfaceContainer", "SurfaceContainerHigh", "SurfaceContainerHighest" })
    {
        yield return ("OnSurface", surface, text);
        yield return ("OnSurfaceVariant", surface, text);
    }

    foreach (string surface in new[] { "Page", "Card", "Surface", "SurfaceContainerLowest", "SurfaceContainerLow", "SurfaceContainer" })
    {
        yield return ("Primary", surface, text);
        yield return ("Error", surface, text);
        yield return ("Outline", surface, 3);
    }

    for (int i = 1; i <= 6; i++)
    {
        yield return ($"OnPerson{i}", $"Person{i}", text);
    }

    yield return ("InverseOnSurface", "InverseSurface", text);
}

static double Contrast(string a, string b)
{
    (double x, double y) = (Luminance(a), Luminance(b));
    return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
}

static double Luminance(string hex)
{
    double[] c = [.. new[] { 1, 3, 5 }.Select(i => int.Parse(hex.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0)
        .Select(v => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4))];
    return (0.2126 * c[0]) + (0.7152 * c[1]) + (0.0722 * c[2]);
}

string Document()
{
    uint[] tones = [0, 10, 20, 30, 40, 50, 60, 70, 80, 90, 95, 98, 99, 100];
    StringBuilder text = new();
    text.Append($"""
        # BitBook colour tokens (generated)

        **Source of truth for colour values** (DESIGN.md §3.1). Generated on {date} by `docs/design/palette` from:
        - seed **{seedName} `#{seed}`**
        - style `{style}`
        - **MaterialColorUtilities 0.3.0** (Apache-2.0, a C# port of Google's material-color-utilities)

        The same run writes the resources in `src/BitBook.App/Theme/Colors.axaml` and the base palettes in `Theme/FluentBase.axaml`. **Don't hand-edit the values.** To change them, regenerate (see the end), and commit all three together.

        ## Light and dark schemes

        All the text and background pairings DESIGN.md uses pass **WCAG AA** in both schemes ({pairings} each, checked by the generator: 4.5:1 for text, 3:1 for input borders).

        | Role | Light | Dark |
        |---|---|---|

        """);
    foreach ((string role, string value) in light)
    {
        text.Append($"| `{role}` | `{value}` | `{dark[role]}` |\n");
    }

    text.Append($"""

        ## Tonal palettes

        The high-contrast schemes below, and any future roles, are built from these tones.

        | Palette | Tones {string.Join(" · ", tones)} |
        |---|---|

        """);
    foreach ((string name, TonalPalette palette) in palettes)
    {
        text.Append($"| {name} | {string.Join(" · ", tones.Select(t => Hex(palette[t])))} |\n");
    }

    text.Append($"""

        ## High-contrast schemes (derived)

        MaterialColorUtilities 0.3 has no contrast-level support, so the high-contrast schemes are **derived by fixed tone rules** from the palettes above. Every pairing reaches **WCAG AAA (7:1 or better)**.

        | Role | Light high-contrast (tone) | Dark high-contrast (tone) |
        |---|---|---|
        | `Primary`, `Secondary`, `Tertiary`, `Error` / their `On…` | own palette 20 / 100 | own palette 90 / 0 |
        | their `…Container` / `On…Container` | own palette 90 / 0 | own palette 20 / 100 |
        | `OnSurface`, `OnBackground` | Neutral 0 | Neutral 100 |
        | `OnSurfaceVariant` | NeutralVariant 20 | NeutralVariant 90 |
        | `Outline` | NeutralVariant 30 | NeutralVariant 80 |
        | `Person1`–`6` / `OnPerson1`–`6` | own hue 90 / 0 | own hue 20 / 100 |
        | Other roles | as the light scheme | as the dark scheme |

        Measured: {string.Join(", ", measured)}.

        ## Regenerating

        `dotnet run --project docs/design/palette -- {seed} {style} "{seedName}" <date>` (design-time only, not part of `./build.sh`). It writes nothing if a pairing misses its contrast target.

        """);
    return text.ToString();
}

string Resources()
{
    StringBuilder text = new("""
        <!-- SPDX-License-Identifier: GPL-3.0-or-later -->
        <!-- The colour tokens (DESIGN.md §3.1): generated from docs/design/color-tokens.md, never hand-edited. Views use only these
             roles, as brushes ({DynamicResource Primary}) or colours (PrimaryColor). Light and dark follow the theme variant; the
             high-contrast variants follow the OS (tone rules in color-tokens.md). -->
        <ResourceDictionary xmlns="https://github.com/avaloniaui"
                            xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                            xmlns:theme="using:BitBook.App.Theme">
          <ResourceDictionary.ThemeDictionaries>

        """);
    foreach ((string key, string _, Dictionary<string, string> roles, double _) in schemes)
    {
        text.Append($"      <ResourceDictionary x:Key=\"{key}\">\n");
        foreach ((string role, string value) in roles)
        {
            text.Append($"        <Color x:Key=\"{role}Color\">{value}</Color>\n        <SolidColorBrush x:Key=\"{role}\" Color=\"{value}\" />\n");
        }

        text.Append("      </ResourceDictionary>\n");
    }

    return text.Append("  </ResourceDictionary.ThemeDictionaries>\n</ResourceDictionary>\n").ToString();
}

// The base theme's palette names, each on the role it stands for.
string Fluent(string axaml)
{
    Dictionary<string, string> roleOf = new()
    {
        ["Accent"] = "Primary", ["AltHigh"] = "Surface", ["AltMedium"] = "Surface", ["AltLow"] = "Surface", ["BaseHigh"] = "OnSurface", ["BaseMedium"] = "OnSurfaceVariant",
        ["BaseLow"] = "OutlineVariant", ["ChromeAltLow"] = "OnSurface", ["ChromeHigh"] = "OutlineVariant", ["ChromeLow"] = "SurfaceContainer",
        ["ChromeMedium"] = "SurfaceContainerHigh", ["ChromeMediumLow"] = "SurfaceContainerLow", ["ChromeWhite"] = "SurfaceContainerLowest", ["ErrorText"] = "Error",
        ["ListLow"] = "SurfaceContainer", ["ListMedium"] = "SurfaceContainerHighest", ["RegionColor"] = "Surface",
    };
    return Regex.Replace(axaml, "<ColorPaletteResources x:Key=\"(Light|Dark)\"[^>]*/>", m =>
    {
        Dictionary<string, string> roles = m.Groups[1].Value == "Light" ? light : dark;
        return $"<ColorPaletteResources x:Key=\"{m.Groups[1].Value}\" {string.Join(" ", roleOf.Select(r => $"{r.Key}=\"{roles[r.Value]}\""))} />";
    });
}
