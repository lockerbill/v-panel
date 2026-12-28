#!/usr/bin/env bash
# Prints the version and commit of this checkout as KEY=value lines; the build embeds them into the assembly and the
# panel shows them in the sidebar and in Settings > About.
#   on tag v1.2.3            -> VPANEL_VERSION=1.2.3
#   2 commits after v1.2.3   -> VPANEL_VERSION=1.2.3-dev.2
#   no tag, or no git at all -> VPANEL_VERSION=0.0.0-dev (never fails: an unknown version must not block an install)
set -euo pipefail
cd "$(dirname "$0")/.."

# The installer runs as root on a checkout that may belong to another user.
repo_git() { git -c safe.directory="$PWD" "$@" 2>/dev/null; }

version=0.0.0-dev
commit=""
# Only trust a repository rooted here, not one that happens to contain an unpacked source archive.
if [[ -e .git ]] && commit=$(repo_git rev-parse --verify HEAD); then
  if described=$(repo_git describe --tags --long --match 'v[0-9]*'); then
    described=${described%-g*}   # v1.2.3-2-gabc1234 -> v1.2.3-2
    count=${described##*-}
    tag=${described%-*}
    tag=${tag#v}
    # Anything else is not a valid .NET package version and would break the build.
    if [[ $tag =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z]+([.-][0-9A-Za-z]+)*)?$ ]]; then
      if [[ $count == 0 ]]; then version=$tag
      elif [[ $tag == *-* ]]; then version=$tag.dev.$count
      else version=$tag-dev.$count
      fi
    fi
  fi
else
  commit=""
fi

echo "VPANEL_VERSION=$version"
echo "VPANEL_COMMIT=$commit"
