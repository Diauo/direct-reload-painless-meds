#!/usr/bin/env bash
# Build Direct Reload & Painless Meds (client + server) — SPT 5.0 line (IL2CPP / BepInEx 6).
# The SPT 4.1 line is frozen at v1.4.1; the SPT 4.0 line is frozen at v1.2.0.
# Requires: .NET 10 SDK and a local SPT 5.0 installation (override via SPT_DIR).
set -euo pipefail

cd "$(dirname "$0")"
SPT_PROP=()
if [[ -n "${SPT_DIR:-}" ]]; then
  SPT_PROP=("-p:SptDir=${SPT_DIR}")
fi

echo "== [1/2] Build client (SPT 5.0) =="
(cd direct-reload-50/client && dotnet build -c Release --nologo "${SPT_PROP[@]}")

echo "== [2/2] Build server (SPT 5.0) =="
(cd direct-reload-50/server && dotnet build -c Release --nologo "${SPT_PROP[@]}")

echo ""
echo "Done."
echo "  5.0 client: direct-reload-50/client/bin/Release/net10.0/RZDirectReload.dll"
echo "  5.0 server: direct-reload-50/server/bin/Release/RZDirectReload.Server/RZDirectReload.Server.dll"
