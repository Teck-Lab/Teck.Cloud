#!/bin/sh
set -eu

invalid_port() {
    echo 'TECK_TEST_MAVEN_PORT must be a decimal port in 1..65535' >&2
    exit 1
}

primary=https://repo.maven.apache.org/maven2
mirror=https://maven-central.storage-download.googleapis.com/maven2
port=${TECK_TEST_MAVEN_PORT:-}
if [ -n "$port" ]; then
    case "$port" in
        *[!0123456789]*) invalid_port ;;
    esac
    # Strip leading zeros before checking the range and building the URLs.
    port=${port#"${port%%[!0]*}"}
    if [ -z "$port" ] || [ "${#port}" -gt 5 ] || [ "$port" -gt 65535 ]; then
        invalid_port
    fi
    primary="http://127.0.0.1:$port/primary/maven2"
    mirror="http://127.0.0.1:$port/mirror/maven2"
fi

scratch=$(mktemp -d /tmp/teck-theme.XXXXXXXXXX)
trap 'rm -rf "$scratch"' EXIT
trap 'exit 1' HUP INT TERM

build_theme() (
    attempt="$scratch/$1"
    mkdir -p "$attempt/repository" || exit "$?"
    cat > "$attempt/settings.xml" <<EOF || exit "$?"
<settings>
  <mirrors>
    <mirror>
      <id>teck-central-$1</id>
      <mirrorOf>central</mirrorOf>
      <url>$2</url>
    </mirror>
  </mirrors>
</settings>
EOF

    # Discard stale or partial output without touching the prebuilt Vite input.
    rm -rf dist_keycloak || exit "$?"
    status=0
    # Let MAVEN_ARGS select the repo instead of Keycloakify's own cache.
    KEYCLOAKIFY_USE_DEFAULT_MAVEN_REPO=true \
        MAVEN_ARGS="-B -C -U -s $attempt/settings.xml -Dmaven.repo.local=$attempt/repository" \
        bun run build:theme > "$attempt/build.log" 2>&1 || status=$?
    cat "$attempt/build.log" || exit "$?"
    exit "$status"
)

primary_was_throttled() {
    # Match the endpoint and status in the same Maven Resolver error clause.
    LC_ALL=C awk -v url="$primary" '
        BEGIN { throttled = "(" url "): status code: 429" }
        /^\[ERROR\][[:blank:]]/ {
            detail = $0
            while (match(detail, /[[:blank:]]Could not transfer (artifact|metadata) [^[:space:]]+ from\/to [^[:space:]]+ /)) {
                detail = substr(detail, RSTART + RLENGTH)
                if (index(detail, throttled) == 1 &&
                    substr(detail, length(throttled) + 1) ~ /^([,[:space:]]|$)/) {
                    found = 1
                    exit
                }
            }
        }
        END { exit !found }
    ' "$scratch/primary/build.log"
}

endpoint=$primary
build_theme primary "$endpoint" || {
    maven_status=$?
    if ! primary_was_throttled; then
        exit "$maven_status"
    fi
    echo 'Maven Central throttled; trying Central mirror'
    endpoint=$mirror
    build_theme mirror "$endpoint"
}
test -s dist_keycloak/teck-keycloak-theme.jar

# Keycloak 26.8.2 bundles Guava 33.6.0-jre; replace its bytes with the upstream
# fix for CVE-2026-102554. Quarkus references the original filename at runtime.
guava_name=guava-33.7.2-jre.jar
guava_path="com/google/guava/guava/33.7.2-jre/$guava_name"

fetch_guava() {
    download_dir=$(mktemp -d "$scratch/guava.XXXXXXXXXX") || return "$?"
    download="$download_dir/$guava_name"
    http_code=$(curl --fail --silent --show-error --location --connect-timeout 15 --max-time 90 \
        --write-out '%{http_code}' --output "$download" "$1/$guava_path") || return "$?"
    if [ "$http_code" != 200 ]; then
        printf 'Unexpected HTTP status while downloading %s: %s\n' "$guava_name" "$http_code" >&2
        return 1
    fi
}

http_code=
fetch_guava "$endpoint" || {
    curl_status=$?
    if [ "$endpoint" != "$primary" ] || [ "$http_code" != 429 ]; then
        exit "$curl_status"
    fi
    echo 'Maven Central throttled Guava; trying Central mirror'
    fetch_guava "$mirror"
}
printf '%s  %s\n' 'b530942257fb935f8b2cfaa5f8eb5bd59c555fd8e8d01b8ce98912e077ea606c' "$download" | sha256sum --check
mv "$download" "/source/$guava_name"
