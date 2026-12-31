using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Features.Books.Components.BookCard;
using Tokama.Features.Books.Components.BookNext;
using Tokama.Features.Books.Components.BookOffer;
using Tokama.Features.Books.Components.BookSpend;
using Tokama.Features.Books.Components.BookTab;
using Tokama.Features.Books.Kindle;
using Tokama.Features.Books.Writing;
using Tokama.Shared.Ai;
using Tokama.Shared.Books;
using Tokama.Shared.Email;
using Tokama.Shared.Hosting;
using Tokama.Shared.Web.Slots;

namespace Tokama.Features.Books;

/// <summary>
/// The weekly book: its settings, its pieces, the writing, the e-book and the send to a Kindle. Owns <c>books</c> and the
/// <c>book_*</c> tables.
/// </summary>
public sealed class BooksFeature : IFeature
{
    public void AddServices(FeatureContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.Services.AddAi();
        context.Services.AddScoped<BookPieces>();
        context.Services.AddScoped<BookStore>();
        context.Services.AddScoped<BookShelf>();
        context.Services.AddScoped<KindleStore>();
        context.Services.AddScoped<BookRun>();
        context.Services.AddScoped<IReadyBooks, ReadyBooks>();
        context.Services.AddScoped<ISaveBooks, SaveBooks>();
        context.AddWorker<BookWorker>();
        context.Services.AddEmail();
        context.Services.AddScoped<KindleRunner>();
        context.AddWorker<KindleWorker>();

        context.Services.AddScoped<BookRetry>();
        context.Services.AddScoped<INextBook>(services => services.GetRequiredService<BookStore>());
        context.Services.AddScoped<BookCost>();
        context.AddSlot<BookTabViewComponent>(PageSlots.SavedTabs);
        context.AddSlot<BookOfferViewComponent>(PageSlots.TodayOffer);
        context.AddSlot<BookSpendViewComponent>(PageSlots.ApiKeySpend);
        context.Services.AddSingleton<RefusedKindleAddress>();
        context.AddSlot<BookNextViewComponent>(PageSlots.ScheduleNext);
        context.AddSlot<BookCardViewComponent>(PageSlots.ScheduleCards);
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet("/saved/books/{id:long}/epub", async (long id, BookShelf shelf, CancellationToken ct) =>
            await shelf.FileAsync(id, ct) is { } book
                ? Results.File(book.File, "application/epub+zip", book.Name)
                : Results.NotFound());
}
