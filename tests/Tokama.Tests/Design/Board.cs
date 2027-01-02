using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Design;

/// <summary>One file in <c>docs/design/screens</c>: a page, and what is done on it first.</summary>
/// <param name="Name">The file name without <c>.html</c>.</param>
/// <param name="Shows">Something only the wanted state has. Every board with a <paramref name="Do"/> names one.</param>
internal sealed record Board(string Name, string Title, string Path, Func<IPage, Task>? Do = null, string? Shows = null)
{
    /// <summary>What the page answers with. An error page is only a board when it is meant to be one.</summary>
    public int Status { get; init; } = 200;

    /// <summary>A script that runs before the page's own, for what the headless browser has no say in.</summary>
    public string? Init { get; init; }
}

/// <summary>Boards that start from the same rows. A press that changes a row belongs in a scene of its own, or last.</summary>
/// <param name="Heading">The section of the index page.</param>
internal sealed record Scene(string Heading, Func<TestDb, Task> Seed, params Board[] Boards)
{
    public bool SignedOut { get; init; }

    public Action<IServiceCollection>? Services { get; init; }

    /// <summary>
    /// For a scene whose presses leave something in the host's memory, such as a count of password tries, or send a
    /// request after the page closes ("Worth it" waits a second in feedback.js): a writer that is still open makes the
    /// next scene's copy fail with "database is locked". A signed-out scene and one with <see cref="Services"/> or
    /// <see cref="Started"/> have a host of their own without it.
    /// </summary>
    public bool OwnHost { get; init; }

    /// <summary>For what lives in the host's memory rather than in a row.</summary>
    public Func<IServiceProvider, TestDb, Task>? Started { get; init; }
}
