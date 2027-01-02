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
    [InlineData("plan c for the release", "C", false)]
    [InlineData("a buffer overflow in C code", "C", true)]
    [InlineData("a php flaw", "PHP", true)]
    [InlineData("leaked aws keys", "AWS", true)]
    [InlineData("a gcp outage", "GCP", true)]
    [InlineData("a Cisco IOS flaw", "iOS", true)]
    [InlineData("new in c#", "C#", true)]
    [InlineData("the linux kernel", "Linux", true)]
    public void A_stack_term_must_be_named_as_a_whole_word(string source, string term, bool expected) =>
        Assert.Equal(expected, StackMatcher.NamesTerm(source, term));
}
