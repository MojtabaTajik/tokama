# Save to Tokama (Chrome extension)

One click saves the page the reader is on, or a podcast episode on it, to their own Tokama. This folder is the whole
extension: plain JavaScript, no build step, no dependency at run time. What you read here is what runs, with one file
that cannot be read: `recognizer/tinyasr.wasm`, the speech recognizer, described under
[The speech recognizer](#the-speech-recognizer).

## Connecting

Tokama shows a **connection text** under Settings, Extension: its address, `#` and a code that works once, for 15
minutes. The person pastes it into the extension's options page. Chrome then asks whether the extension may reach that
one address (scheme, host and port), and the extension trades the code for one of its own.

A Tokama with a new address: right-click the icon, **Options**, **Disconnect**, then paste a new text. When nothing
answers at the old address, the popup offers **Tokama has a new address**, which opens the options page.

**Over plain `http` the code and the text of a saved page can be read by others on the same network.** That is accepted
for a home network. Over the internet, use `https`.

**The same away from home.** In another network, another device can have the same private address as your Tokama. When
you then save, it gets the code and the page. The code can only add saves, undo recent ones and disconnect itself; it
can't read what you saved. With `https` that device gets nothing.

## What leaves the browser

To the address in the connection text, at these moments:

- **On Connect, and each time the options page opens with a connection:** the code, and the names of the browser and of
  the operating system, for example `Microsoft Edge` and `macOS`. The same when the popup opens after Tokama or the
  extension was too old, to see whether an update fixed it. The extension adds no version and nothing else about the
  device. The browser sends its usual request headers, its user agent among them. After connecting again to the same
  address, the earlier code is sent once more, to remove its own row.
- **On the click on Save:** the page's address, its title, its readable text (at most 100,000 characters) and the word
  `page`, with the code. On a YouTube video it sends the transcript with the second where each part starts, and the word
  `video`, in place of the page's text. No cookies, no HTML, no images, no history, no list of tabs.

- **On Save for an episode:** the page's address, the sound's address, the episode's name, its length and the page's
  feed addresses, with the code. Tokama answers whether it has the episode or a transcript of it. If not, the browser
  loads the sound, turns it into text **on this computer**, and sends that text with the same facts. The sound itself is
  never sent to Tokama or to anybody else.

Two other places are asked for something, and get nothing about the reader beyond what any request shows:

- **The sound's own site**, for the sound, as when the reader plays it: no cookies, no referrer. Where the site does not
  let the extension read it, Chrome asks the reader first, once for each site.
- **Hugging Face**, for the listening model, once for each group of languages (see below).

A normal opening of the popup sends nothing. It does read the page in the tab, to find the sounds on it.

## Podcast episodes

The popup lists the sounds it finds: audio players, the page's own data for search engines, and links to `.mp3` and
`.m4a` files. **Save** on one of them starts `background.js`, which keeps the list of episodes and the sign on the icon,
and `offscreen.js`, a document without a window that does the work. So the popup can be closed and the tab too. The work
needs the browser to stay open; the text is kept from the moment it is finished until Tokama has it.

Only MP3 files are transcribed, up to 6 hours and 300 MB, in English, Spanish, Italian, Portuguese, French and German. A
finished text that Tokama doesn't take stays until **Try again** succeeds or the reader presses **Discard**.

## The speech recognizer

`recognizer/tinyasr.wasm` is [TinyASR](https://github.com/dkaraush/tinyasr) (Apache-2.0), built from commit
`1aeee83863b9fd795a8b994965d379735dfdab67` by `.github/scripts/build-recognizer.sh` with Rust 1.101.0. The script gives
the same bytes from an empty folder, SHA-256:

    b3771dea8ef92f42b11128c82bcc7b5ac24fb479bd389dccaf34a27d293d9496

It computes and nothing else: it cannot reach the network, the page or a file, and `engine.js` gives it one function,
the clock. A test fails when the file is not the one named here. The policy in `manifest.json` allows WebAssembly from
the extension's own files (`wasm-unsafe-eval`), and no script from anywhere else.

Its **model** is data, not code: files that TinyASR's authors publish on Hugging Face, fetched when an
episode first needs them: about 6 MB for every language, and one file for each group of languages, about 35 MB for
English, 32 MB for Spanish, Italian and Portuguese, and 32 MB for French and German. Each is checked against the size
and SHA-256 in `recognizer/models.js` and kept in the extension's storage. Chrome may delete it when the disk is full; it
is then fetched again.

## Files

- `manifest.json`: the permissions are `activeTab`, `offscreen`, `scripting` and `storage`. No website is granted at install:
  `optional_host_permissions` lists what may be asked for: Connect asks for one address, and an episode for the site of
  its sound. A test fails when something is added.
- `popup.*`, `options.*`, `tokama.js`: the popup, the options page and what they share.
- `extract.js`: reads the page, after the click.
- `youtube.js`: reads the transcript of a YouTube video, after the click. Its `YOUTUBE` object holds the selectors, the
  part that needs upkeep. Ported from Implighter (MIT, the notice is in the file).
- `sounds.js`: finds the sounds of the page, when the popup opens.
- `popup-episodes.js`: the popup's part for episodes.
- `background.js`, `offscreen.*`, `recognizer/`: save an episode, see above.
- `base.css`: a copy of the site's tokens and shared rules; `paper/`, `fonts/` and their licences are the site's.
- `icons/`: rendered from the art of `docs/design/AppIcon.dc.html`.

## Updating an extension that was loaded from a folder

Put the new files **into the same folder** and click the round arrow on the extension's card in `chrome://extensions`.
The connection stays. From another folder Chrome sees a new extension, which has no connection and no permission.

## Changing what the extension and Tokama say to each other

The two are updated apart from each other: an old extension talks to a new Tokama, and the other way round.

- Only add: a new route, a new field of a request that may be absent, a new field of an answer. Each side ignores what it
  does not know.
- Every answer under `/api` names a level in `Tokama-Api`. It goes up only for a breaking change.
- **Breaking** is whatever makes a released extension do something else than before:
  - a field that goes, gets another name or another type, or a request field that becomes required;
  - another status for the same case (the popup chooses its view by it);
  - another word in `state`;
  - another form of the code (the extension accepts only `tks_` and 43 characters) or of the connection text;
  - a lower limit: of a request's size, of the text, or of requests a minute.
- `POST` and `DELETE /api/saves/connection` never get a breaking change: they are how an old extension learns the level.

**What each released version sends** is in `tests/Tokama.Tests/Features/Saves/Fixtures/extension/<version>.json`, and a
test replays every file against the server. A file is never edited.

- **A new version adds a file.** Copy the newest one, name it after the `version` in `manifest.json`, and change what the
  extension now sends. `ExtensionRecordedTests` drives the extension of this folder against the real host and fails until
  the file of the manifest's version matches it request for request. The expected statuses and answers are written by
  hand: they are what this version of the extension needs.
- **When the level goes up:** change `ApiLevel.Current` (`src/Tokama/Shared/Web/ApiLevel.cs`) and `LEVEL` in `tokama.js`
  together. An extension accepts its own level and the one before, so a newer extension may still work with an older
  Tokama, but every released one stops at a newer Tokama. In the same pull request, delete the files of the versions
  that stop, and add the new version's file.
- **Release the extension first.** Publish it, wait until the store has it, and only then release the Tokama with the new
  level. A newer extension works with the older Tokama meanwhile. The other way round, everybody with the store's
  extension is stopped until Google has approved the new one.

## Third-party code

`vendor/Readability.js` is Mozilla Readability **0.6.0**, unchanged, Apache-2.0 (`vendor/Readability-LICENSE.md`).
Source: <https://registry.npmjs.org/@mozilla/readability/-/readability-0.6.0.tgz>
(<https://github.com/mozilla/readability>). Updating it is a reviewed pull request.

`recognizer/tinyasr.wasm` is TinyASR, Apache-2.0 (`recognizer/TinyASR-LICENSE.txt`), with parts of Rust's standard
library (MIT or Apache-2.0).

## Check by hand before a release

Chrome's own windows can't be automated, so these lists are their test. Open `chrome://extensions`, turn on Developer
mode, choose **Load unpacked** and pick this folder. A connection text comes from Settings, Extension in your Tokama.

### Only a real Chrome shows this (five minutes)

With a Tokama over plain `http` in the home network:

1. Click the icon, then **Connect**, paste a text and press **Connect**. You should see Chrome ask whether the extension
   may reach your Tokama's address. Note its words, and whether it names the port.
2. Press **Deny**. The page says Chrome didn't allow it. Press **Connect** and close the question with Esc: the same.
   Press **Connect** again and **Allow**: the page says this browser is connected, and names the address.
3. Open an article, click the icon and press **Save this page**. You should see **Saved** with the article's title, and
   Chrome asks nothing more. The article is on the Saved page.
4. On `chrome://extensions`, under **Details**, take the site access away. Click the icon: it says Chrome no longer lets
   the extension reach your Tokama. Press **Allow again**, and note whether the window closes and whether Chrome asks.
   Click the icon again: it offers **Save this page**.
5. On the options page press **Disconnect**, then connect with a new text. You should end connected. Note whether Chrome
   asks again.

Then over `https`: connect and save once (1 and 3).

A look-alike name, without any server: paste `https://tokаma.example/#tks_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa` (the first "a" of "tokama" there is
a Cyrillic letter) and press **Connect**. Chrome's question should name `xn--tokma-6ve.example`, not "tokama". Press **Deny**.

### Episodes (ten minutes, before a release that changes them)

Use a separate Chrome profile: the first episode downloads the model.

1. On a podcast's page, click the icon and press **Save this episode**. Close the popup. The icon shows `…`, then a
   percentage, then ✓. The episode is on the Saved page.
2. Find a podcast whose sound host does not let other pages read it. The popup says which site Chrome will ask about;
   press **Continue**. Note Chrome's words. Press **Allow**: transcribing starts, also if the popup closed.
3. The same on another such site, and press **Deny**: the popup says Chrome didn't allow it and offers **Ask again**.
4. While one is transcribing, close the lid for a minute and open it: the percentage goes on.

### For later, once is enough

1. Paste a used text in a second browser: it is refused.
2. **Undo** after a save: **Removed**, and it is gone from the Saved page.
3. Save a page with almost no text: **Saved as a link**.
4. Try a `chrome://` page and a PDF: **This page can't be saved**.
5. Remove the browser under Settings, Extension, then save: **This browser isn't connected any more**.
6. Raise the version in `manifest.json`, click the round arrow on the extension's card: the connection stays.
7. Look at the popup and the options page with the system in light and in dark mode.
8. On YouTube, save a video, click another one in the same tab and save it: each save has its own transcript. Do it once
   with the transcript panel closed and once with it open.
9. A YouTube video with a transcript, signed out and signed in: the transcript panel opens for a moment and closes again,
   then **Saved**. On the Saved page the row is a video, not an article. If no panel opened, the video was read as an
   ordinary page.
10. A YouTube video without one: **This video has no transcript**, then **Save the link only**.
11. Signed in to YouTube, in the developer tools of a video with its transcript open: the segments are
    `transcript-segment-view-model`. If they are, the other lines of `YOUTUBE.markup` in `youtube.js` go.
