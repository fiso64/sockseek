#!/bin/sh
# Sockseek Desktop from source: builds what changed in the web UI, the daemon and
# the app, then runs the app on that daemon. The daemon stops when the app quits.
set -e
cd "$(dirname "$0")/.."
# The web UI is rebuilt only when one of its sources is newer than the last build.
if [ ! -f webui/dist/index.html ] || [ -n "$(find webui/src webui/public webui/index.html webui/package.json webui/package-lock.json webui/vite.config.ts webui/svelte.config.js webui/tsconfig.json -newer webui/dist/index.html -print -quit 2>/dev/null)" ]; then
  (cd webui && npm run build)
fi
dotnet build Sockseek.Cli -v q
Sockseek.Cli/bin/Debug/net11.0/sockseek daemon --no-auth --daemon-ip 127.0.0.1 --web-ui-dir "$PWD/webui/dist" &
daemon=$!
trap 'kill $daemon 2>/dev/null' EXIT
# The app uses a daemon that already answers, and would start the bundled one otherwise.
until curl -sf http://127.0.0.1:5030/api/auth/session >/dev/null; do
  kill -0 $daemon 2>/dev/null || exit 1
  sleep 0.2
done
cd desktop && cargo run
