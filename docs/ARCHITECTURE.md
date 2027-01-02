# Architecture

Tokama is an ASP.NET Core app (.NET 10, Razor Pages, EF Core on SQLite). One process serves the pages and runs the
background workers.

```
src/Tokama          the app as a library: Features/<Name>/ and Shared/
src/Tokama.Web      the host: Program.cs lists the features and nothing else
tests/Tokama.Tests  the tests
extension           the browser extension, plain JavaScript without a build step
```

Tokama is for one person. A request is signed in or not; nothing asks who, and no table has a column for a user. A
test fails on a `user_id` or `profile_id` column.

## The data folder

Everything Tokama keeps is in one folder, `/data` in the container; the database is the file `tokama.db` in it. It must
be on a local disk or in a Docker volume, never on a network folder: SQLite needs locks that network folders don't give.
Only one Tokama uses a folder at a time.

An update changes the database when the app starts, and keeps a copy of the file as it was before. If the update fails,
nothing is changed: go back to the version you had before.

## Slices

Each folder under `Features/` is a slice. It owns its pages, endpoints, request types, validation and queries.

- Its one entry point is `<Name>Feature : IFeature`, listed in `src/Tokama.Web/Program.cs`.
- `<Name>:Enabled=false` turns it off: services, workers, endpoints and pages.
- A slice never uses another slice. `Shared/` never uses a slice. What one slice needs from another is an interface in
  `Shared/`.
- Code moves to `Shared/` only when a second slice needs it.
- Entities live in `Shared/Data/Entities`. Each table has one slice that writes it; any slice may read it.

Tests in `tests/Tokama.Tests/Architecture` fail when these rules are broken.

A few more that the build enforces: `TimeProvider` is the only clock, only `Shared/` code on a short list may open a
network connection, and there is no `new HttpClient`.

### Add a feature

1. Create `src/Tokama/Features/<Name>/<Name>Feature.cs`. The namespace ends in `<Name>`.
2. Add `new <Name>Feature()` on its own line in `Program.cs`.
3. Give every page an explicit `@page "/route"`.
4. Bind settings with `context.AddOptions<T>()`; the section is the feature's name.
5. Register background workers with `context.AddWorker<T>()`. They derive from `LoopWorker` and claim rows with
   `WorkClaimer`, so a row is never worked on twice at a time.
6. Put entities in `Shared/Data/Entities` and add a migration (`dotnet tool restore` once, for `dotnet ef`):
   `dotnet ef migrations add <Name> --project src/Tokama --startup-project src/Tokama.Web --output-dir Shared/Data/Migrations`
7. Put tests in `tests/Tokama.Tests/Features/<Name>/`.

### Remove a feature

Delete its folders, its line in `Program.cs` and the entities no other slice reads, then add a migration.

### Put something on another slice's page

Don't edit that page. Write a view component in your slice and register it in a named slot with
`context.AddSlot<T>(slot)`, where the slot is a constant in `PageSlots`. It returns its view by absolute path, shows nothing when it has nothing to say, and
never throws.

## Styles

- All CSS is in `src/Tokama/Styles/`, laid out like the code. No `<style>`, no `style=` and no inline script.
- Colours, fonts, sizes and spacing are written only in `Styles/Shared/Tokens/`. Everything else uses `var(--…)`.
- A theme is one file in `Tokens/Themes/` and defines every colour.
- Class names are BEM, and the block is the folder's name in kebab-case.
- State is an attribute such as `aria-pressed` or `checked`, not a class. Scripts select by `data-*`.

`StyleRulesTests` fails on a broken rule. The boards in `docs/design/screens/` are written from the running app
([docs/design/README.md](design/README.md)), so a change to a style or a page changes them in the same commit.

## Tests

Few tests, each for a behaviour or a risk.

- A slice is tested from its edge: a request goes in, then the response and the database are checked. The database is a
  real SQLite file; there are no mocked repositories.
- Only outside services are faked, at their HTTP or network boundary.
- Tables of cases for pure logic where bugs hide: quote matching, parsing the interests, times across daylight saving,
  addresses.
- Browser tests (Playwright) where a page script holds state.

No tests for getters, mappings, private methods or whole pages of HTML. The one comparison of whole pages is
`BoardTests`, which keeps the design boards current.

## Build guards

A test can't report that it was removed, or that the build stopped running a rule. Three scripts in `.github/scripts/`
watch for that in CI:

- `check-build-files.sh` fails when a tracked file that can change the build (a `.props` or project file, for example)
  is not on its list.
- `check-banned-api.sh` adds a call to a banned API to each project and fails unless the build stops.
- `check-guard-tests.sh` fails unless every architecture test and every test of who may call what ran and passed.

The guard tests write `global::Xunit.Assert` and `[global::Xunit.Fact]` in full, so that no new file can give those
names another meaning. The third script fails on the short names.

When one fails, fix the cause. A new entry on a list needs a decision in an issue first and a security review. Never add
one only to make CI pass.

## Security rules to keep

The AI:

- The model gets no tools and never writes markup.
- Code checks every pick: the item was really among those sent, the topic is really in the list of interests, and each
  quote is found word for word in the item.
- Feed text, saved pages and model answers are untrusted. Escape what you show.
- Each AI provider has a fixed address. Never accept one from a user.

Requests:

- Every page and endpoint needs a sign-in unless it is marked anonymous and listed in the tests.
- Every `/api` endpoint that changes something and relies on the sign-in cookie calls `.RequireAntiforgery()`. The
  browser extension's endpoints take a token instead of the cookie.
- A slice reads a request through binding only: handler parameters, bound properties and typed bodies.
- A component in a page slot is shown to a signed-out visitor only when it is registered with `signedOutToo: true`.

The network and stored data:

- Fetch an address that a user or a feed gave only through `SafeHttpClient`. It blocks private addresses, unless the
  request carries the owner's permission for that one host and port, and it limits redirects, size and time. Its one
  POST, for push notifications, goes only to a public address over https and follows no redirect.
- The sign-in password is stored only as a hash. The AI key, the mail password and the private push key are stored
  encrypted, and are never sent to the browser.
- Don't log keys, passwords or the user's text.
- Responses are `no-store` unless the content is the same for everyone.
- The content security policy allows no inline script or style.
- The service worker for push notifications has no `fetch` handler and no cache, so it changes no request.

A change to sign-in, input handling, fetching, stored secrets, what is sent to the AI, the architecture tests or CI gets
a security review.
