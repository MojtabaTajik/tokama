using System.Reflection;
using ArchUnitNET.Loader;
using Tokama.Shared.Ai;
using Tokama.Shared.Hosting;
using Tokama.Shared.Secrets;
using static ArchUnitNET.Fluent.ArchRuleDefinition;

namespace Tokama.Tests.Architecture;

/// <summary>
/// Who may get a secret in clear text. One process serves the pages, reads untrusted feeds and runs the workers, so no
/// host keeps the decryption away from the rest: these lists do. A new name here needs a security review.
/// </summary>
public sealed class SecretUseTests
{
    private const BindingFlags _all =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    [global::Xunit.Fact]
    public void Only_the_model_runs_and_the_key_check_ask_for_a_users_API_key() =>
        global::Xunit.Assert.Equal(
            [
                "Tokama.Features.ApiKeys.StoredKeyCheck",   // "Check again": one test request, only the outcome leaves it
                "Tokama.Features.Books.Writing.BookRun",
                "Tokama.Features.Digests.Run.DigestRun",
                "Tokama.Features.Digests.Trial.TrialRanking",
                "Tokama.Features.Interests.Suggest.SuggestRun",
                "Tokama.Features.Saves.DigestNote.SaveNoteRun",
            ],
            Callers(method => method.Name == nameof(IApiKeySource.GetAsync) && typeof(IApiKeySource).IsAssignableFrom(method.DeclaringType)));

    private static readonly ArchUnitNET.Domain.Architecture _arch = new ArchLoader().LoadAssemblies(typeof(TokamaHost).Assembly).Build();

    // Also to hold it: a slice that has the protector is one line away from reading.
    [global::Xunit.Fact]
    public void Only_these_types_use_the_secret_protector() =>
        global::Xunit.Assert.Equal(
            [
                "Tokama.Features.ApiKeys.ApiKeySource",
                "Tokama.Features.ApiKeys.IndexModel",
                "Tokama.Features.Notifications.MailAccountStore",
                "Tokama.Features.Notifications.Push.PushKeys",
                "Tokama.Shared.Email.SmtpEmailSender",
                "Tokama.Shared.Hosting.TokamaHost",
                "Tokama.Shared.Secrets.SecretProtector",
            ],
            Types().That().DependOnAny(typeof(ISecretProtector)).GetObjects(_arch)
                .Select(type => type.FullName.Split('+')[0])
                .Distinct()
                .Order(StringComparer.Ordinal));

    [global::Xunit.Fact]
    public void Only_the_API_key_source_the_mail_sender_and_the_push_keys_read_a_stored_secret() =>
        global::Xunit.Assert.Equal(
            ["Tokama.Features.ApiKeys.ApiKeySource", "Tokama.Features.Notifications.Push.PushKeys", "Tokama.Shared.Email.SmtpEmailSender"],
            Callers(method => method.Name == nameof(ISecretProtector.Unprotect)
                && typeof(ISecretProtector).IsAssignableFrom(method.DeclaringType)));

    // A run that hands its ResolvedApiKey on would give the key to a type that asked for none.
    [global::Xunit.Fact]
    public void Only_the_model_calls_and_the_key_check_read_the_key_itself() =>
        global::Xunit.Assert.Equal(
            [
                "Tokama.Features.ApiKeys.StoredKeyCheck",   // "Check again": one test request, only the outcome leaves it
                "Tokama.Features.Books.Writing.BookRun",
                "Tokama.Features.Digests.Run.ProviderCall",
                "Tokama.Features.Interests.Suggest.SuggestRun",
                "Tokama.Features.Saves.DigestNote.SaveNoteRun",
            ],
            Callers(method => method.Name == "get_" + nameof(ResolvedApiKey.Key) && method.DeclaringType == typeof(ResolvedApiKey)));

    // Or a slice could make the protector of a stored secret itself.
    [global::Xunit.Fact]
    public void Only_the_listed_types_make_a_data_protector() =>
        global::Xunit.Assert.Equal(
            ["Tokama.Features.Feeds.UndoTokens", "Tokama.Shared.Auth.KnownBrowserCookie", "Tokama.Shared.Secrets.SecretProtector"],
            Callers(method => method.Name is "CreateProtector" or "GetDataProtector"));

    /// <summary>
    /// The top-level types of the library with a call, or a method group, that matches. Lambdas and state machines
    /// count as the type they are written in.
    /// </summary>
    private static string[] Callers(Func<MethodBase, bool> matches) =>
        [.. typeof(TokamaHost).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods(_all).Cast<MethodBase>().Concat(type.GetConstructors(_all)))
            .Where(method => FeatureMiddlewareTests.IlWalker.Walk(method).Any(call => matches(call.Callee)))
            .Select(method => Outermost(method.DeclaringType!).FullName!)
            .Distinct()
            .Order(StringComparer.Ordinal)];

    private static System.Type Outermost(System.Type type) => type.DeclaringType is { } outer ? Outermost(outer) : type;
}
