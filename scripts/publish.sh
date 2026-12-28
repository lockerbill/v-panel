#!/usr/bin/env bash
# Builds a self-contained linux binary into ./publish (copy it together with ./deploy to the server).
set -euo pipefail
cd "$(dirname "$0")/.."
RID="${1:-linux-x64}"
VERSION_INFO=$(./scripts/version.sh)
# shellcheck disable=SC2163,SC2086  # KEY=value lines without spaces
export $VERSION_INFO
dotnet publish src/VPanel.Web/VPanel.Web.csproj -c Release -r "$RID" --self-contained true \
  -p:PublishSingleFile=false -p:DebugType=none -o publish \
  -p:Version="$VPANEL_VERSION" -p:SourceRevisionId="$VPANEL_COMMIT"
echo "Published $VPANEL_VERSION to ./publish ($RID). Install on the server with: sudo ./deploy/install.sh ./publish"
