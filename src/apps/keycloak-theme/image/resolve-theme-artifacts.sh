#!/bin/sh
set -eu

primary=https://repo.maven.apache.org/maven2
mirror=https://maven-central.storage-download.googleapis.com/maven2
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

build_theme() {
    # Never carry partial downloads or failed lookups into the mirror attempt.
    rm -rf dist_keycloak || return 1
    cat > "$scratch/settings.xml" <<EOF || return 1
<settings><mirrors><mirror>
    <id>teck-central</id><mirrorOf>central</mirrorOf><url>$1</url>
</mirror></mirrors></settings>
EOF
    KEYCLOAKIFY_USE_DEFAULT_MAVEN_REPO=true \
        MAVEN_ARGS="-B -C -U -s $scratch/settings.xml -Dmaven.repo.local=$scratch/$2" \
        bun run build:theme
}

endpoint=$primary
if build_theme "$primary" primary > "$scratch/maven.log" 2>&1; then
    cat "$scratch/maven.log"
else
    cat "$scratch/maven.log" >&2
    grep -Fq "from/to teck-central ($primary): status code: 429" "$scratch/maven.log" || exit 1
    echo 'Maven Central throttled; trying Central mirror'
    endpoint=$mirror
    build_theme "$mirror" mirror
fi
test -s dist_keycloak/teck-keycloak-theme.jar

# Keycloak 26.8.2 bundles Guava 33.6.0-jre; replace its bytes with the upstream
# fix for CVE-2026-102554. Quarkus references the original filename at runtime.
guava_name=guava-33.7.2-jre.jar
guava_path="com/google/guava/guava/33.7.2-jre/$guava_name"

download="$scratch/$guava_name"
fetch_guava() {
    curl --fail --silent --show-error --location --connect-timeout 15 --max-time 90 \
        --write-out '%{http_code}' --output "$download" "$1/$guava_path"
}

status=$(fetch_guava "$endpoint") || {
    [ "$endpoint" = "$primary" ] && [ "$status" = 429 ] || exit 1
    status=$(fetch_guava "$mirror")
}
[ "$status" = 200 ]
printf '%s  %s\n' 'b530942257fb935f8b2cfaa5f8eb5bd59c555fd8e8d01b8ce98912e077ea606c' "$download" | sha256sum --check
mv "$download" "/source/$guava_name"
