#!/usr/bin/env bash
# Starts the image through compose.yaml and checks what only a container shows: who it runs as, the rights of /data,
# the folder lock, the password across a new container, a stop, a folder of the machine in place of the volume, the
# command that puts a copy back, on both, and a drawn book cover.
# The image is already built under the name in compose.yaml.
#
#   bash .github/scripts/check-image.sh <version> <revision>
#
# For a machine that is thrown away afterwards, such as a CI runner: it takes port 8080, the project "tokama" and its
# volume, and it uses sudo for the folder in the last part. It refuses to start when the volume is there already.
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"

version=${1:?the version the image was built with}
revision=${2:?the commit the image was built from}
url=http://127.0.0.1:8080
password='only for this check'
image=$(docker compose config --images)
work=$(mktemp -d)

# To stderr: fail is also called inside $( ), where what goes to stdout is taken for the answer.
fail() {
  echo "::error::$*" >&2
  exit 1
}

show_logs() {
  local code=$?
  if [ "$code" -ne 0 ]; then
    for container in $(docker ps -aq); do
      echo "--- the log of $(docker inspect -f '{{.Name}}' "$container")"
      docker logs --tail 50 "$container" 2>&1 || true
    done
  fi
}
trap show_logs EXIT

status() { curl -s -o /dev/null -w '%{http_code}' "$@" || true; }

expect() {
  local code
  code=$(status "$url$1")
  [ "$code" = "$2" ] || fail "$1 answers $code, not $2: $3"
}

wait_until_healthy() {
  local code
  for _ in $(seq 60); do
    code=$(status "$url/health")
    [ "$code" = 200 ] && return 0
    sleep 1
  done
  fail "/health did not answer 200 within a minute. The last answer: $code"
}

# Sends the form of a page: the page's address, then the fields as name=value. Prints the status code of the answer.
send() {
  local path=$1 token field
  shift
  token=$(curl -sf -c "$work/cookies" -b "$work/cookies" "$url$path" |
    sed -nE 's/.*name="__RequestVerificationToken" type="hidden" value="([^"]+)".*/\1/p' | head -n 1)
  [ -n "$token" ] || fail "No form on $path"
  local data=(--data-urlencode "__RequestVerificationToken=$token")
  for field in "$@"; do
    data+=(--data-urlencode "$field")
  done
  status -b "$work/cookies" -c "$work/cookies" "${data[@]}" "$url$path"
}

set_password() {
  local code
  rm -f "$work/cookies"
  code=$(send /setup "password=$password" "time=07:00" "timeZone=UTC")
  [ "$code" = 302 ] || fail "Setting the password answered $code"
  expect /setup 404 "a password is set"
}

# The running or stopped container of the compose file.
container() { docker compose ps -aq tokama; }

# Every folder in /data is 0700, every file is 0600, and all of it belongs to the app's user. The first argument is a
# container, the others are names that must be there besides the ones it always has.
check_rights() {
  local listing wrong name id=$1
  shift
  listing=$(docker cp "$id:/data" - | tar -tv --numeric-owner)
  wrong=$(awk '$2 != "1654/1654" || !($1 == "drwx------" || $1 == "-rw-------")' <<< "$listing")
  [ -z "$wrong" ] || fail "In /data, these are open or not the app's: $wrong"
  for name in data/ data/keys/ data/tokama.db data/tokama.lock "$@"; do
    awk -v name="$name" '$NF == name { found = 1 } END { exit !found }' <<< "$listing" || fail "No $name in /data"
  done
}

stop_cleanly() {
  local began seconds code
  began=$(date +%s)
  docker compose stop
  seconds=$(($(date +%s) - began))
  [ "$seconds" -lt 45 ] || fail "The stop took $seconds seconds"
  code=$(docker inspect -f '{{.State.ExitCode}}' "$(container)")
  [ "$code" = 0 ] || fail "The stop ended the app with $code (137: it was killed)"
}

# Puts copies back where COMPOSE_FILE has the data, which must be new and empty. The argument is the command that makes
# it so again, so that a copy from a file can go into a data folder that never had a start.
check_restore() {
  local empty_it=$1 listing name out code
  docker compose up -d --pull never
  wait_until_healthy
  set_password
  # The night's work runs when the app starts, and copies only once a password is set.
  docker compose restart
  wait_until_healthy
  for _ in $(seq 60); do
    listing=$(docker cp "$(container):/data" - | tar -t)
    name=$(sed -n 's|^data/backups/\(tokama-[0-9-]*\.db\)$|\1|p' <<< "$listing")
    [ -z "$name" ] || break
    sleep 1
  done
  [ -n "$name" ] || fail "No nightly copy a minute after the start"

  out=$(docker compose run --rm -T tokama restore)
  grep -F "$name" <<< "$out" || fail "The list does not name $name: $out"
  code=0
  out=$(docker compose run --rm -T tokama restore "$name" 2>&1) || code=$?
  [ "$code" = 1 ] || fail "While Tokama runs, restore ended with $code: $out"
  grep -F "Tokama is running, so nothing was changed." <<< "$out" || fail "While Tokama runs, restore says: $out"

  docker cp "$(container):/data/backups/$name" "$work/copy.db"
  # Something to undo: the copy has a password, and this takes it away.
  docker compose exec -T tokama tokama reset-password
  stop_cleanly
  out=$(docker compose run --rm -T tokama restore "$name")
  grep -Fx "Put back: $name" <<< "$out" || fail "Putting $name back says: $out"
  check_restored

  stop_cleanly
  "$empty_it"
  out=$(docker compose run --rm -T tokama restore - < "$work/copy.db")
  grep -Fx "Put back: your file." <<< "$out" || fail "Putting the file back says: $out"
  check_restored
  docker compose down
}

# The app starts on what was put back, with the password of the copy, and everything in /data is its own.
check_restored() {
  local code
  docker compose up -d --pull never
  wait_until_healthy
  expect /setup 404 "the copy has a password"
  rm -f "$work/cookies"
  code=$(send /signin "password=$password")
  [ "$code" = 302 ] || fail "Signing in after the restore answered $code"
  check_rights "$(container)"
}

# A folder of the machine at $1 in place of the volume, for every docker compose after this.
use_folder() {
  mkdir -m 700 "$1"
  sudo chown 1654:1654 "$1"
  printf 'services:\n  tokama:\n    volumes:\n      - %s:/data\n' "$1" > "$work/folder.yaml"
  export COMPOSE_FILE="compose.yaml:$work/folder.yaml"
}

empty_volume() { docker compose down -v; }

# Another folder, never used, in place of the one that was.
empty_folder() {
  docker compose down
  use_folder "$work/restore-empty"
}

echo "== The image"
label() { docker image inspect -f "{{index .Config.Labels \"org.opencontainers.image.$1\"}}" "$image"; }
[ "$(label version)" = "$version" ] || fail "The label version is $(label version), not $version"
[ "$(label revision)" = "$revision" ] || fail "The label revision is $(label revision), not $revision"
[ -n "$(label source)" ] || fail "No label source"
ports=$(docker image inspect -f '{{range $port, $_ := .Config.ExposedPorts}}{{$port}} {{end}}' "$image")
[ "$ports" = "8080/tcp " ] || fail "The image exposes: $ports"
echo "Its size: $(docker image inspect -f '{{.Size}}' "$image") bytes"
# Besides /data, the app's user owns only the home folder that the .NET image gives it. A copy that also gave it /, or
# its own program, would show here.
created=$(docker create "$image")
for file in LICENSE.txt THIRD-PARTY-NOTICES.txt; do
  docker cp "$created:/app/licenses/SkiaSharp/$file" "$work/$file" || fail "The image lacks the drawing library's $file"
  [ -s "$work/$file" ] || fail "The drawing library's $file in the image is empty"
done
owned=$(docker cp "$created:/" - | tar -tv --numeric-owner | awk '$2 ~ /^1654\// && $NF !~ /^(\.?\/)?(data|home\/app)(\/|$)/')
docker rm "$created" > /dev/null
[ -z "$owned" ] || fail "Outside /data, these belong to the app's user: $(head -n 5 <<< "$owned")"

echo "== The first start, on an empty volume"
! docker volume inspect tokama_data > /dev/null 2>&1 || fail "The volume tokama_data is there already"
docker compose up -d --pull never
wait_until_healthy
[ "$(docker inspect -f '{{.Config.User}}' "$(container)")" = 1654 ] || fail "The container does not run as user 1654"
[ "$(docker inspect -f '{{.HostConfig.LogConfig.Type}}' "$(container)")" = local ] || fail "The log driver is not local"
set_password
# While the app runs there is a -wal file and a -shm file: this also shows that the check after the stop can see one.
check_rights "$(container)" data/tokama.db-wal data/tokama.db-shm

echo "== A second container on the same volume stops"
docker run -d --name second -v tokama_data:/data "$image" > /dev/null
code=$(timeout 60 docker wait second)
[ "$code" = 1 ] || fail "The second container ended with $code"
docker logs second 2>&1 | grep -F "Another Tokama is using this data folder. Stop it first."
expect /health 200 "the first one still runs"
docker rm second > /dev/null

echo "== A new container keeps the password"
docker compose down
docker compose up -d --pull never
wait_until_healthy
expect /setup 404 "the password is still set"
rm -f "$work/cookies"
code=$(send /signin "password=$password")
[ "$code" = 302 ] || fail "Signing in after the new container answered $code"
check_rights "$(container)"

echo "== A password reset beside the running app"
docker compose exec -T tokama tokama reset-password
expect /setup 200 "the password was reset"

echo "== A stop leaves one database file"
stop_cleanly
check_rights "$(container)"
# Listed first: a copy that fails must stop the check, not pass as "nothing left".
listing=$(docker cp "$(container):/data" - | tar -t)
left=$(grep -E 'tokama\.db-(wal|shm)$' <<< "$listing" || true)
[ -z "$left" ] || fail "Left after the stop: $left"
docker compose down -v

echo "== Putting a copy back, on a volume"
check_restore empty_volume
docker compose down -v

echo "== A book's cover is drawn in this image"
# A cover that can't be drawn leaves the plain photo, so only a download shows that the drawing library loads here.
# The book goes into a copy of the database on this machine, and "restore" puts that back.
photo=sand-dune-ridge.jpg
docker compose up -d --pull never
wait_until_healthy
set_password
stop_cleanly
docker cp "$(container):/data/tokama.db" "$work/book.db"
python3 - "$work/book.db" "$photo" tests/Tokama.Tests/Features/Books/Fixtures/book-content.json <<'PY'
import sqlite3, sys

db = sqlite3.connect(sys.argv[1])
# Microseconds since 1970: the start of 2027. A zip file has no dates before 1980.
at = 1798761600000000
with db, open(sys.argv[3], encoding="utf-8") as content:
    db.execute(
        "INSERT INTO books (id, status, due_at, book_date, title, cover, content, words, attempts, created_at, ready_at,"
        " input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, cost_usd)"
        " VALUES (1, 'ready', ?, '2027-01-03', 'Slow bread wins', ?, ?, 55, 1, ?, ?, 0, 0, 0, 0, 0)",
        (at, sys.argv[2], content.read(), at, at))
    for number in range(1, 5):
        db.execute(
            "INSERT INTO book_sources (book_id, number, kind, source_id, title, site, filled)"
            " VALUES (1, ?, 'save', ?, 'A source', '', 0)", (number, number))
db.close()
PY
out=$(docker compose run --rm -T tokama restore - < "$work/book.db")
grep -Fx "Put back: your file." <<< "$out" || fail "Putting the database with the book back says: $out"
docker compose up -d --pull never
wait_until_healthy
rm -f "$work/cookies"
code=$(send /signin "password=$password")
[ "$code" = 302 ] || fail "Signing in to get the book answered $code"
curl -sf -b "$work/cookies" -o "$work/book.epub" "$url/saved/books/1/epub" || fail "The book did not download"
unzip -p "$work/book.epub" OEBPS/cover.jpg > "$work/cover.jpg"
[ -s "$work/cover.jpg" ] || fail "The book has no cover"
log=$(docker compose logs tokama 2>&1)
! grep -F "has the plain photo as its cover" <<< "$log" || fail "The cover was not drawn"
! cmp -s "$work/cover.jpg" "src/Tokama/Features/Books/Covers/$photo" || fail "The cover is the shipped photo"
docker compose down -v

echo "== A folder of the machine in place of the volume"
mkdir -m 700 "$work/foreign"
# The folder of somebody else first: one sentence that says what to do, and no second start.
docker run -d --name foreign -v "$work/foreign:/data" "$image" > /dev/null
code=$(timeout 60 docker wait foreign)
[ "$code" = 1 ] || fail "With a folder it may not write to, the app ended with $code"
docker logs foreign 2>&1 |
  grep -Fx "Tokama host failed: Tokama can't write to its data folder. Check the volume and that user 1654 owns it."
docker rm foreign > /dev/null

use_folder "$work/data"
docker compose up -d --pull never
wait_until_healthy
set_password
check_rights "$(container)" data/tokama.db-wal
sudo test -f "$work/data/tokama.db" || fail "The database is not in the folder of the machine"
stop_cleanly
sudo test ! -e "$work/data/tokama.db-wal" || fail "tokama.db-wal is left after the stop"
docker compose down

echo "== Putting a copy back, on a folder of the machine"
use_folder "$work/restore"
check_restore empty_folder
unset COMPOSE_FILE

echo "== install.sh, from a pipe, with the image of this machine"
# A new machine: no volume of the parts above.
if docker volume inspect tokama_data > /dev/null 2>&1; then
  docker volume rm tokama_data > /dev/null
fi
# It is this commit's compose.yaml that is tested, not the released one: curl gets it for that one address.
mkdir "$work/bin" "$work/install"
cat > "$work/bin/curl" <<EOF
#!/usr/bin/env bash
case " \$* " in
  *" https://"*"/releases/latest/download/compose.yaml "*)
    while [ "\$1" != -o ]; do shift; done
    cp "$PWD/compose.yaml" "\$2" ;;
  *) exec "$(command -v curl)" "\$@" ;;
esac
EOF
chmod +x "$work/bin/curl"
repository=$PWD
install_tokama() { (cd "$work/install" && PATH="$work/bin:$PATH" sh < "$repository/install.sh"); }
started() { (cd "$work/install/tokama" && docker inspect -f '{{.Id}} {{.State.StartedAt}}' "$(container)"); }
install_tokama
expect /health 200 "install.sh started it"
expect /setup 200 "no password is set yet"
first=$(started)
install_tokama
[ "$(started)" = "$first" ] || fail "A second run of install.sh touched the container"
cmp compose.yaml "$work/install/tokama/compose.yaml"
(cd "$work/install/tokama" && docker compose down -v)

echo "The image is fine."
