# devjamin.com: how it runs

(Kept in docs/ rather than a top-level README, because this repo's README
would show on my GitHub profile.)

My portfolio and articles: ASP.NET Core MVC (.NET 10) with Identity, on
Postgres, in Docker Compose on my Hetzner server (Ubuntu 24.04, arm64; the
address and login are in `servers.md` on my Mac, not here, because Cloudflare
hides the server's address). Cloudflare sits in front.

## What runs

`docker-compose.yml`, in `/var/www/devjamin` on the server:

| Service  | What it does |
|----------|--------------|
| `nginx`  | Ports 80 and 443. TLS with the Cloudflare origin certificate. Redirects http and www to `https://devjamin.com`. Shows `nginx/maintenance.html` to page loads while the app is down. |
| `app`    | The site (`Dockerfile`), on port 8080 inside the network only. Applies EF Core migrations at startup. |
| `db`     | Postgres 18. No published port: only `app` and `backup` reach it. Data in the `pgdata` volume. |
| `backup` | Every night at 02:30 UTC, `pg_dump` to the Storage Box (see Backups). |

Login-cookie keys (ASP.NET Data Protection) are in the `dpkeys` volume, so
logins survive restarts and deploys. Images for articles live in Cloudflare
Images (`cdn.devjamin.com`), not on this server. Uploads (JPEG or PNG, checked
by their first bytes, at most 10 MB) are sent as they are; Cloudflare makes
the resized copies the pages ask for (`w=800,format=auto` and so on).

## Files that are not in git

On the server, in `/var/www/devjamin`:

- `.env` (chmod 600): the database password, Cloudflare Images key, SMTP
  login, admin account and Storage Box settings. `.env.example` lists every key.
- `certs/cert.pem` and `certs/key.pem`: the Cloudflare origin certificate (valid until 2040).
- `secrets/storage_box_key`: the SSH key for the Storage Box sub-account
  (`STORAGE_BOX_USER` and `STORAGE_BOX_HOST` in `.env`).

Settings that aren't secret are in `appsettings.Production.json`.

## Deploy

On the server:

```bash
cd /var/www/devjamin && ./scripts/deploy.sh
```

It refuses to run over uncommitted changes, fast-forwards to `origin/main`,
pulls fresh base images (`up --build` alone never does), rebuilds, waits for
the app to be healthy, recreates nginx if its config changed, and checks
devjamin.com and www through Cloudflare. Visitors see the maintenance page for
the few seconds the app restarts. `DEPLOY_BRANCH=<branch>` deploys another branch.

Cloudflare caches the HTML of public pages, so the cache is emptied (purge
everything) in two places, using `CF_ZONE_ID` and `CF_API_TOKEN` from `.env`
(an API token with only *Zone → Cache Purge → Purge* on devjamin.com):

- **Every deploy:** `deploy.sh`, once the app is healthy.
- **Every content change:** the app itself (`Services/CloudflareCachePurger.cs`),
  a few seconds after a save that touches a published article, a tag, media or
  an article's tags. Drafts and unpublished articles don't trigger it. The app
  log says `Cloudflare cache purged (...)`, or `NOT purged` if it failed twice,
  and at startup whether purging is on.

Without the two values, purge by hand: Cloudflare → Caching → Purge Everything.

Maintenance mode by hand: `touch nginx/flags/maintenance`, and `rm` it to end.
Add `?bypass=1` to a URL to see the real site meanwhile.

## Access limits

- **Admin login.** Each visitor gets 5 attempts per 15 minutes (then a 429), set
  in `appsettings.Production.json`. Ten wrong passwords in total lock the account
  for 5 minutes (`Program.cs`); the login page then says "Invalid login attempt"
  even for the right password.

## Keeping the server patched

- **Base images.** `./scripts/deploy.sh` pulls Postgres, nginx and the .NET images every time.
- **Ubuntu.** Use `sudo apt update && sudo apt upgrade`. Before a reboot or a Docker upgrade, stop the app first:
  `docker compose stop app`, then after the reboot `docker compose start app`. A
  container stopped with `docker compose stop` **stays down after a reboot**
  until you start it. Anything not stopped by hand comes back by itself
  (`restart: unless-stopped`).
- **Major Postgres version.** A major upgrade (18 → 19) needs a dump and restore, not just a new tag.

## Backups

Every night at 02:30 UTC the `backup` container runs `scripts/db-backup.sh`:
`pg_dump` → gzip → sftp to the Storage Box sub-account in `.env`, folder
`postgres/`, as `devjamin_YYYYMMDD_HHMMSS.sql.gz`. Copies older than 30 days
(`BACKUP_KEEP_DAYS`) are deleted. The container turns unhealthy if no backup
has succeeded for 25 hours.

```bash
docker compose exec backup /db-backup.sh        # back up now
docker compose exec backup cat /var/log/backup.log
sb=$(grep -E '^STORAGE_BOX_(USER|HOST)=' .env | cut -d= -f2 | paste -sd@)   # user@host
echo "ls -l postgres" | sftp -P 23 -i secrets/storage_box_key "$sb"
```

### Restore

To test a backup: `scripts/restore-test.sh devjamin_YYYYMMDD_HHMMSS.sql.gz`
downloads it from the Storage Box and restores it into a throwaway
container. It then compares every table (row count and a hash of all rows)
with the live database and removes the container. On 2026-11-29 the first
nightly-format backup matched live exactly.

By hand, into a scratch database first, to look at it:

```bash
f=devjamin_YYYYMMDD_HHMMSS.sql.gz
sftp -P 23 -i secrets/storage_box_key "$sb:postgres/$f" /tmp/      # $sb as above
docker run -d --name restore-test -e POSTGRES_PASSWORD=scratch postgres:18-alpine
sleep 5
gunzip -c /tmp/$f | docker exec -i restore-test psql -q -U postgres -v ON_ERROR_STOP=1
docker exec restore-test psql -U postgres -c 'select count(*) from "BlogPosts"'
docker rm -f restore-test
```

Over the live database (this replaces everything in it):

```bash
docker compose stop app
docker compose exec -T db psql -U devjamin -d postgres -c 'DROP DATABASE devjamin WITH (FORCE)' -c 'CREATE DATABASE devjamin'
gunzip -c /tmp/$f | docker compose exec -T db psql -q -U devjamin -d devjamin -v ON_ERROR_STOP=1
docker compose start app
```

## Logs

```bash
docker compose ps
docker compose logs -f app        # or nginx, db, backup
```

## Moving here from the old setup (2026-11-29)

Until 2026-11-29 the site ran as the systemd service `devjamin.service`
(.NET 8, from `/var/www/devjamin/publish`), with MariaDB 10.11 on the host
and the host's nginx in front. .NET 8 has had no security fixes since
2026-11-10, and Pomelo, the MariaDB driver, has no release for EF Core 10, so
the site moved to .NET 10 and Postgres in the same step.

- **Backups first.** The database had never been backed up. Before anything
  changed, everything was copied to `~/Backups/devjamin/2026-11-29` on my Mac:
  a full `mariadb-dump`, row counts and `CHECKSUM TABLE` for every table, the
  publish folder, the nginx config and the origin certificate with its key.
  On the server, the same files and the final dump taken at the switch are in
  `~/devjamin-migration`.
- **Copying the data.** `scripts/mariadb-to-postgres.py` copied the data in one
  transaction. It then read every row and column back from both databases and
  compared them: all 12 tables matched (AspNetUsers 1, BlogPosts 4, BlogMedia 5,
  BlogTags 3, BlogPostTags 2, BlogPostSlugHistory 2, the other six empty). Article
  slugs still match regardless of case, as they did on MariaDB.
- **Downtime.** About 12 seconds, at 21:10 UTC.
- **Contact form limit.** The limit of 2 messages a day per visitor had
  been counting Cloudflare's addresses, because nginx passed on the address
  that connected, which is always Cloudflare. nginx now takes the visitor's
  address from `CF-Connecting-IP`, but only for requests from Cloudflare's
  ranges (listed in `nginx/nginx.conf`; check them now and then).
- **Old Umami copy.** The unused Umami in `/opt/umami` (Postgres was open to the internet on
  5432) and its nginx site were removed. Its database dump and files are in
  `~/Backups/devjamin/2026-11-29` on my Mac and `~/devjamin-migration` on the server.
- **Logins.** The old service kept its login-cookie keys in memory only, so every
  restart logged me out. They now live in the `dpkeys` volume.

### Rollback to the old setup

The old service, its files and the host MariaDB are stopped and disabled, not
removed. Going back loses anything changed on the site since the switch
(articles, tags, media records), because that only exists in Postgres.

```bash
cd /var/www/devjamin && docker compose stop nginx app backup
sudo systemctl enable --now mariadb nginx devjamin
```

The host nginx site config (`/etc/nginx/sites-available/devjamin`) and the
old `publish/` folder are untouched. To bring changes made since the switch
back to MariaDB, copy them across by hand, using a fresh `pg_dump` as the source.
