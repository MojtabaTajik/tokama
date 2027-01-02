# Decisions

What holds when Tokama is first published. A change of mind gets a new entry that says so.

## You run it yourself

Tokama is an open source app that you host. There is no hosted version to sign up for.

## One person per installation

No sign-up, no accounts for other people, one password. No table and no query names a user: what is in the database is
the one person's. Rejected: keeping one fixed user row, which would stay in every query and test for good.

What keeps others out, now that no query filters by a user:

- Every page and endpoint needs a sign-in. The few that don't are listed in a test.
- A page slot shows nothing to a signed-out visitor unless its component asks for that by name.
- A session holds a random stamp that changes when the password changes, on a reset and on "Sign out everywhere".
- Where two requests could pass the same limit, they lock the one account row before they count.

The tests that refused a user or profile id in a request went with the ids. The tests that refuse an endpoint which accepts
fields of any name stay.

## SQLite

The database is a file in the app's data folder, so there is no database server to run.

## MIT

Anyone may use, change and pass on the code, in closed products too, as long as the copyright and license text stay with it.
The name, the logo and the mascot are not covered.
Rejected: AGPL-3.0, which makes whoever offers a changed version over a network share the changes.

## No admin area

One person needs no operator's panel. A problem with a feed or a digest shows on the Feeds or Today page.

## Code checks every pick

The model ranks. Code accepts a pick only when the item, the topic and the quoted evidence are real. A model can be
wrong, and feed text can try to steer it.

## A security pick that names none of your software

Your vulnerability interest is for what touches the software in your "Production stack" line. Code checks that by words,
and words miss: an article about "the kernel" concerns a Linux user and may never say Linux. A word in another article on
the same story counts too. Beyond that, up to two picks of a
digest may name none of the words. They share these two places with the "exceptional" picks, so no more unchecked picks
get in than those two. A pick of either kind that finds both places taken is refused, and the model is not asked again
only for such picks, because each further call costs money. A pick refused for any other reason is still sent back.

## The model has no tools

It gets text and returns text. It can't fetch, send or change anything, even when a feed carries instructions that ask
it to.

## Contributions are signed off

Code from others is welcome with a `Signed-off-by` line on each commit. There is no contributor agreement, so
contributors keep their rights and a later license change would need their agreement.

## One Schedule page for the digest and the weekly book

When something arrives is set on one page, with one time zone for both. Rejected: a page each, because two pages for the
same question confused.

## The answers of "Check my picks" steer nothing by themselves

A quiz on the Interests page asks about 20 articles of the last 30 days' digests, picked and left out, without saying
which is which, and compares the answers with what the digests did. The check itself makes no AI call.

The answers stay with the quiz: they are not ratings and they don't mark a miss. They check the picks; if they also
steered them, the next check would measure itself. No digest and no try gets them. Only a press of "Suggest changes"
sends them to the model, and nothing changes without the reader accepting a change and saving. Only the newest quiz is
kept, with its own copy of each article, so pruning can't empty it.

Rejected: taking "picked" from the model's score, which is not what the reader was shown.

## A page of paper

A change of mind about the look. The first one was a cool blue-grey with a bright blue, an orange highlight and a rank
beside every pick. Now every screen is a quiet pale page (or a deep navy one) with the grain of paper, one typeface and
hairlines; the grounds are in the blue family of the logo, not beige. Colour is left for what means something: the one
main button, the page and the tab you are on, the topic of a pick, urgent, an error, a newer version.

- The pages of the app stand in a side bar; on a phone they are a tab bar, with a name under each icon.
- The pages are wide enough for the cards and lists to use a desktop window; running text keeps a shorter line.
- The picks are cards: the first one across the page, the others two in a row, or three on a very wide window. A card
  says what an article is about, and its title opens the article. Why it was picked, the quotes and the rest open in a
  panel beside it, from "Why this pick", so a page of picks can be read at a glance. A click beside its links and
  buttons does nothing. Without scripts the reason stands on the card. The order still is the ranking; the number is
  gone.
- The grain is one small picture per theme that repeats, under a veil of the page's own colour, so text stays as readable as
  on a plain ground. Nothing else imitates paper: no page edges, no turning pages, no serif headline.

Rejected: one row per pick that folds open, which shows little until it is opened; a plain reading list; and a list with a
page beside it.

## Trying changed interests saves nothing

"Try it" ranks the 20 articles of the last check with the form's list and, once, with the saved one, and compares both
with the reader's answers. It leaves out recent picks and feedback, so that the two runs differ in the list only. Runs
live in their own table: nothing of a try becomes a digest, a pick or a saved list. A difference of up to two articles
counts as about the same, until it is measured how much one list varies between runs. At most 10 tries in 24 hours,
and a run is never made twice, so that a restart can't pay for it again.

## The book's cover is drawn when the file is made

A weekly book's cover carries its title and date over its photo, so the books on an e-reader can be told apart. It is
drawn each time the EPUB is built, for a download or a send, with SkiaSharp and Inter. Nothing is stored: the book's row
already has what is needed, and an older book gets the new cover the next time.

- Inter has no Arabic, Persian, Hebrew or East Asian letters and no emoji. A title that needs a letter Inter lacks gives
  its place to the date; a missing emoji is only left out. Extra fonts and right-to-left layout are not worth it while the
  titles are nearly always in English.
- Nothing shapes the text, so letters are not kerned.
- A cover that can't be drawn leaves the plain photo. A cover never stops a book.
- SkiaSharp brings a native library of about 13 MB. The image is built for one processor at a time, so that it holds only
  that one.

Rejected: an SVG or HTML cover, which an e-reader's library may not show; a managed image library, which needs a key at
build time; and our own JPEG encoder.

## An archived save stays out of the next book

Archiving says the reader is done with a page, so a book is not written from it, and "Move back" brings it in again
while it is still young enough. An archived save's address stays taken, however old it is and also as a link without a
text: the same page as a pick does not come in instead. A save archived after a book's first try stays in that book, so
a retry or a restart writes what was chosen.

Rejected: taking the page out of a book that is already being made, and storing each book's chosen pieces.

## A save says which book it went into

A save's card in Saved and Archive links to the weekly book that used it, so a reader can find where a page went.
"Only listed" means the book wrote nothing from the page: it is in no paragraph and no quote. That is read from the
book's stored text, so it is right for older books too and needs no new column. The link names the book, not a page of
the list, because later books move it on. Books gives Saves the words and the link through `ISaveBooks`.

## Archiving asks only when the next book would lose the page

The card asks before it archives a page that is on "Next book" and still there on the book's day. Every other page is
archived at once, also one that a book being written has already taken. It is a question in the card, sent and answered
without a script. The words name the day only when it is less than a week away, because a weekday further off would
read as the nearer one.

Rejected: a hint text on every list, and a dialog that needs a script.

## Suggested changes are checked, shown whole and never saved

"Suggest changes" asks the model for up to 5 changes to the saved list, from the check's articles and what the reader
said about them. The answer was made from text that strangers wrote, and an accepted change becomes part of the list
that every digest trusts. So the code takes only changes to one topic that the answers bear out, moves a priority one
step itself, drops whatever it would have to repair, and the page shows every word that would enter the list. Accept
puts a change into the form; Save stays the only way into the list. At most 5 calls in 24 hours, never made twice.

The same 20 articles can't prove the changes: a try on them looks better than it is, and the page says so.

Rejected: rewriting the whole list, which hides what changed, and saving on Accept.

## Design boards are written from the app

Boards drawn by hand fell behind: after a new look, none showed what a reader sees. The boards in `design/screens` are
now written from the running app and the extension with made-up rows, and a test fails when one is out of date. They
are plain HTML, so a built screen is changed in the code, not on a board. A new idea is still drawn first, and its
drawing is deleted when the screen is built.

Rejected: screenshots, which need one file for each width and theme and whose differences can't be read in a review;
and checking only some boards, which lets the others fall behind.

## Tokama sends push notifications itself

A notification that a digest is ready goes from Tokama to the push service of the browser's maker, encrypted for that
one browser. It needs no account and no extra service. The page that turns it on is the one for email.

Its service worker only shows the notification and opens Today. It answers no request and keeps no copy, so no page can
be old because of it.

## The interests list decides, everything else is a light hint

The AI may learn more about the reader than the list: what they rated, what they said should have been picked, what
they saved and, only for "Suggest changes", their answers in "Check my picks". What somebody reads is not private data
in an app they run for themselves, so this asks for no notice and no consent. For the quality of the choice, the list
alone says what the reader wants. Ratings and saves only raise a close match a little, and never justify a pick or a
claim about the reader by itself. The note on a saved page uses the list for its verdict only, and a book for what it
stresses and in which order: neither leaves a page out because no topic matches it.

## A podcast episode is saved from its words, and its sound is never fetched

A save can be an episode. Its text is a transcript: one that the extension sends, or one that the podcast's own feed
offers. Tokama reads up to 3 feeds that the page links, and one transcript, in 10 seconds at most. The sound's address
names the episode, so one page can hold several, and Tokama never requests it. The feed's entry is found by that
address. By the page's address it counts only when one entry has it and the entry has the episode's name, as wrong words
under a title are worse than none.

Transcripts are often automatic and do not say who speaks, so the prompts ask for paraphrase and the pages say that
there can be mistakes. A transcript is kept up to 150,000 characters, and the note and the book read all of it: a reader
expects the end of an episode to count as much as its start. Only a chapter of the book that would be too large to send,
from several long episodes or in a script outside ASCII, is cut.

Rejected: turning sound into text on the server, which would have to download the sound and work on it for minutes; that
belongs in the extension, on the reader's computer. And a match by title alone, which picks the wrong episode of a show
that repeats its names.

## One story is one pick, and the model finds it

Feeds report one event under different titles. The model that ranks the articles sees them all, so it first lists which
ones report the same event, and Tokama keeps one pick for each and names the other sources. Code only checks that list:
a doubtful group is ignored, because two stories shown as one is worse than one story shown twice. Every article of a
group stays one click away with its title, so a wrong group can be noticed.

Measured on two days of made-up articles, two runs each: before, 9 pairs of different stories were put together; after,
none, and 95 of 98 pairs that belong together were found.

Rejected: embeddings. They measure how alike two texts are, and two flaws in one product read very much alike. They
would also need a second model or a second provider.
