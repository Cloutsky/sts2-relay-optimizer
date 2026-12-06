#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
chmod +x ./Sts2RelayServer 2>/dev/null || true
exec ./Sts2RelayServer --config ./relay-config.json

