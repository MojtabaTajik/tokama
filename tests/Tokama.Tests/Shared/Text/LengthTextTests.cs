using Tokama.Shared.Text;

namespace Tokama.Tests.Shared.Text;

public sealed class LengthTextTests
{
    [Theory]
    [InlineData(1, "1 min")]
    [InlineData(59, "59 min")]
    [InlineData(60, "1 h")]
    [InlineData(82, "1 h 22 min")]
    [InlineData(1440, "24 h")]
    public void From_an_hour_on_hours_are_named(int minutes, string said) => Assert.Equal(said, LengthText.Played(minutes));
}
