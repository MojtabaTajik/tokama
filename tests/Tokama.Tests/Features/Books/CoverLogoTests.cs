using System.Globalization;
using System.Text.RegularExpressions;
using SkiaSharp;
using Tokama.Features.Books.Epub;

namespace Tokama.Tests.Features.Books;

/// <summary>The book's cover draws the logo a second time, in code: it must stay the logo of the pages.</summary>
public sealed class CoverLogoTests
{
    [Fact]
    public void The_cover_has_the_shapes_and_colours_of_the_logo_on_the_pages()
    {
        var logo = Read("src/Tokama/Shared/Web/Components/Logo/_Logo.cshtml");
        var tokens = Read("src/Tokama/Styles/Shared/Tokens/tokens.css");

        Assert.Equal(
            [CoverDrawing.LogoBody, CoverDrawing.LogoMouth, CoverDrawing.LogoName],
            Regex.Matches(logo, "<path[^>]* d=\"([^\"]+)\"").Select(m => m.Groups[1].Value));
        Assert.Equal(
            [CoverDrawing.LogoEye, CoverDrawing.LogoPupil],
            Regex.Matches(logo, "<ellipse[^>]* cx=\"([^\"]+)\" cy=\"([^\"]+)\" rx=\"([^\"]+)\" ry=\"\\3\"")
                .Select(m => (Number(m.Groups[1]), Number(m.Groups[2]), Number(m.Groups[3]))));
        Assert.Equal(CoverDrawing.LogoLineWidth, Number(Regex.Match(logo, "stroke-width=\"([^\"]+)\"").Groups[1]));
        string[] parts = ["body", "eye", "pupil", "line"];
        Assert.Equal(
            [CoverDrawing.LogoBodyColour, CoverDrawing.LogoEyeColour, CoverDrawing.LogoPupilColour, CoverDrawing.LogoLineColour],
            parts.Select(part => SKColor.Parse(Assert.Single(Regex.Matches(tokens, $"--logo-{part}: (#[0-9A-Fa-f]{{6}});")).Groups[1].Value)));
    }

    private static float Number(Group group) => float.Parse(group.Value, CultureInfo.InvariantCulture);

    private static string Read(string path)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Tokama.sln")))
        {
            folder = folder.Parent;
        }

        return File.ReadAllText(Path.Combine(folder!.FullName, path));
    }
}
