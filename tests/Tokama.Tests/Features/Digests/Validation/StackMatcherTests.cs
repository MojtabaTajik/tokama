using Tokama.Features.Digests.Validation;

namespace Tokama.Tests.Features.Digests.Validation;

public sealed class StackMatcherTests
{
    [Theory]
    [InlineData("ASP.NET Core flaw", ".NET", true)]
    [InlineData("a .NET 9 bug", ".NET", true)]
    [InlineData("IOC evil-c2.net seen", ".NET", false)]
    [InlineData("CPython", "Python", false)]
    [InlineData("see .net.evil now", ".NET", false)]
    [InlineData("ADO.NET and VB.NET", ".NET", true)]
    [InlineData("foo.NET", ".NET", false)]
    [InlineData("Python3", "Python", false)]
    [InlineData("C# 12 ships", "C#", true)]
    [InlineData("Microsoft SQL Server 2022", "SQL Server", true)]
    [InlineData("python-based tool", "Python", true)]
    [InlineData("the .NET.", ".NET", true)]
    [InlineData("x _Python", "Python", true)]
    [InlineData("", "Python", false)]
    [InlineData("attackers go after it", "Go", false)]
    [InlineData("a flaw in the Go toolchain", "Go", true)]
    [InlineData("Go modules", "go", true)]
    [InlineData("an r value", "R", false)]
    [InlineData("the c# of the chord", "C#", false)]
    [InlineData("a Cisco IOS flaw", "iOS", false)]
    [InlineData("the linux kernel", "Linux", true)]
    public void A_stack_term_must_be_named_as_a_whole_word(string source, string term, bool expected) =>
        Assert.Equal(expected, StackMatcher.NamesTerm(source, term));
}
