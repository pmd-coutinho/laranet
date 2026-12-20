# LaraNet Publishing Pilot — Operations Runbook

This runbook covers deploying, upgrading, rolling back, restarting, and inspecting the LaraNet Publishing pilot service running on raw Kestrel under `systemd` (Linux x64, self-contained ReadyToRun).

## 1. Host Preparation (one-time)

```bash
# Create unprivileged service user and directories
sudo useradd --system --home-dir /var/lib/laranet-publishing --shell /usr/sbin/nologin laranet
sudo install -d -o laranet -g laranet -m 0750 /opt/laranet-publishing/releases /var/lib/laranet-publishing/storage /var/lib/laranet-publishing/keys /var/cache/laranet-publishing
sudo install -d -o root -g laranet -m 0750 /etc/laranet-publishing

# Create environment file from template and restrict permissions
sudo cp docs/pilot/.env.example /etc/laranet-publishing/pilot.env
sudo chown root:laranet /etc/laranet-publishing/pilot.env
sudo chmod 0640 /etc/laranet-publishing/pilot.env
# Edit /etc/laranet-publishing/pilot.env to fill in APP_KEY, DB credentials, signing key, and SMTP credentials.

# Install systemd unit
sudo cp docs/pilot/laranet-publishing.service /etc/systemd/system/laranet-publishing.service
sudo systemctl daemon-reload
```

## 2. Build the Release Package

```bash
scripts/pilot/publish-pilot.sh /tmp/laranet-publishing-release
```

`Publishing.App` is published as a self-contained ReadyToRun `linux-x64` bundle (`PublishReadyToRun=true`, `UseAppHost=true`). Native AOT is intentionally not used for `Publishing.App` because EF Core + Npgsql emit 788 trim/AOT warnings and `MigrateAsync` is unsupported under Native AOT.

## 3. Deploy & Migrate

```bash
RELEASE_ID=$(date -u +%Y%m%dT%H%M%SZ)
sudo install -d -o laranet -g laranet /opt/laranet-publishing/releases/$RELEASE_ID
sudo cp -a /tmp/laranet-publishing-release/. /opt/laranet-publishing/releases/$RELEASE_ID/

# Run EF Core database migrations before switching traffic (exits 0 on success, non-zero on failure)
sudo -u laranet bash -c 'set -a && source /etc/laranet-publishing/pilot.env && set +a && /opt/laranet-publishing/releases/'"$RELEASE_ID"'/Publishing.App --migrate-only'

# Atomically switch current symlink
sudo ln -sfn /opt/laranet-publishing/releases/$RELEASE_ID /opt/laranet-publishing/current

# Start or restart the service
sudo systemctl enable --now laranet-publishing.service
# For upgrades:
sudo systemctl restart laranet-publishing.service
```

## 4. Verify Health & Diagnostics (Loopback Only)

Health and telemetry endpoints bind strictly to `127.0.0.1:$LARANET_DIAGNOSTICS_PORT` (default `9091`) and are **not** served on the public HTTP port:

```bash
curl -fsS http://127.0.0.1:9091/health
curl -fsS http://127.0.0.1:9091/_diagnostics/metrics | jq .
```

Verify the public port does **not** expose `/_diagnostics/metrics`:

```bash
curl -i http://127.0.0.1:8080/_diagnostics/metrics   # Expect 404 Not Found
```

## 5. Graceful Restart

```bash
sudo systemctl restart laranet-publishing.service
```

`systemd` sends `SIGTERM`. `ServerBootstrap` stops accepting new connections and drains in-flight HTTP requests and the queue worker within `LARANET_SHUTDOWN_TIMEOUT_SECONDS` (`30s`). `TimeoutStopSec=35` gives 5 seconds of headroom before `SIGKILL`.

## 6. Rollback

```bash
# List previous releases
ls -1 /opt/laranet-publishing/releases

# Point symlink back to previous known-good release and restart
sudo ln -sfn /opt/laranet-publishing/releases/<PREVIOUS_RELEASE_ID> /opt/laranet-publishing/current
sudo systemctl restart laranet-publishing.service

# Confirm health
curl -fsS http://127.0.0.1:9091/health
```

## 7. Logs & Telemetry Collection

- **Service logs:** `journalctl -u laranet-publishing.service -f` (or `journalctl --user -u laranet-publishing-rehearsal.service -f` during local rehearsal).
- **Log hygiene:** `SmtpTransport` redacts credentials and email bodies from SMTP transcripts; `APP_DEBUG=false` suppresses stack traces in HTTP responses. Never set `MAIL_MAILER=log` in production (it logs raw MIME bodies at Debug level).
- **Telemetry collector:** Run `scripts/pilot/collect-telemetry.py --url 'http://127.0.0.1:9091/_diagnostics/metrics?reset=1' --out telemetry.csv --interval 5` on the host (loopback only). Plain `GET /_diagnostics/metrics` without `?reset=1` is non-destructive, so manual `curl` checks do not steal samples from the collector.
- **Delivery reconciliation:** Run `scripts/pilot/check-exactly-once.py` against PostgreSQL and the provider delivery log / Mailpit API.

## 8. Switching Delivery Provider (Rehearsal -> Live)

No code change or rebuild is required. Update `/etc/laranet-publishing/pilot.env`:

1. Set `MAIL_MAILER=smtp`.
2. Set `MAIL_HOST`, `MAIL_PORT` (typically `587` with `MAIL_REQUIRE_TLS=true`, or `465` with `MAIL_SCHEME=smtps`), `MAIL_USERNAME`, and `MAIL_PASSWORD`.
3. Set `MAIL_FROM_ADDRESS` to a verified sender domain and `MAIL_TIMEOUT=10`.
4. Run `sudo systemctl restart laranet-publishing.service` and confirm a test publish delivers with the deterministic `Message-ID: <evt-<event-id>@pilot.laranet.local>` and `X-LaraNet-Event-Id` headers.
