using System.Globalization;
using System.Text.RegularExpressions;

namespace DevDash.Hub.Tests;

/// <summary>
/// Text on the filled buttons and bars meets WCAG AA (4.5:1) in both themes. White on the dark theme's accent blue
/// was 2.2:1 and white on its red error bar 3.4:1 (PLAN.md §30).
/// </summary>
public sealed partial class ContrastTests
{
    private static readonly string Css = File.ReadAllText(Path.Combine(ModalTests.RepoRoot(), "src", "DevDash.Hub", "wwwroot", "app.css"));

    /// <summary>The custom properties of the dark theme (the first <c>:root</c>) or the light one (inside prefers-color-scheme: light).</summary>
    private static Dictionary<string, string> Theme(bool light)
    {
        var start = light ? Css.IndexOf("@media (prefers-color-scheme: light)", StringComparison.Ordinal) : Css.IndexOf(":root {", StringComparison.Ordinal);
        var body = Css[start..Css.IndexOf("}", start, StringComparison.Ordinal)];
        return Variable().Matches(body).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
    }

    private static double Luminance(string hex)
    {
        hex = hex.TrimStart('#');
        double Channel(int at)
        {
            var c = int.Parse(hex.Substring(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(0)) + (0.7152 * Channel(2)) + (0.0722 * Channel(4));
    }

    internal static double Ratio(string a, string b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Primary_buttons_and_the_error_bar_are_readable(bool light)
    {
        var theme = Theme(light);
        var dark = Theme(false);
        string Var(string name) => theme.GetValueOrDefault(name) ?? dark[name];

        Assert.True(Ratio(Var("--on-accent"), Var("--accent")) >= 4.5, $"primary button {Ratio(Var("--on-accent"), Var("--accent")):F2}:1");
        Assert.True(Ratio("#ffffff", Var("--danger-strong")) >= 4.5, $"error bar {Ratio("#ffffff", Var("--danger-strong")):F2}:1");
    }

    [Fact]
    public void The_light_theme_keeps_its_colours()
    {
        var light = Theme(true);

        Assert.Equal("#ffffff", light["--on-accent"]); // white on #0969da, as before: 5.2:1
        Assert.Equal(light["--danger"], light["--danger-strong"]); // the error bar's red is unchanged
        Assert.Equal(2.15, Math.Round(Ratio("#ffffff", Theme(false)["--accent"]), 2)); // what the dark theme had
    }

    [Fact]
    public void Filled_buttons_and_bars_use_the_readable_pairs()
    {
        Assert.Contains("button.primary { background: var(--accent); border-color: var(--accent); color: var(--on-accent); }", Css);
        Assert.Matches(@"#blazor-error-ui \{\s*background: var\(--danger-strong\); color: #fff;", Css);
    }

    [GeneratedRegex(@"(--[a-z0-9-]+):\s*(#[0-9a-fA-F]{6})\s*;")]
    private static partial Regex Variable();
}
