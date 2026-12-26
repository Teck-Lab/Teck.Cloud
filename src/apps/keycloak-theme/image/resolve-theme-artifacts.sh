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

if build_theme "$primary" primary > "$scratch/maven.log" 2>&1; then
    cat "$scratch/maven.log"
else
    cat "$scratch/maven.log" >&2
    grep -Fq -e "from/to teck-central ($primary): status code: 429" \
        -e "from/to teck-central ($primary): HTTP Status: 429" "$scratch/maven.log" || exit 1
    echo 'Maven Central throttled; trying Central mirror'
    build_theme "$mirror" mirror
fi
test -s dist_keycloak/teck-keycloak-theme.jar
