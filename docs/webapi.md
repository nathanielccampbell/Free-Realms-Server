# WebAPI: limits, HTTPS deployment and the launcher contract

WebAPI (`src/Sanctuary.WebAPI`) is the one HTTP service: the launcher calls `/register`, `/login`, `/session`
and `/logout`, and the game client posts portraits to `/image/{token}`. Task 15 hardened it against findings F6 and
F7 in `docs/security/threat-model.md`. This page covers what it now enforces, how to run it behind HTTPS on the
VPS, and what the launcher (task 12) must expect.

## What WebAPI enforces

| Endpoint | Limit | Default | Answer when hit |
|---|---|---|---|
| `POST /login` | Requests per client address, together with `/password` | 10 a minute | `429` + `Retry-After` |
| `POST /login` | Failed logins from one address on one account | locked after 5; 1 min, doubling per further failure, at most 15 min | `429` + `Retry-After` |
| `POST /login` | Failed logins on one account from all addresses | locked for 15 min after 20 within 15 min, **except** for addresses that logged into it before | `429` + `Retry-After` |
| `POST /register` | Requests per client address | 5 an hour | `429` + `Retry-After` |
| `POST /login`, `/register` | Body size | 4 KiB; username ≤ 50, password ≤ 100 characters | `413` or `400` |
| `POST /password` | Requests per client address, counted with `/login`'s (both check a password) | 10 a minute for the two | `429` + `Retry-After` |
| `POST /password` | A wrong old password counts as a failed login, in the same lockouts as `/login` (rows above) | — | `429` + `Retry-After` |
| `POST /password` | Body size; new password 6–100 ASCII characters, as at registration | 4 KiB | `413` or `400` |
| `POST /session` | Requests per client address | 10 a minute | `429` + `Retry-After` |
| `POST /session` | Exchanges by one sign-in (family) within `ReplacedRetention` | 900 in 30 days | `429` + `Retry-After`; the token is kept |
| `POST /session` | A device token that is current, unexpired and not revoked | — | `401`, with no reason given |
| `POST /session` | The token's account isn't banned | — | `403` |
| `POST /logout` | Requests per client address | 10 a minute | `429` + `Retry-After` |
| `POST /session`, `/logout` | Body size | 4 KiB | `413` |
| Device tokens | Signed-in PCs per account | 10; one more signs out the PC unused longest | — |
| `POST /image/{token}` | Valid token from a login in the last 24 h | — | `401` |
| `POST /image/{token}` | The character belongs to the token's user, who isn't banned | — | `403` |
| `POST /image/{token}` | Requests per client address | 6 a minute | `429` + `Retry-After` |
| `POST /image/{token}` | Body size | 1 MiB | `413` |
| `POST /image/{token}` | Storage per character | two files of fixed size (70×70 and 180×330 PNG), overwritten each time | — |

**How a portrait upload is authorised.** The client posts portraits with no credentials, to whatever
`Portrait:UploadUrl` it was launched with. So on each successful login WebAPI appends
`Portrait:UploadUrl={PortraitUploadUrl}/{token}` to the launch arguments, where the token is 64 hex characters:
the user id, an expiry, and an HMAC over both with a key generated at start-up. Nothing is stored. Restarting
WebAPI invalidates every token, so a player who was logged in before a restart can't upload a portrait until they
log in again. The old `/image` route without a token is gone.

**How lockouts stay temporary.** Every lockout expires. A lockout on one address only stops that address, so an
attacker guessing from their own connection locks out only themselves. Guessing spread over many addresses locks
the account itself, but only for addresses that haven't logged into it in the last 30 days, so the owner can still
log in from home. Unknown usernames are counted the same way as real ones, so a `429` doesn't reveal whether an
account exists, and a missing account takes as long to answer as a wrong password. Lockout state is in memory: a
restart clears it.

**Client address.** Limits are counted per address, and an IPv6 client per /64 (one home connection usually owns a
whole /64). WebAPI takes the address from `X-Forwarded-For` only when the request comes from a trusted proxy:
loopback by default, so Caddy on the same machine works as is, and a client talking to WebAPI directly can't pick
its own address.

## Device tokens

A device token lets a launcher stay signed in without keeping the password. It is a key for one PC that the server
can cancel. The design and the reasons are in `project-notes/launcher-saved-login.md` (on Nate's PC).

- **Issued by `/login`**, only when the request asks with `"device": "memory"` or `"saved"`. The token is 32
  random bytes as 43 base64url characters. The server stores only its SHA-256 (`DeviceTokens.TokenHash`), so a
  copy of the database holds nothing that can be used to sign in.
- **Traded at `/session`** for the same 5-minute, single-use game session `/login` gives (`Users.Session`; the
  Login server can't tell the two apart) **and a new token**. The token that was sent stops working.
- **A family** is the chain of tokens that came from one typed password. Signing out, the cap and reuse all cancel
  a whole family at once.
- **Reuse cancels the family.** A token that comes back after it was replaced means two parties hold the chain: a
  thief and the player. Every token of the family is revoked, the newest too, and the player types their password
  again. The log names the family (`Device token reused after it was replaced`), never a token.
- **One retry.** If the answer to `/session` gets lost, the launcher still holds the old token. It may send it once
  more within `RetryWindow` (60 seconds), as long as the token from the lost answer was never used. The retry
  replaces that lost token. A second retry, or the lost token turning up later, is reuse. The cost: someone who
  stole a token and uses it within 60 seconds of the player's own Play gets a session, and is found out at the
  player's next Play, which cancels the family. Set `RetryWindow` to `00:00:00` to refuse every reuse.
- **Lifetimes.** A `"memory"` family ends 12 hours after the password was typed. A `"saved"` token is refused
  after 30 days without use, and its family ends 90 days after the password was typed however often it's used.
- **Bans.** A ban signs the account out of every PC, so that no saved sign-in comes back by itself when the ban
  ends: the player types the password. `!mod ban` revokes every token the account has (if that fails, the staff
  member is told and the audit line says so). `/login` and `/session` do the same when they meet a banned account,
  and answer `403`. And `/session` refuses a token issued before a ban's end for as long as that end date is still
  on the account, which catches a ban set straight in the database that ran out before anyone tried. That last
  rule stops at the next game login, which clears an expired ban: after banning in the database, run the sign-out
  SQL below as well.
- **Signing out the other PCs.** `/login` with the right password and `"signOutOthers": true` revokes every token
  the account has before it makes this login's own. That is how a player cancels a sign-in on a PC they no longer
  have. Without it, a password sign-in leaves the other PCs signed in. It ends sign-ins, not a game that is
  already running.
- **Changing the password** (`POST /password`) revokes every token the account has, in the same transaction that
  stores the new password, and clears `Users.Session`. A staff reset does the same by hand ("Staff password reset").
  Two more things end with it. A `/login` that was being answered while the password changed reads the account
  again after storing its session and token, and takes both back (`401`). And a game client that signed in earlier
  and still sits at character select is signed out the next time it asks the Login server for anything: the Login
  server keeps the password hash each connection signed in with and compares (`AccountSignIn`). A player who is
  already in the world plays on until they leave it.
- **A reused token also ends the game session** that the account's last exchange was given, since one of the two
  holders got it.
- **Lockouts.** A refused token never counts as a failed login, so a stale launcher can't lock its player out.
- **Replaced tokens are remembered for at least `ReplacedRetention`** (30 days) after they were replaced, so that
  a copy still cancels the family when either holder uses an old token in that time. After that the next purge
  forgets the token: it is an unknown token, refused with `401`, and cancels nothing. The default is the idle
  lifetime of a saved token, so a player whose token was copied and traded first finds out whenever they come back
  while their own token would still have worked. A player away longer than that types the password anyway, and
  can sign out the other PCs with it. A shorter time keeps fewer rows and misses a player who was away longer.
- **One family holds at most `MaxFamilyTokens`** (900): its current token and the replaced ones still remembered.
  A PC that has traded its token that often within `ReplacedRetention` (30 Plays a day) gets `429` from
  `/session` with its token untouched; `Retry-After` says when the oldest is forgotten, which can be days. A
  password sign-in starts a new family at once.
- **Purge.** One minute after start, and then every hour, WebAPI deletes tokens that are no longer needed: revoked
  ones, families past their last day, current tokens that went unused too long, and replaced tokens past
  `ReplacedRetention`. It deletes 500 at a time by primary key, so sign-ins never wait for it.
- **The token is a credential.** It travels only in JSON bodies, in both directions. WebAPI never reads it from a
  URL, query string or header, and never writes it, or its hash, to a log line or an error. Keep it that way: the
  proxy and WebAPI both log paths.
- **The switch** is `DeviceTokens:Enabled`, and it is **off until it is set**: a server hands out no tokens before
  a launcher that uses them is released. When false, `/login` ignores `device` and answers as it did before device
  tokens, and `/session` answers `404`, so launchers ask for the password. `/logout`, `signOutOthers` and the ban
  rule keep working. Turn it on with `WebAPI__DeviceTokens__Enabled=true` and a restart; turning it off again
  pauses tokens and revokes none. `appsettings.local.json` is re-read while WebAPI runs, so the switch works
  there without a restart; replace that file in one step (write a copy, then move it over), so that a half-written
  file is never read.

**Sign every PC out of one account** (a stolen PC, a leaked password). The player can do it by signing in with
`signOutOthers`, and a ban does it. In the database:

```sql
UPDATE DeviceTokens SET RevokedAt = UTC_TIMESTAMP(6)
WHERE RevokedAt IS NULL AND UserId = (SELECT Id FROM Users WHERE Username = 'the-username');
```

It takes effect at once, with no restart. `DELETE FROM DeviceTokens;` signs out everyone. Neither touches
passwords.

## Staff password reset

A player who forgot their password has no way to get back in by themselves: the server has no email to send a
link to. Staff reset it by hand. Do it only for the person who owns the account (for example, they write to you
from the same Discord account they registered the server with), never for someone who only knows the name.

A reset has two parts, and **both are needed**: a new password hash, and signing the account out everywhere.
Changing only the password would leave every saved sign-in on the player's PCs working, and so work for whoever
holds one (the reason a reset is done at all may be that someone else has the account).

1. Make the new hash on the VPS. `htpasswd` (package `apache2-utils`) asks for the password itself, so it never
   lands in the shell history or a process list. Pick a temporary password (6 to 100 ASCII characters):

   ```sh
   htpasswd -nBC 11 x | cut -d: -f2
   ```

   It prints a hash that starts with `$2y$11$`. WebAPI checks that form as it does its own `$2a$`.
2. Give the player the temporary password through a private message, and ask them to change it at once with
   "Change password" in the launcher.
3. Apply it, with the hash pasted between the quotes and the account's name in both places. Run it from
   `src/Docker` (the SQL is read from the heredoc, so the hash never goes on a command line):

   ```sh
   docker compose exec -T sanctuary.mysql sh -c 'exec mariadb -uroot -p"$MYSQL_ROOT_PASSWORD" "$MYSQL_DATABASE"' <<'SQL'
   START TRANSACTION;
   UPDATE Users SET Password = 'PASTE-THE-HASH-HERE', Session = NULL, SessionCreated = NULL WHERE Username = 'the-username';
   SELECT ROW_COUNT() AS passwords_reset;
   UPDATE DeviceTokens SET RevokedAt = UTC_TIMESTAMP(6)
   WHERE RevokedAt IS NULL AND UserId = (SELECT Id FROM Users WHERE Username = 'the-username');
   COMMIT;
   SQL
   ```

   `passwords_reset` must be `1`. `0` means the name is wrong (nothing else was changed; the second statement then
   matches no account). The device-token rows are revoked at once, with no restart. Clearing `Session` and
   `SessionCreated` cancels a game session that was handed out in the last 5 minutes.
4. If the player was locked out by failed attempts, the lockout lives in WebAPI's memory and ends by itself
   (`LoginLockout`, at most 15 minutes); restarting WebAPI clears it at once.

The same SQL with no `Password` change is the "sign every PC out of one account" procedure under "Device tokens".

## Settings

All under `WebAPI`, in the git-ignored `appsettings.local.json` (copy `appsettings.local.example.json`), or as
environment variables with `__` for `:` (for example `WebAPI__RateLimits__LoginPerMinute=1000`).

| Setting | Default | Meaning |
|---|---|---|
| `LaunchArguments` | OSFR's asset server | Arguments handed to the client. **Must not** contain `Portrait:UploadUrl` or `GameCrashUrl`; WebAPI refuses to start if it does. Login always ends the arguments with `WebResources:GameCrashUrl=` (empty, and it must be last), so a client that can't start opens no browser at SOE's dead knowledge base. `AssetDelivery:IndirectServerAddress` is where the game streams assets from while playing; a public server should host its own copy (`tools/asset-mirror`) rather than trust a third party's |
| `PortraitUploadUrl` | `http://127.0.0.1:20040/image` | Public URL of the portrait endpoint, with no token. Empty turns portrait uploads off |
| `PortraitUploadTokenLifetime` | `1.00:00:00` | How long a login's upload token works |
| `PortraitMaxRequestBytes` | `1048576` | Largest upload request |
| `ImagesDirectory` | `Images` | Where portraits are kept, one folder per character guid. The Gateway reads `Images/` from its own working directory, so the two must point at the same place |
| `StatusLoginServer` | `127.0.0.1:20042` | The Login server that `/status` and `/status.json` ask, as the launcher does. `sanctuary.login:20042` in Docker Compose |
| `StatusTimeout` / `StatusCacheDuration` | `00:00:02` / `00:00:10` | How long `/status` waits for Login, and how long one answer is reused so the page can't flood Login |
| `TrustedProxies` | loopback | Extra proxy addresses or CIDR ranges whose `X-Forwarded-For` is believed, for example `172.16.0.0/12` for Docker |
| `RateLimits:LoginPerMinute` / `RegisterPerHour` / `ImagePerMinute` / `StatusPerMinute` | 10 / 5 / 6 / 30 | Per-address request limits. `LoginPerMinute` is for `/login` and `/password` together |
| `RateLimits:SessionPerMinute` / `LogoutPerMinute` | 10 / 10 | Per-address request limits for `/session` (one per Play) and `/logout` |
| `DeviceTokens:Enabled` | `false` | The switch, off until set (see Device tokens) |
| `DeviceTokens:MemoryLifetime` | `12:00:00` | How long a `"memory"` family lasts after the password was typed |
| `DeviceTokens:SavedIdleLifetime` | `30.00:00:00` | A `"saved"` token is refused after going unused this long |
| `DeviceTokens:SavedAbsoluteLifetime` | `90.00:00:00` | A `"saved"` family ends this long after the password was typed. Changing a lifetime affects tokens issued from then on |
| `DeviceTokens:MaxPerAccount` | 10 | Signed-in PCs per account. One more signs out the one unused longest |
| `DeviceTokens:RetryWindow` | `00:01:00` | How long a replaced token may be retried once. `00:00:00` turns the retry off |
| `DeviceTokens:ReplacedRetention` | `30.00:00:00` | How long a replaced token is remembered, and still cancels its family when reused. Not shorter than `RetryWindow`, at most 365 days |
| `DeviceTokens:MaxFamilyTokens` | 900 | Tokens one family holds at once; at the limit `/session` answers `429` until the oldest are forgotten |
| `LoginLockout:FailuresPerAddress` | 5 | Failures before one address is locked out of one account |
| `LoginLockout:BaseLockout` / `MaxLockout` | `00:01:00` / `00:15:00` | First lockout, and the cap it doubles up to |
| `LoginLockout:ForgetFailuresAfter` | `01:00:00` | An address's failure count resets after this long without a failure |
| `LoginLockout:FailuresPerAccount` / `AccountWindow` | 20 / `00:15:00` | Account-wide failures within the window before the account locks for one window |
| `LoginLockout:TrustedAddressLifetime` | `30.00:00:00` | How long an address that logged in stays exempt from the account-wide lock |

**Load tests and playtests from one machine.** The load-test bot logs in up to 200 accounts from one address, which
the default `LoginPerMinute` refuses. `src/Sanctuary.LoadTest/local-servers.sh` raises the limits itself; when
starting WebAPI by hand on staging, use `WebAPI__RateLimits__LoginPerMinute=1000 WebAPI__RateLimits__RegisterPerHour=1000`.
The bot logs in with a password and no `device`, so the `/session` limit doesn't affect it.

## HTTPS on the VPS with Caddy

WebAPI listens on `http://127.0.0.1:20040` by default (`Urls` in `appsettings.json`), so nothing outside the
machine can reach it. Caddy faces the internet on 443, gets a certificate from Let's Encrypt on its own, and
forwards to WebAPI. You need a domain name (here `play.example.com`) with an A/AAAA record pointing at the VPS.

1. Install Caddy (`apt install caddy` on Debian/Ubuntu) and put this in `/etc/caddy/Caddyfile`:

   ```caddyfile
   play.example.com {
       reverse_proxy 127.0.0.1:20040
   }
   ```

   Then `systemctl reload caddy`. Caddy replaces any `X-Forwarded-For` the client sent with the address it saw,
   which is the one WebAPI counts.
2. Tell WebAPI its public portrait URL: `WebAPI__PortraitUploadUrl=https://play.example.com/image`.
3. Firewall: open TCP 80 and 443 (80 is for the certificate challenge and redirects), UDP 20042 and 20260 for the
   game. Keep 20040, 20041 and 3306 closed.
4. Point the launcher at `https://play.example.com`.

**If the game client can't upload portraits over HTTPS** (it is from 2009, and nobody has checked yet), serve only
the portrait endpoint over plain HTTP as well, and set `PortraitUploadUrl` to `http://play.example.com/image`:

```caddyfile
play.example.com {
    reverse_proxy 127.0.0.1:20040
}

http://play.example.com {
    handle /image/* {
        reverse_proxy 127.0.0.1:20040
    }
    handle {
        redir https://{host}{uri} permanent
    }
}
```

Login and register stay HTTPS-only. Over plain HTTP the token can be read in transit; it lets the reader replace
that one player's portraits until it expires, and nothing else.

**With Docker Compose** (`src/Docker/docker-compose.yml`), WebAPI is published on the host's loopback only
(`127.0.0.1:20040`), so run Caddy on the host as above. Docker hands those connections to the container from its
bridge gateway, so the compose file trusts `X-Forwarded-For` from `172.16.0.0/12`
(`WebAPI__TrustedProxies__0`); without that every player would count as one address. If your Docker networks use
another range (`docker network inspect`), change it. Set `WebAPI__PortraitUploadUrl` there too.

## Contract for the launcher (task 12)

Base URL: `https://<server>` (one setting). Requests and responses are JSON.

`POST /register` with `{"username": "...", "password": "..."}`

| Status | Meaning | Show the player |
|---|---|---|
| 200 | Account created | Log in |
| 400 | Validation problem (`application/problem+json`, field errors under `errors`) | The messages: username 3–50 of `a-z A-Z 0-9 _ .`, password 6–100 ASCII characters |
| 409 | Username taken | "That name is taken" |
| 429 | Too many registrations from this connection | "Try again in N minutes", N from `Retry-After` (seconds) |

`POST /login` with `{"username": "...", "password": "..."}`, and optionally `"device": "memory" | "saved"` and
`"label": "..."` (a name for this PC, at most 40 characters, display only), and `"signOutOthers": true` to sign
the account out of every other PC first (offer it as "Sign out my other PCs")

| Status | Meaning | Show the player |
|---|---|---|
| 200 | `{"sessionId": "...", "launchArguments": "..."}`. With `device`, also `"deviceToken": "..."` and `"username": "..."` (the name as stored) | Launch the game |
| 400 | Validation problem (also a `device` that is neither value, or a `label` over 40 characters) | The messages |
| 401 | Wrong username or password (deliberately not saying which) | "Wrong username or password" |
| 403 | Account banned | "This account is banned" |
| 429 | Too many attempts: locked out or rate-limited. `Retry-After` in seconds | "Too many attempts, try again in N minutes". Don't retry automatically |
| 5xx, no answer | Server down | "Can't reach the server" |

- Pass `launchArguments` to the client **unchanged**, as separate arguments (split on spaces), along with
  `SessionId=<sessionId>`. It carries this login's portrait upload URL; a launcher that builds its own
  `Portrait:UploadUrl` breaks portraits. Keep them **last**, in order, with nothing after them: they end with
  `WebResources:GameCrashUrl=`, an empty value that the client reads as the next argument if one follows.
- The session id works once, within 5 minutes, for the Login server. Get a new one for every launch: by logging
  in again, or from `/session` with a device token.
- Never store the password. Never retry a `401` or `429` on a timer: retries count as failures.
- A request with no `device` is answered exactly as before device tokens existed, so older launchers are
  unaffected. A server with device tokens turned off, or one that predates them, answers with no `deviceToken`:
  fall back to asking for the password at every Play.
- `run_client.py` treats any failed login as "account missing" and tries to register. That's fine for a
  developer, not for the launcher.

`POST /password` with `{"username": "...", "oldPassword": "...", "newPassword": "..."}`: change the password

| Status | Meaning | Show the player |
|---|---|---|
| 204 | Changed. Every PC the account was signed in on is signed out (every device token is revoked), and a game session that was already handed out no longer works. A game client waiting at character select is signed out at its next step. A game already in the world goes on | "Password changed. You are signed out everywhere: sign in with the new password" |
| 400 | Validation problem: the new password isn't 6–100 ASCII characters, is the same as the old one, or starts like it for 72 characters (only the first 72 count) | The messages |
| 401 | Wrong username or old password (deliberately not saying which). Counts as a failed login | "Wrong username or password" |
| 403 | Account banned (the account is signed out on every PC, as at `/login`) | "This account is banned" |
| 429 | Too many attempts: locked out (shared with `/login`) or rate-limited. `Retry-After` in seconds | "Too many attempts, try again in N minutes". Don't retry automatically |
| 5xx, no answer | Server down | "Can't reach the server". Whether it was changed is unknown: try the new password at sign-in, then the old |

- It works with device tokens turned off too, and needs no token: the old password is the proof.
- A `/login` with the old password that is being answered while the change is stored gets `401`: it reads the account again after storing its session and token and takes them back. `/session` takes a token only if that still works, in the transaction that stores the session.
- Neither password is ever logged. Clear all three fields once it succeeds, and the old password when the answer was `401`.
- A launcher that holds a device token for the account must drop it: it was just revoked.
- Players who forgot the password can't use this. There is no email recovery; staff reset it (see "Staff password
  reset" below).

`POST /session` with `{"deviceToken": "..."}`: Play without the password

| Status | Meaning | What the launcher does |
|---|---|---|
| 200 | `{"sessionId": "...", "launchArguments": "...", "deviceToken": "...", "username": "..."}` | Keep the **new** token in place of the one it sent, then launch the game |
| 401 | The token is unknown, expired, signed out or was reused. Deliberately not saying which | Forget the token and ask for the password |
| 403 | Account banned. The account is signed out on every PC | "This account is banned". Forget the token |
| 404 | Device tokens are turned off on this server | Forget the token and ask for the password |
| 429 | Rate-limited (`Retry-After` under a minute), or this PC has traded its token too often lately (`MaxFamilyTokens`; `Retry-After` can be days). The token wasn't replaced | Keep the token and don't retry automatically. A short wait: "Try again in N seconds". A long one: ask for the password, which works at once |
| 5xx, no answer | Server down, or the answer got lost | "Can't reach the server". The player may press Play again: the old token is accepted once more within 60 seconds |

`POST /logout` with `{"deviceToken": "...", "everywhere": false}`: sign out

| Status | Meaning |
|---|---|
| 200 | Always, with an empty body, whatever was sent. The token's family is signed out. With `"everywhere": true` and a token that still works, every PC of the account is |
| 429 | Rate-limited |

Rules for the device token:

- It is a credential. Send it only in the JSON body of `/session` and `/logout`, only over HTTPS, and only to the
  server that issued it. Never put it in a URL, a header, a command line, a log or a message to the player.
- Every `/session` answer replaces it. Store the new one **before** starting the game. Sending a token again after
  its replacement was used signs that PC out (the server treats it as a stolen copy).
- Never send the same token from two requests at once.
- Accept a `deviceToken` only if it is at most 64 characters of `A-Z a-z 0-9 - _`.
- `"memory"` is for a token kept in memory until the launcher closes. `"saved"` is for one written to the PC's
  protected storage. Never write a token to disk in plain text.
- A `401` or `404` from `/session` is not a failed login and doesn't count towards a lockout.

## Not covered

- **Registration** is limited per address only. Someone with many addresses can still create many accounts.
  An invite code or CAPTCHA would close that, if it becomes a problem.
- **Distributed guessing** against one account can keep it locked for addresses that never logged into it, for as
  long as the attacker keeps going (20 guesses per 15 minutes buys 15 minutes). The owner still gets in from any
  address they've logged in from in the last 30 days, unless WebAPI restarted since.
- **bcrypt cost** is per request; the per-address limits bound one address, not a botnet. A global concurrency
  limit on `/login` would be the next step if CPU becomes the problem.
- **State is per process.** Run one WebAPI instance; a second would keep its own counters and portrait tokens.
  Device tokens are in the database, so they survive a restart; lockouts and portrait tokens don't.
- **Changing a password** isn't possible yet. Until it is, the remedy for a leaked password is a staff reset, and
  for a stolen PC the SQL under Device tokens.
- **Malware on the player's PC** can copy a saved device token as it could log keystrokes. The copy is found out
  the next time both it and the player are used, and it never reveals the password.
