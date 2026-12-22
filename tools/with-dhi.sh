#!/usr/bin/env bash
set -euo pipefail

if [[ -z "${DHI_USERNAME:-}" || -z "${DHI_PASSWORD:-}" ]]; then
  echo "::error::Container builds require the DHI_USERNAME and DHI_PASSWORD Actions secrets for dhi.io." >&2
  exit 1
fi

# Give this build its own Docker configuration outside the workspace.
config=$(mktemp -d "${RUNNER_TEMP:?}/dhi.XXXXXXXX")
trap 'rm -rf -- "$config"' EXIT
export DOCKER_CONFIG="$config"
printf '%s' "$DHI_PASSWORD" | docker login dhi.io --username "$DHI_USERNAME" --password-stdin
unset DHI_USERNAME DHI_PASSWORD
export HELM_REGISTRY_CONFIG="$config/config.json" TECK_DHI_CONFIG="$config/config.json"
"$@"
