using Tokama.Features.Books;
using Tokama.Shared.Ai;
using Tokama.Shared.Data.Entities;

namespace Tokama.Tests.Features.Books;

public sealed class BookEstimateTests
{
    /// <summary>$2 and $10 for a million tokens in and out.</summary>
    private static readonly AiModel _model = new("m", "M", true, 200_000, 8_000, new AiPrice(2, 10, 0, 0));

    [Theory]
    // No pieces yet: the minimum in ordinary articles.
    [InlineData(0, 0, 5, "0.1145", "0.3675")]
    // A list of 4,000 characters is 1,000 more tokens in the outline and each chapter: 3 calls, then 6.
    [InlineData(0, 0, 5, "0.1205", "0.3795", 4_000)]
    // Pieces too short to write from cost nothing: the same as none.
    [InlineData(4, 599, 5, "0.1145", "0.3675")]
    // 30 long ones, and no more count, however many wait.
    [InlineData(30, 24_000, 5, "0.9258", "1.1858")]
    [InlineData(45, 100_000, 5, "0.9258", "1.1858")]
    public void A_range_from_the_writers_limits(int pieces, int characters, int minimum, string low, string high, int interests = 0)
    {
        var mine = Enumerable.Range(1, pieces)
            .Select(i => new BookPiece(BookPieceKind.Save, i, "t", null, "", false, 1, characters, DateTimeOffset.UnixEpoch))
            .ToList();

        var (from, to) = BookEstimate.Of(mine, minimum, interests, _model);

        var culture = System.Globalization.CultureInfo.InvariantCulture;
        Assert.Equal((decimal.Parse(low, culture), decimal.Parse(high, culture)), (from, to));
    }
}
