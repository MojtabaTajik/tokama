using System.Globalization;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;

namespace Tokama.Tests.Shared.Web;

/// <summary>
/// <c>docs/colours.md</c> and its two pictures are made from <c>dark.css</c> and <c>light.css</c>. In <c>dark.css</c>
/// the comment behind a colour says what it is for, and a <c>/* Group: … */</c> line starts a group.
/// </summary>
public sealed partial class ColoursPageTests
{
    private const string _themes = "src/Tokama/Styles/Shared/Tokens/Themes/";

    private const string _write =
        "dotnet test --project tests/Tokama.Tests -- --filter-method '*ColoursPageTests.Write_the_colours_page' --explicit only";

    private const string _sans = "-apple-system, 'Segoe UI', system-ui, sans-serif";

    private const string _mono = "ui-monospace, 'SF Mono', Menlo, Consolas, monospace";

    private sealed record Colour(string Name, string Light, string Night, string Use);

    private sealed record Group(string Title, List<Colour> Colours);

    [Fact]
    public void The_colours_page_is_what_the_theme_files_make()
    {
        var root = RepoRoot();
        foreach (var (path, expected) in Build(root))
        {
            var file = Path.Combine(root, path);
            var committed = File.Exists(file) ? Lines(File.ReadAllText(file)) : "";
            Assert.True(committed == expected, $"{path} is not what the theme files make. Do not edit it by hand; write it again with:\n{_write}");
        }
    }

    [Fact(Explicit = true)]
    public void Write_the_colours_page()
    {
        var root = RepoRoot();
        foreach (var (path, content) in Build(root))
        {
            File.WriteAllText(Path.Combine(root, path), content);
        }
    }

    private static (string Path, string Content)[] Build(string root)
    {
        var groups = Read(root);
        return
        [
            ("docs/colours.md", Page(groups)),
            ("docs/colours-light.svg", Picture(groups, "Light", c => c.Light)),
            ("docs/colours-dark.svg", Picture(groups, "Night", c => c.Night)),
        ];
    }

    private static List<Group> Read(string root)
    {
        var light = Lines(File.ReadAllText(Path.Combine(root, _themes + "light.css")));
        var values = DeclarationRegex().Matches(light).ToDictionary(m => m.Groups["name"].Value, m => m.Groups["value"].Value);
        var groups = new List<Group>();
        var listed = new HashSet<string>();
        foreach (var line in Lines(File.ReadAllText(Path.Combine(root, _themes + "dark.css"))).Split('\n'))
        {
            if (GroupRegex().Match(line) is { Success: true } group)
            {
                groups.Add(new Group(group.Groups["title"].Value, []));
            }
            else if (DeclarationRegex().Match(line) is { Success: true } colour)
            {
                var name = colour.Groups["name"].Value;
                var use = colour.Groups["use"].Value;
                Assert.True(use.Length > 0, $"dark.css: say what --color-{name} is for, in a comment behind it.");
                Assert.True(groups.Count > 0, $"dark.css: put --color-{name} below a \"/* Group: … */\" line.");
                Assert.True(values.ContainsKey(name), $"light.css does not set --color-{name}.");
                Assert.True(listed.Add(name), $"dark.css sets --color-{name} twice.");
                groups[^1].Colours.Add(new Colour(name, values[name], colour.Groups["value"].Value, use));
            }
        }

        Assert.NotEmpty(listed);
        Assert.Empty(values.Keys.Except(listed));
        return groups;
    }

    private static string Page(List<Group> groups)
    {
        var rows = string.Concat(groups.SelectMany(g => g.Colours)
            .Select(c => $"| `--color-{c.Name}` | `{c.Light}` | `{c.Night}` | {c.Use} |\n"));
        return Lines($"""
            # Colours

            Tokama has two themes, Light and Night. They use the same names, and every colour on a screen comes from one of them. A stylesheet outside `src/Tokama/Styles/Shared/Tokens/` never holds a colour of its own; a test fails when one does.

            Pick a colour by what it is for, not by how it looks: an error is `--color-danger` in both themes, even though the two reds differ.

            ![The colours of the Light theme](colours-light.svg)

            ![The colours of the Night theme](colours-dark.svg)

            ## The values as text

            | Name | Light | Night | Used for |
            |---|---|---|---|

            """) + rows + Lines("""

            ## Change a colour, or add a theme

            - A colour: edit its line in `src/Tokama/Styles/Shared/Tokens/Themes/light.css` or `dark.css`. Nothing else changes.
            - A theme: add one file beside them that sets every name above. It appears on the Appearance menu by itself.
            - Text must stay readable: 4.5 to 1 against its ground, 3 to 1 for the outline of a control.
            - Then run the tests. `ColoursPageTests` fails and says how to write this page and its two pictures again. Never edit them by hand.

            A few colours are made from these and are not listed: the wash behind a message is its colour at 12 %, and a hover is the text colour at 6 % (`tokens.css`). The logo and the mascot keep their own colours in every theme. They are not covered by the license.

            """);
    }

    /// <summary>One picture of a theme: every colour on a swatch, with its name, value and use.</summary>
    private static string Picture(List<Group> groups, string title, Func<Colour, string> value)
    {
        const int width = 880;
        var all = groups.SelectMany(g => g.Colours).ToDictionary(c => c.Name, c => Escape(value(c)));
        var body = new StringBuilder();
        var y = 64;
        void Add(FormattableString line) => body.Append(line.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (var group in groups)
        {
            Add($"<text x=\"24\" y=\"{y + 16}\" class=\"g\">{Escape(group.Title.ToUpperInvariant())}</text>");
            y += 28;
            var height = 40 * group.Colours.Count;
            Add($"<rect x=\"16\" y=\"{y}\" width=\"{width - 32}\" height=\"{height}\" rx=\"10\" fill=\"{all["surface"]}\" stroke=\"{all["border"]}\"/>");
            for (var i = 0; i < group.Colours.Count; i++)
            {
                var colour = group.Colours[i];
                var row = y + (40 * i);
                if (i > 0)
                {
                    Add($"<line x1=\"16\" x2=\"{width - 16}\" y1=\"{row}\" y2=\"{row}\" stroke=\"{all["border"]}\"/>");
                }

                Add($"<rect x=\"28\" y=\"{row + 8}\" width=\"44\" height=\"24\" rx=\"6\" fill=\"{all["bg"]}\"/>");
                Add($"<rect x=\"28\" y=\"{row + 8}\" width=\"44\" height=\"24\" rx=\"6\" fill=\"{all[colour.Name]}\" stroke=\"{all["border-strong"]}\"/>");
                Add($"<text x=\"88\" y=\"{row + 25}\" class=\"n\">--color-{colour.Name}</text>");
                Add($"<text x=\"300\" y=\"{row + 25}\" class=\"v\">{all[colour.Name]}</text>");
                Add($"<text x=\"500\" y=\"{row + 25}\" class=\"u\">{Escape(colour.Use)}</text>");
            }

            y += height + 16;
        }

        var total = y + 8;
        var (text, muted) = (all["text"], all["text-muted"]);
        return string.Create(CultureInfo.InvariantCulture,
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {width} {total}\" width=\"{width}\" height=\"{total}\" role=\"img\" aria-label=\"The colours of the {title} theme\">\n")
            + $"<style>text{{font-family:{_sans};font-size:13px}}.t{{font-size:22px;font-weight:700;fill:{text}}}.g{{font-size:11px;font-weight:600;letter-spacing:.06em;fill:{muted}}}"
            + $".n{{font-family:{_mono};font-size:12.5px;fill:{text}}}.v{{font-family:{_mono};font-size:12px;fill:{muted}}}.u{{fill:{all["text-secondary"]}}}</style>\n"
            + string.Create(CultureInfo.InvariantCulture, $"<rect width=\"{width}\" height=\"{total}\" rx=\"14\" fill=\"{all["bg"]}\"/>\n")
            + $"<text x=\"24\" y=\"44\" class=\"t\">{title}</text>\n{body}</svg>\n";
    }

    private static string Escape(string text) => SecurityElement.Escape(text);

    private static string Lines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Tokama.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Tokama.sln not found above " + AppContext.BaseDirectory);
    }

    [GeneratedRegex(@"--color-(?<name>[a-z0-9-]+):\s*(?<value>[^;]+);(?:[ \t]*/\*\s*(?<use>.*?)\s*\*/)?")]
    private static partial Regex DeclarationRegex();

    [GeneratedRegex(@"^\s*/\*\s*Group:\s*(?<title>.*?)\s*\*/\s*$")]
    private static partial Regex GroupRegex();
}
