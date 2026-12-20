#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/../../.." && pwd -P)"
suite="$root/tests/browser/m27"
image="mcr.microsoft.com/playwright:v1.56.0-noble"
port="${PORT:-19527}"
mail_host="${MAILPIT_HOST:-127.0.0.1}"
mail_port="${MAILPIT_SMTP_PORT:-19390}"
mail_api="${MAILPIT_API:-http://127.0.0.1:19391}"
version="0.0.0-m27-browser"
tmp="$(mktemp -d)"
app_pid=""

cleanup() {
  local rc=$?
  if [ "$rc" -ne 0 ]; then
    if [ -f "$tmp/app.log" ]; then
      echo "--- app.log ---" >&2
      tail -n 60 "$tmp/app.log" >&2 || true
      echo "---------------" >&2
    fi
    if [ -d "$tmp/app/storage/logs" ]; then
      echo "--- storage/logs ---" >&2
      find "$tmp/app/storage/logs" -type f -exec head -n 60 {} + >&2 || true
      echo "--------------------" >&2
    fi
  fi
  if [ -n "$app_pid" ]; then
    kill "$app_pid" 2>/dev/null || true
    wait "$app_pid" 2>/dev/null || true
  fi
  rm -rf "$tmp"
}
trap cleanup EXIT

curl -fsS -o /dev/null "$mail_api/api/v1/info" || { echo "Mailpit is not answering at $mail_api" >&2; exit 1; }

read -r -a pin <<<"${CPU_PIN-taskset -c 0-7,10-31}"
export NUGET_PACKAGES="$tmp/nuget-cache"
export DOTNET_CLI_HOME="$tmp/cli-home"
mkdir -p "$tmp/packages" "$tmp/nuget-cache" "$tmp/cli-home" "$tmp/app"

for proj in \
  src/LaraNet.Core/LaraNet.Core.csproj \
  src/LaraNet.Data/LaraNet.Data.csproj \
  src/LaraNet.Storage/LaraNet.Storage.csproj \
  src/LaraNet.Mail/LaraNet.Mail.csproj \
  src/LaraNet.Testing/LaraNet.Testing.csproj \
  src/LaraNet.Templates/LaraNet.Templates.csproj; do
  ${pin[@]+"${pin[@]}"} dotnet pack "$root/$proj" -c Release -p:LaraNetPackageVersion="$version" -o "$tmp/packages" --nologo >/dev/null
done

${pin[@]+"${pin[@]}"} dotnet new install "$tmp/packages/LaraNet.Templates.$version.nupkg" --force >/dev/null
${pin[@]+"${pin[@]}"} dotnet new laranet-vue -n BrowserApp -o "$tmp/app" --laranetVersion "$version" --feed "$tmp/packages" --force >/dev/null

(cd "$tmp/app" && npm ci --no-audit --no-fund && npm run build)
${pin[@]+"${pin[@]}"} dotnet build "$tmp/app/BrowserApp.csproj" -c Release --nologo >/dev/null
cp "$tmp/app/.env.example" "$tmp/app/.env"
(cd "$tmp/app" && ${pin[@]+"${pin[@]}"} dotnet run --no-build -c Release -- key:generate)
(cd "$tmp/app" && ${pin[@]+"${pin[@]}"} dotnet run --no-build -c Release -- migrate)

(cd "$tmp/app" && \
  MAIL_MAILER=smtp \
  MAIL_HOST="$mail_host" \
  MAIL_PORT="$mail_port" \
  MAIL_AUTO_TLS=false \
  QUEUE_CONNECTION=sync \
  APP_URL="http://127.0.0.1:$port" \
  ${pin[@]+"${pin[@]}"} dotnet run --no-build -c Release -- --port "$port") >"$tmp/app.log" 2>&1 &
app_pid=$!

for _ in $(seq 1 40); do
  if curl -fsS -o /dev/null "http://127.0.0.1:$port/up"; then break; fi
  sleep 0.5
done
curl -fsS -o /dev/null "http://127.0.0.1:$port/up"

if [ ! -L "$suite/node_modules" ]; then
  docker run --rm --name laranet-m27-playwright --user "$(id -u):$(id -g)" -e HOME=/tmp \
    -v "$suite:/work" -w /work "$image" npm ci --no-audit --no-fund
fi

docker run --rm --name laranet-m27-playwright --network host --user "$(id -u):$(id -g)" -e HOME=/tmp \
  -e BASE_URL="http://127.0.0.1:$port" \
  -e MAILPIT_API="$mail_api" \
  -v "$suite:/work" -w /work "$image" npx playwright test "$@"
