# Tokama

**Your personal reading curator.**

Tokama reads your feeds and ranks what is new against a plain-text list of what you care about. On your schedule it
puts the picks on one page. Every pick says why it was chosen and quotes the item, and code checks that the quote is
really there.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="site/img/today-dark.webp">
  <img src="site/img/today-light.webp" width="1440" alt="Tokama's Today page: the day, tabs by topic, and the picks as cards, each with its topic, a summary and its source.">
</picture>

The Today page. The reader and the articles are made up.

## Install

With Docker and Docker Compose, in the folder where you want Tokama to live:

```sh
curl -fsSL https://tokama.ai/install.sh | sh
```

**Don't run this on a server that the internet can reach:** use the
[steps by hand](docs/install.md#the-same-by-hand) there.

The ready image is `ghcr.io/mojtabatajik/tokama`. The [install guide](docs/install.md) also covers https, updates
and backups.

## What it does

- Feeds: add them one by one, or import and export OPML. A set of starter topics comes with the app.
- Your interests as plain text that you can edit.
- A digest on the days and times you choose, with feedback buttons on the picks.
- A weekly e-book made from your saved pages and the picks you marked as worth it, to download or send to a Kindle.
  In a thin week other picks fill it up.
- A notification on your phone or computer when a digest is ready, or an email through your own mail server.

You bring your own Claude API key. To get one:

1. Sign in or make an account at [platform.claude.com](https://platform.claude.com/).
2. Add credit. A new account has no free credit. In [Billing](https://platform.claude.com/spending/billing), choose "Buy credits". The minimum is
   $5 and you can use it at once.
3. In [API keys](https://platform.claude.com/keys/api-keys), choose "Create key" for one workspace. Set the expiry to "Never", so your digests
   don't stop suddenly. You can't change it later.
4. Copy the key and paste it into Tokama. Anthropic shows it only once.

Optional: set a [monthly spend limit](https://platform.claude.com/spending/spend-limits). With Max, Ultra or Team you can
[claim monthly API credits](https://platform.claude.com/docs/en/about-claude/api-credits-for-subscribers) instead of buying.
Tokama checks the key with one tiny test request, which costs next to nothing and holds nothing of yours.

To choose, summarize and write for you, Tokama sends articles, the pages you save, your interests, your ratings and
your answers in “Check my picks” to the AI provider whose key you entered. Your password, your mail account and your
other settings are never sent.

The app also asks GitHub for a newer version, once a day and after an update. It sends nothing about you, though GitHub
sees your network address, as any website does. You can switch this off under Settings, About.

A browser extension saves the page you are on to your own Tokama, and a podcast episode as text: the speech is
transcribed on your computer. It isn't in the Chrome Web Store yet: take
`save-to-tokama.zip` from the [latest release](https://github.com/MojtabaTajik/tokama/releases/latest) and follow the
steps that Tokama shows you. Its source is in `extension/`.

## How it is built

One person, one container, one data folder, with SQLite. The [decision log](docs/DECISIONS.md) has what is settled.

## Build and test

You need the .NET 10 SDK and PowerShell.

```sh
dotnet build
pwsh tests/Tokama.Tests/bin/Debug/net10.0/playwright.ps1 install chromium   # once
dotnet test
```

[CONTRIBUTING.md](CONTRIBUTING.md) has the details, and [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) explains how the
code is laid out.

Built with the help of AI coding agents; every change is reviewed and tested.

## License

Copyright 2026 Moji Tajik. [MIT License](LICENSE.md). The Tokama name, logo and mascot are not covered by the license.
Other people's code, fonts and pictures are listed in [THIRD-PARTY.md](THIRD-PARTY.md).
