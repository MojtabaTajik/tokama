# Install Tokama

Tokama runs in Docker: one container, one data folder, for one person. A ready image is at
`ghcr.io/mojtabatajik/tokama`. You can also [build it from the source](#build-from-the-source).

## What you need

- Docker with Compose, on an amd64 or arm64 machine.
- A local disk for your data. Tokama keeps it in `/data`, which must be a Docker volume (the default) or a folder on a
  local disk of a Linux machine. Never a network share (NFS, SMB) and never a Windows folder: the database is not safe
  there.
- On Windows, run the commands in WSL.
- An API key from Anthropic, on an account with credit. Tokama asks for it after the first start. See
  [Get an API key](#get-an-api-key).

## Get an API key

1. Sign in or make an account at [platform.claude.com](https://platform.claude.com/).
2. Add credit. A new account has no free credit. In [Billing](https://platform.claude.com/spending/billing), choose "Buy credits". The minimum is
   $5 and you can use it at once.
3. In [API keys](https://platform.claude.com/keys/api-keys), choose "Create key" for one workspace. Set the expiry to "Never", so your digests
   don't stop suddenly. You can't change it later.
4. Copy the key and paste it into Tokama. Anthropic shows it only once.

Optional: set a [monthly spend limit](https://platform.claude.com/spending/spend-limits). With Max, Ultra or Team you can
[claim monthly API credits](https://platform.claude.com/docs/en/about-claude/api-credits-for-subscribers) instead of buying.
Tokama checks the key with one tiny test request, which costs next to nothing and holds nothing of yours.

## Install with one command

**On a server that the internet can reach,** do not run the script: use [the steps by hand](#the-same-by-hand), and read
[On a server that the internet can reach](#on-a-server-that-the-internet-can-reach) before `docker compose up -d`.

In the folder where you want Tokama to live:

```sh
curl -fsSL https://tokama.ai/install.sh | sh
```

The script checks that Docker and Docker Compose are there, makes the folder `tokama`, downloads `compose.yaml` into it
and starts it. It asks for another port when 8080 is taken, and says where to open Tokama. It installs nothing besides
Tokama, never uses `sudo`, and changes nothing that is there already. On a machine that still has Tokama's data, it
stops and shows the commands that start Tokama with that data.

When it is done, open Tokama at the address it shows and **choose your password at once.** Until you do, anyone who can
open the page can choose it.

To read it first, run what you have read:

```sh
curl -fsSLO https://tokama.ai/install.sh
less install.sh
sh install.sh
```

Each release also has the script.

## The same by hand

**On a server that the internet can reach,** [change the port line](#on-a-server-that-the-internet-can-reach) before the
last command.

```sh
mkdir tokama && cd tokama
curl -fsSLO https://github.com/MojtabaTajik/tokama/releases/latest/download/compose.yaml
docker compose up -d
```

Then open `http://localhost:8080` and **choose your password at once.** Until you do, anyone who can open the page can
choose it. From another device on your network, use the machine's name or address in place of `localhost`.

Run all the `docker compose` commands below in the folder `tokama`.

## On a server that the internet can reach

Do this before the first start. These are the steps by hand, with the port line changed before the start:

```sh
mkdir tokama && cd tokama
curl -fsSLO https://github.com/MojtabaTajik/tokama/releases/latest/download/compose.yaml
sed -i 's/"8080:8080"/"127.0.0.1:8080:8080"/' compose.yaml
docker compose up -d
```

If you have `compose.yaml` already, leave out the first two lines. The port line then reads:

```yaml
      - "127.0.0.1:8080:8080"
```

Then only the server itself can reach Tokama. Without this, the port is open to everybody: **Docker opens its ports
past `ufw`.**

To choose your password, open a tunnel from your own computer, then open `http://localhost:8080` there:

```sh
ssh -L 8080:127.0.0.1:8080 you@your-server
```

After that, put https in front of it.

## Another port

Change the left number of the port line, for example `"9000:8080"`, and run `docker compose up -d`. On a server, keep
`127.0.0.1:` in front.

## https

Over plain http, anyone on the way can read your password. A proxy in front of Tokama adds https. Tokama must hear from
the proxy that the browser used https, through the header `X-Forwarded-Proto`.

| Proxy | What to do |
|---|---|
| Tailscale | `tailscale serve --bg 8080`. It sends the header itself. |
| Caddy | `reverse_proxy 127.0.0.1:8080` in your site's block. It sends the header itself. |
| Traefik | It sends the header itself. |
| nginx | `proxy_pass http://127.0.0.1:8080;`, `proxy_set_header Host $http_host;`, `proxy_set_header X-Forwarded-Proto $scheme;` and `client_max_body_size 2m;`. Without the third line, the cookies are not marked for https only. Without the last, nginx refuses an OPML file over 1 MB. |

When the proxy runs on the same machine, write `127.0.0.1:` in front of the port, as above. A proxy that runs in a
container of its own can't use `127.0.0.1`, which is the proxy itself there. Put both on one Docker network and point
the proxy to `http://tokama:8080`. The `ports` lines can then go.

To check: over https, the browser's cookie is named `__Host-tokama`.

## Notifications

Tokama can send a notification to your phone or computer when a digest is ready. It needs https, as above. On each
device, open Tokama, go to Settings, Notifications and press "Turn on".

On an iPhone or iPad (iOS 16.4 or newer), first open Tokama in the browser, press Share, then "Add to Home Screen". Open
Tokama from the Home Screen, sign in and turn the notifications on there.

The notification goes through the push service of the browser's maker, such as Apple, Google or Mozilla, so the computer
that runs Tokama must be able to reach it. The service can't read the text.

## Your data

Everything is in the Docker volume `tokama_data`. It stays when you stop, update or remove the container.

**`docker compose down -v` deletes it.**

To use a folder of your own instead, on a Linux machine and a local disk:

```sh
mkdir -m 700 data
sudo chown 1654:1654 data
```

Then in `compose.yaml`, change `data:/data` to `./data:/data`. Do this before the first start: Tokama does not move
data from the volume to the folder. The one-line script starts Tokama at once, so for a folder of your own use
[the steps by hand](#the-same-by-hand) and change `compose.yaml` before the last command.

## Backups

Every night Tokama copies the database to `backups/` in the data folder, and keeps the last seven copies. These copies
lie on the same disk as Tokama. Against a broken disk you need a copy somewhere else. This takes the copies to the
folder you are in:

```sh
docker cp "$(docker compose ps -aq tokama)":/data/backups/. ./tokama-backups
```

A copy holds everything in readable form: your feeds, interests, saved pages and digests. Only your AI key and your
mail password are encrypted in it, and your password and the codes of the browser extension are stored as hashes.
The keys that open the encrypted ones are in `keys/`, also in the data folder. **Keep `keys/` apart from the copies, or
encrypt the backup.** Whoever backs up the whole data folder puts both side by side.

Without `keys/` you lose little: you enter the AI key and the mail password again, and you sign in again on each
browser. Everything else is in the database.

How to put a copy back, and how to move to a new machine: [Backups and putting a copy back](backup.md).

## Update

If you put a version number in the image line, change it back to `latest` first: with a number, `docker compose pull`
never gets a newer version.

```sh
docker compose pull && docker compose up -d
```

Settings, About says whether there is a newer version.

**From a Tokama that you built yourself to the ready image:** in `compose.yaml`, change only the image line to
`ghcr.io/mojtabatajik/tokama:latest`. Keep your port and your data folder as they are. Then run the command above.

A Tokama that you built yourself is updated [another way](#update-a-build-of-your-own).

### When an update goes wrong

Before an update changes the database, Tokama copies it to `backups` in the data folder.

- **Tokama did not start, and the log says that nothing was changed:** in the image line of `compose.yaml`, replace
  `latest` with the number of the version you had, for example `:1.0.0`, and run `docker compose up -d`. You need no copy.
- **It started, and the new version is bad:** [put the copy from before the update
  back](backup.md#after-an-update-that-went-wrong).

## Check where an image comes from

For the ready image. This shows that the release workflow of this repository built the image that you run, from the tag
of the version that you name. It needs the GitHub CLI, signed in.

First ask Docker for the digest of the image you have. With another tag than `latest` in `compose.yaml`, write that tag
here:

```sh
docker image inspect --format '{{index .RepoDigests 0}}' ghcr.io/mojtabatajik/tokama:latest
```

Then check that digest. Put the line from above after `oci://`, and write the version that you think you have in place
of `v1.0.0`:

```sh
gh attestation verify oci://<the line from above> --repo MojtabaTajik/tokama --signer-workflow MojtabaTajik/tokama/.github/workflows/release.yml --source-ref refs/tags/v1.0.0
```

## Build from the source

In place of the ready image. You need Git too. Get the source and build the image:

```sh
git clone https://github.com/MojtabaTajik/tokama.git tokama-source
cd tokama-source
docker build -f src/Tokama.Web/Dockerfile --build-arg REVISION="$(git rev-parse HEAD)" -t tokama:source .
```

Make a folder for your Tokama, beside the source, and copy the compose file into it:

```sh
mkdir ../tokama
cp compose.yaml ../tokama/
cd ../tokama
```

Open `compose.yaml` there and change the image line to `image: tokama:source`. If other devices must not reach Tokama,
read [On a server that the internet can reach](#on-a-server-that-the-internet-can-reach) first. Then start it with
`docker compose up -d` and choose your password, as above.

A build without a version number never looks for a new version.

### Update a build of your own

In the source folder (the image line in your `compose.yaml` must say `tokama:source`):

```sh
git pull
docker build -f src/Tokama.Web/Dockerfile --build-arg REVISION="$(git rev-parse HEAD)" -t tokama:source .
```

Then run `docker compose up -d` in the folder `tokama`. To go back after a bad update, check out the earlier version in
the source folder and build again. [When an update goes wrong](#when-an-update-goes-wrong) says whether to put a copy
back too.

## Forgot your password?

```sh
docker compose exec tokama tokama reset-password
```

This removes the password and signs every browser out. Open Tokama at once and choose a new one: until you do, anyone
who can open the page can choose it. Your feeds and digests stay.

## When something is wrong

```sh
docker compose logs --tail 50
```

A start that fails says why, in one of these sentences. Docker then tries again and again until you fix it.

| The log says | What to do |
|---|---|
| `Tokama can't write to its data folder.` | With a folder of your own: `sudo chown 1654:1654 data`. |
| `The keys folder in Tokama's data folder is open to other users.` | `sudo chmod 700 data/keys`. A disk that keeps no such rights can't hold your data: use the volume. |
| `Another Tokama is using this data folder.` | Stop the other one. Two can't share one folder. |
| `The data folder must be on a local disk` | Move the data to a local disk, or use the volume. |
| `This database was changed by a newer Tokama.` | Put the newer version back into the image line. |
| `The disk is full` | Free some space, then `docker compose up -d`. |

## What leaves your machine

- Requests to your feeds and to the pages they link to.
- When you save a podcast episode without a transcript: requests to the feeds that its page links, and to the
  transcript that a feed names.
- Texts to the AI provider that you choose, with your key. The [README](../README.md) says what they are.
- Emails, through your own mail server, when you set one up.
- Notifications, through the push service of the browser's maker, for each device that you turn on. The text is encrypted.
- A question to GitHub, once a day and after an update, whether there is a newer version. You can switch it off under Settings, About.

## Remove Tokama

```sh
docker compose down
```

With `docker compose down -v`, your data goes too. A folder of your own stays. Delete it yourself.

If the folder with `compose.yaml` is gone already, this removes the data. **It deletes everything: feeds, digests, saved
pages and settings.**

```sh
docker volume rm tokama_data
```
