using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data.Entities;

namespace Tokama.Shared.Data;

/// <summary>
/// The one database context. Entities live in <c>Shared/Data/Entities</c>; their
/// <see cref="IEntityTypeConfiguration{TEntity}"/> classes are picked up from this assembly. Every enum property is
/// stored as lowercase snake_case text. JSON columns are EF complex collections with <c>ToJson()</c>.
/// </summary>
public sealed class TokamaDbContext(DbContextOptions<TokamaDbContext> options)
    : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();

    public DbSet<Feed> Feeds => Set<Feed>();

    public DbSet<AllowedHomeHost> AllowedHomeHosts => Set<AllowedHomeHost>();

    public DbSet<FeedIcon> FeedIcons => Set<FeedIcon>();

    public DbSet<ItemPage> ItemPages => Set<ItemPage>();

    public DbSet<Item> Items => Set<Item>();

    public DbSet<Subscription> Subscriptions => Set<Subscription>();

    public DbSet<Interest> Interests => Set<Interest>();

    public DbSet<InterestAnswer> InterestAnswers => Set<InterestAnswer>();

    public DbSet<Schedule> Schedules => Set<Schedule>();

    public DbSet<Quiz> Quizzes => Set<Quiz>();

    public DbSet<QuizArticle> QuizArticles => Set<QuizArticle>();

    public DbSet<InterestTry> InterestTries => Set<InterestTry>();

    /// <summary>Owner: Interests.</summary>
    public DbSet<InterestSuggestion> InterestSuggestions => Set<InterestSuggestion>();

    public DbSet<Digest> Digests => Set<Digest>();

    public DbSet<Pick> Picks => Set<Pick>();

    public DbSet<DigestItem> DigestItems => Set<DigestItem>();

    public DbSet<DigestRejection> DigestRejections => Set<DigestRejection>();

    public DbSet<PickState> PickStates => Set<PickState>();

    public DbSet<MissedPick> MissedPicks => Set<MissedPick>();

    public DbSet<FeedbackEvent> FeedbackEvents => Set<FeedbackEvent>();

    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();

    public DbSet<UpdateState> UpdateStates => Set<UpdateState>();

    public DbSet<Release> Releases => Set<Release>();

    public DbSet<Notification> Notifications => Set<Notification>();

    public DbSet<NotificationSetting> NotificationSettings => Set<NotificationSetting>();

    public DbSet<MailAccount> MailAccounts => Set<MailAccount>();

    public DbSet<PushKey> PushKeys => Set<PushKey>();

    public DbSet<PushDevice> PushDevices => Set<PushDevice>();

    public DbSet<Save> Saves => Set<Save>();

    public DbSet<SaveText> SaveTexts => Set<SaveText>();

    public DbSet<SaveDigestNote> SaveDigestNotes => Set<SaveDigestNote>();

    public DbSet<SaveNoteCall> SaveNoteCalls => Set<SaveNoteCall>();

    public DbSet<ExtensionToken> ExtensionTokens => Set<ExtensionToken>();

    public DbSet<ChosenTag> ChosenTags => Set<ChosenTag>();

    public DbSet<BookSend> BookSends => Set<BookSend>();

    public DbSet<BookSettings> BookSettings => Set<BookSettings>();

    public DbSet<Book> Books => Set<Book>();

    public DbSet<BookSource> BookSources => Set<BookSource>();

    public DbSet<BookExclusion> BookExclusions => Set<BookExclusion>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);

        // Both: the first is for the columns, the second for a value of the type that stands alone in a query.
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<MicrosecondsConverter>();
        configurationBuilder.DefaultTypeMapping<DateTimeOffset>().HasConversion<MicrosecondsConverter>();
        configurationBuilder.Properties<TimeSpan>().HaveConversion<SpanConverter>();
        configurationBuilder.DefaultTypeMapping<TimeSpan>().HasConversion<SpanConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(TokamaDbContext).Assembly);

        foreach (var property in modelBuilder.Model.GetEntityTypes().SelectMany(e => e.GetProperties()))
        {
            var enumType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
            if (enumType.IsEnum)
            {
                property.SetValueConverter(SnakeCaseEnumConverter.Create(enumType));
            }
        }
    }
}
