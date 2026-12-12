#!/usr/bin/env python3
"""Prove the Keycloak RPM database layer from real docker-save archives.

Standard library only. No network access beyond the bounded
``docker buildx imagetools inspect --raw`` calls. Neither archive is
extracted to disk, modified or executed.
"""

from __future__ import annotations

import argparse
import gzip
import hashlib
import io
import json
import os
import posixpath
import re
import sqlite3
import struct
import subprocess
import sys
import tarfile
import time
import zlib

# Fail-closed caps. Tests monkeypatch these smaller; production never raises them.
MAX_SAVE_BYTES = 4 * 1024**3
MAX_LAYER_BYTES = 2 * 1024**3
MAX_SAVE_UNCOMPRESSED_BYTES = 8 * 1024**3
MAX_TAR_MEMBERS = 250_000
MAX_MANIFEST_BYTES = 16 * 1024**2
MAX_RPM_DB_BYTES = 256 * 1024**2
MAX_RPM_HEADER_BYTES = 4 * 1024**2
MAX_SAVE_SECONDS = 120.0

MAX_DOCKER_OUTPUT_BYTES = 2 * 1024**2
DOCKER_TIMEOUT_SECONDS = 120.0
READ_CHUNK = 1024 * 1024

EXPECTED_PLATFORM = ("linux", "amd64")
REQUIRED_PACKAGES = ("glibc", "glibc-common", "glibc-langpack-en")
RPM_ARCH = "x86_64"
RPMDB_PATH = "var/lib/rpm/rpmdb.sqlite"
RPMDB_DIR = "var/lib/rpm"
RPMDB_SIDECARS = ("-wal", "-shm", "-lock")
RPMDB_MONITORED = (RPMDB_PATH,) + tuple(RPMDB_PATH + suffix for suffix in RPMDB_SIDECARS)
RPMDB_ANCESTORS = ("var", "var/lib", RPMDB_DIR)
RPM_QUERY = "SELECT Name.key, Packages.blob FROM Name JOIN Packages USING(hnum) WHERE Name.key = ?"

RUNTIME_JSON_PATH = os.path.join(
    os.path.dirname(os.path.dirname(os.path.abspath(__file__))),
    "src",
    "aspire",
    "Teck.Cloud.AppHost",
    "Identity",
    "runtime.json",
)

HEX40_RE = re.compile(r"^[0-9a-f]{40}$")
HEX64_RE = re.compile(r"^[0-9a-f]{64}$")
DIGEST_RE = re.compile(r"^sha256:[0-9a-f]{64}$")
REPORT_DIGEST_RE = re.compile(r"^(?:sha256:)?([0-9a-f]{64})$")
EVR_RE = re.compile(r"^[0-9A-Za-z][0-9A-Za-z._~+-]*(?::[0-9A-Za-z][0-9A-Za-z._~+-]*)?$")
REF_RE = re.compile(r"^(?P<repository>.+)@sha256:(?P<digest>[0-9a-f]{64})$")
CONFIG_NAME_RE = re.compile(r"^([0-9a-f]{64})\.json$")
WHITEOUT_PREFIX = ".wh."
OPAQUE_MARKER = ".wh..wh..opq"
ADDED_ROOT = "opt"
ADDED_SUBTREE = "opt/keycloak"

OCI_IMAGE_MANIFEST = "application/vnd.oci.image.manifest.v1+json"
OCI_IMAGE_INDEX = "application/vnd.oci.image.index.v1+json"
DOCKER_IMAGE_MANIFEST = "application/vnd.docker.distribution.manifest.v2+json"
DOCKER_IMAGE_LIST = "application/vnd.docker.distribution.manifest.list.v2+json"
MANIFEST_MEDIA_TYPES = {OCI_IMAGE_MANIFEST, DOCKER_IMAGE_MANIFEST}
INDEX_MEDIA_TYPES = {OCI_IMAGE_INDEX, DOCKER_IMAGE_LIST}

EVIDENCE_KEYS = (
    "checkout",
    "eventSha",
    "prHead",
    "prBase",
    "imageId",
    "platform",
    "reportSha256",
    "trivyVersion",
    "policyCommit",
    "dbSnapshot",
)
TRIVY_VERSION = "0.76.2"
SEVERITIES = {"UNKNOWN", "LOW", "MEDIUM", "HIGH", "CRITICAL"}
STATUSES = {
    "fixed",
    "unknown",
    "not_affected",
    "affected",
    "will_not_fix",
    "fix_deferred",
    "end_of_life",
    "under_investigation",
}
# Native policy eligibility: only fixed HIGH/CRITICAL rows with a known fix.
ELIGIBLE_SEVERITIES = frozenset({"HIGH", "CRITICAL"})


class Denial(Exception):
    """A typed proof denial. Exit status 2."""

    def __init__(self, code: str, message: str) -> None:
        super().__init__(message)
        self.code = code
        self.message = message


def _safe_text(value: object, limit: int = 200) -> str:
    text = str(value)
    text = "".join(ch if 32 <= ord(ch) < 127 else "?" for ch in text)
    return text[:limit]


def _require(condition: bool, code: str, message: str) -> None:
    if not condition:
        raise Denial(code, _safe_text(message))


def _read_file_bytes(path: str, cap: int, code: str, label: str) -> bytes:
    """Read a regular file fully, refusing anything larger than ``cap``."""
    try:
        stat = os.stat(path)
    except OSError:
        raise Denial(code, f"{label} unavailable")
    _require(os.path.isfile(path), code, f"{label} is not a regular file")
    _require(stat.st_size <= cap, code, f"{label} exceeds the {cap} byte budget")
    try:
        with open(path, "rb") as handle:
            data = handle.read(cap + 1)
    except OSError:
        raise Denial(code, f"{label} unreadable")
    _require(len(data) <= cap, code, f"{label} exceeds the {cap} byte budget")
    return data


def _parse_json(data: bytes, code: str, label: str) -> object:
    try:
        return json.loads(data.decode("utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        raise Denial(code, f"{label} is not valid JSON: {_safe_text(exc)}")


def _normalize_member_name(name: object, code: str) -> str:
    _require(isinstance(name, str) and name, code, "archive member has no usable name")
    _require(not name.startswith("/"), code, "archive member uses an absolute path")
    normalized = posixpath.normpath(name)
    _require(
        normalized not in (".", "..")
        and not normalized.startswith("../")
        and not normalized.startswith("/"),
        code,
        "archive member escapes the archive root",
    )
    return normalized


def _is_whiteout(name: str) -> bool:
    basename = posixpath.basename(name)
    return basename.startswith(WHITEOUT_PREFIX)


def _digest_hex(value: object) -> str | None:
    """Return the bare 64-hex digest for ``sha256:`` or bare forms, else None."""
    if not isinstance(value, str):
        return None
    match = REPORT_DIGEST_RE.match(value)
    return match.group(1) if match else None


def validate_evidence_receipt(data: object, label: str) -> dict:
    _require(isinstance(data, dict), "EVIDENCE-INVALID", f"{label} is not an object")
    _require(
        set(data.keys()) == set(EVIDENCE_KEYS),
        "EVIDENCE-INVALID",
        f"{label} must carry exactly the documented receipt keys",
    )
    for key in ("checkout", "eventSha"):
        value = data.get(key)
        _require(
            isinstance(value, str) and HEX40_RE.match(value) is not None,
            "EVIDENCE-INVALID",
            f"{label}.{key} must be 40 lowercase hex characters",
        )
    _require(
        data["checkout"] == data["eventSha"],
        "EVIDENCE-BINDING-MISMATCH",
        f"{label} checkout and event SHA disagree",
    )
    pr_head = data.get("prHead")
    pr_base = data.get("prBase")
    if pr_head is None and pr_base is None:
        pass
    elif isinstance(pr_head, str) and isinstance(pr_base, str):
        _require(
            HEX40_RE.match(pr_head) is not None and HEX40_RE.match(pr_base) is not None,
            "EVIDENCE-INVALID",
            f"{label} PR head/base must be 40 lowercase hex characters",
        )
    else:
        raise Denial("EVIDENCE-INVALID", f"{label} PR head/base must both be absent or both be digests")
    image_id = data.get("imageId")
    _require(
        isinstance(image_id, str) and DIGEST_RE.match(image_id) is not None,
        "EVIDENCE-INVALID",
        f"{label}.imageId must be sha256:<64 lowercase hex>",
    )
    _require(data.get("platform") == "linux/amd64", "EVIDENCE-PLATFORM", f"{label} platform must be linux/amd64")
    report_sha = data.get("reportSha256")
    _require(
        isinstance(report_sha, str) and HEX64_RE.match(report_sha) is not None,
        "EVIDENCE-INVALID",
        f"{label}.reportSha256 must be 64 lowercase hex characters",
    )
    _require(
        data.get("trivyVersion") == TRIVY_VERSION,
        "EVIDENCE-INVALID",
        f"{label}.trivyVersion must be {TRIVY_VERSION}",
    )
    policy_commit = data.get("policyCommit")
    _require(
        policy_commit is None or (isinstance(policy_commit, str) and HEX40_RE.match(policy_commit) is not None),
        "EVIDENCE-INVALID",
        f"{label}.policyCommit must be null or 40 lowercase hex characters",
    )
    snapshot = data.get("dbSnapshot")
    _require(isinstance(snapshot, dict), "EVIDENCE-INVALID", f"{label}.dbSnapshot must be an object")
    _require(
        set(snapshot.keys()) == {"vulnerabilityManifestSha256", "javaManifestSha256"},
        "EVIDENCE-INVALID",
        f"{label}.dbSnapshot must carry exactly the two manifest digests",
    )
    for key, value in snapshot.items():
        _require(
            isinstance(value, str) and HEX64_RE.match(value) is not None,
            "EVIDENCE-INVALID",
            f"{label}.dbSnapshot.{key} must be 64 lowercase hex characters",
        )
    return data


def _bind_evidence_pair(candidate: dict, base: dict) -> dict:
    for key in ("checkout", "eventSha", "prHead", "prBase", "trivyVersion"):
        _require(
            candidate[key] == base[key],
            "EVIDENCE-BINDING-MISMATCH",
            f"candidate and base receipts disagree on {key}",
        )
    _require(
        candidate["dbSnapshot"] == base["dbSnapshot"],
        "EVIDENCE-SNAPSHOT-MISMATCH",
        "candidate and base receipts carry different frozen DB snapshots",
    )
    return candidate["dbSnapshot"]


def _read_runtime_base_image(runtime_path: str | None = None) -> str:
    path = runtime_path or RUNTIME_JSON_PATH
    data = _read_file_bytes(path, MAX_MANIFEST_BYTES, "RUNTIME-INVALID", "runtime.json")
    document = _parse_json(data, "RUNTIME-INVALID", "runtime.json")
    _require(isinstance(document, dict), "RUNTIME-INVALID", "runtime.json is not an object")
    base_image = document.get("baseImage")
    _require(isinstance(base_image, str) and base_image, "RUNTIME-INVALID", "runtime.json baseImage is missing")
    _require(REF_RE.match(base_image) is not None, "VENDOR-REF-INVALID", "baseImage must be a digest-pinned reference")
    return base_image


def _docker_raw(ref: str) -> bytes:
    """Resolve one raw manifest payload through ``docker buildx imagetools``."""
    try:
        completed = subprocess.run(
            ["docker", "buildx", "imagetools", "inspect", "--raw", ref],
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
            timeout=DOCKER_TIMEOUT_SECONDS,
            check=False,
        )
    except (OSError, subprocess.SubprocessError) as exc:
        raise Denial("VENDOR-LOOKUP-FAILED", f"vendor registry lookup unavailable: {type(exc).__name__}")
    if completed.returncode != 0:
        raise Denial(
            "VENDOR-LOOKUP-FAILED",
            f"docker buildx imagetools inspect failed with exit {completed.returncode}",
        )
    output = completed.stdout
    _require(
        len(output) <= MAX_DOCKER_OUTPUT_BYTES,
        "VENDOR-OUTPUT-BUDGET",
        f"vendor manifest exceeds the {MAX_DOCKER_OUTPUT_BYTES} byte output budget",
    )
    _require(bool(output), "VENDOR-OUTPUT-BUDGET", "vendor manifest is empty")
    return output


def _vendor_child_manifest(base_image: str) -> tuple[dict, bytes, dict]:
    """Resolve index -> exactly one linux/amd64 child manifest.

    Returns ``(tonic, child_bytes, child_document)`` where ``tonic`` carries the
    index digest, child descriptor and config descriptor.
    """
    match = REF_RE.match(base_image)
    _require(match is not None, "VENDOR-REF-INVALID", "baseImage is not digest pinned")
    repository = match.group("repository")
    pinned_digest = match.group("digest")

    index_bytes = _docker_raw(base_image)
    _require(
        hashlib.sha256(index_bytes).hexdigest() == pinned_digest,
        "VENDOR-DIGEST-MISMATCH",
        "vendor index bytes do not match the pinned reference digest",
    )
    index = _parse_json(index_bytes, "VENDOR-INDEX-INVALID", "vendor index")
    _require(isinstance(index, dict), "VENDOR-INDEX-INVALID", "vendor index is not an object")
    _require(index.get("schemaVersion") == 2, "VENDOR-INDEX-INVALID", "vendor index schemaVersion is not 2")
    manifests = index.get("manifests")
    _require(isinstance(manifests, list) and manifests, "VENDOR-INDEX-INVALID", "vendor index has no manifests")
    selected = []
    for descriptor in manifests:
        if not isinstance(descriptor, dict):
            raise Denial("VENDOR-INDEX-INVALID", "vendor index descriptor is not an object")
        platform = descriptor.get("platform")
        if isinstance(platform, dict) and (
            platform.get("os") == EXPECTED_PLATFORM[0] and platform.get("architecture") == EXPECTED_PLATFORM[1]
        ):
            selected.append(descriptor)
    _require(
        len(selected) == 1,
        "VENDOR-PLATFORM-AMBIGUOUS",
        "vendor index must contain exactly one linux/amd64 descriptor",
    )
    child_descriptor = selected[0]
    child_digest = child_descriptor.get("digest")
    child_size = child_descriptor.get("size")
    _require(
        isinstance(child_digest, str) and DIGEST_RE.match(child_digest) is not None,
        "VENDOR-INDEX-INVALID",
        "vendor child descriptor digest is malformed",
    )
    _require(
        isinstance(child_size, int) and not isinstance(child_size, bool) and child_size > 0,
        "VENDOR-INDEX-INVALID",
        "vendor child descriptor size is malformed",
    )

    child_bytes = _docker_raw(f"{repository}@sha256:{child_digest.split(':', 1)[1]}")
    _require(
        hashlib.sha256(child_bytes).hexdigest() == child_digest.split(":", 1)[1] and len(child_bytes) == child_size,
        "VENDOR-DIGEST-MISMATCH",
        "vendor child manifest bytes do not match the index descriptor digest/size",
    )
    child = _parse_json(child_bytes, "VENDOR-CHILD-INVALID", "vendor child manifest")
    _require(isinstance(child, dict), "VENDOR-CHILD-INVALID", "vendor child manifest is not an object")
    _require(child.get("schemaVersion") == 2, "VENDOR-CHILD-INVALID", "vendor child manifest schemaVersion is not 2")
    config = child.get("config")
    _require(isinstance(config, dict), "VENDOR-CHILD-INVALID", "vendor child manifest has no config descriptor")
    config_digest = config.get("digest")
    config_size = config.get("size")
    _require(
        isinstance(config_digest, str) and DIGEST_RE.match(config_digest) is not None,
        "VENDOR-CHILD-INVALID",
        "vendor config descriptor digest is malformed",
    )
    _require(
        isinstance(config_size, int) and not isinstance(config_size, bool) and config_size > 0,
        "VENDOR-CHILD-INVALID",
        "vendor config descriptor size is malformed",
    )
    layers = child.get("layers")
    _require(isinstance(layers, list) and layers, "VENDOR-CHILD-INVALID", "vendor child manifest has no layers")
    for descriptor in layers:
        _require(isinstance(descriptor, dict), "VENDOR-CHILD-INVALID", "vendor layer descriptor is not an object")
    tonic = {
        "index_digest": "sha256:" + pinned_digest,
        "child_digest": child_digest,
        "child_size": child_size,
        "config_digest": config_digest,
        "config_size": config_size,
        "layer_count": len(layers),
    }
    return tonic, child_bytes, child


class _HashingReader:
    """Read-through SHA-256/count wrapper used for compressed and uncompressed streams."""

    def __init__(self, source, cap: int, code: str) -> None:
        self._source = source
        self._cap = cap
        self._code = code
        self._hasher = hashlib.sha256()
        self.count = 0

    def read(self, size: int = -1) -> bytes:
        chunk = self._source.read(size)
        if not chunk:
            return b""
        self.count += len(chunk)
        if self.count > self._cap:
            raise Denial(self._code, f"stream exceeds the {self._cap} byte budget")
        self._hasher.update(chunk)
        return chunk

    def digest(self) -> str:
        return "sha256:" + self._hasher.hexdigest()


class SaveArchive:
    """A single-image single-config Docker save archive."""

    def __init__(self, path: str, label: str) -> None:
        self.path = path
        self.label = label
        self.deadline = time.monotonic() + MAX_SAVE_SECONDS
        self.member_total = 0
        self.uncompressed_total = 0
        self.layer_names: list[str] = []
        self.layer_diff_ids: list[str] = []
        self.layer_compressed_digests: list[str] | None = None
        self.layer_compressed_sizes: list[int] | None = None
        self.layout = ""
        self.identity_digests: set[str] = set()
        self.platform_manifest_digest: str | None = None
        self.top_index_digest: str | None = None
        self.config_bytes = b""
        self.config_digest = ""
        self.config = {}
        self.os = ""
        self.architecture = ""
        self._members: dict[str, tarfile.TarInfo] = {}
        self._raw_names: dict[str, str] = {}
        self._load()

    # -- bounded archive loading -------------------------------------------------

    def _check_deadline(self) -> None:
        if MAX_SAVE_SECONDS <= 0 or time.monotonic() > self.deadline:
            raise Denial("SAVE-TIME-BUDGET", f"{self.label} exceeded the {MAX_SAVE_SECONDS} second verification budget")

    def _count_member(self) -> None:
        self.member_total += 1
        if self.member_total > MAX_TAR_MEMBERS:
            raise Denial("SAVE-MEMBER-BUDGET", f"{self.label} exceeds the {MAX_TAR_MEMBERS} member budget")

    def _load(self) -> None:
        try:
            size = os.path.getsize(self.path)
        except OSError:
            raise Denial("SAVE-UNAVAILABLE", f"{self.label} unavailable")
        _require(os.path.isfile(self.path), "SAVE-UNAVAILABLE", f"{self.label} is not a regular file")
        _require(size <= MAX_SAVE_BYTES, "SAVE-SIZE-BUDGET", f"{self.label} exceeds the {MAX_SAVE_BYTES} byte budget")
        try:
            with tarfile.open(self.path, mode="r:") as archive:
                for member in archive:
                    self._check_deadline()
                    self._count_member()
                    name = _normalize_member_name(member.name, "SAVE-UNSUPPORTED-ARCHIVE")
                    _require(
                        member.isreg() or member.isdir(),
                        "SAVE-UNSUPPORTED-ARCHIVE",
                        f"{self.label} contains a non-regular archive member",
                    )
                    if member.isdir():
                        continue
                    _require(
                        not getattr(member, "sparse", None),
                        "SAVE-UNSUPPORTED-ARCHIVE",
                        f"{self.label} contains an unsupported sparse member",
                    )
                    _require(
                        name not in self._members,
                        "SAVE-UNSUPPORTED-ARCHIVE",
                        f"{self.label} has duplicate members",
                    )
                    self._members[name] = member
                    self._raw_names[name] = member.name
        except Denial:
            raise
        except (tarfile.TarError, OSError, EOFError) as exc:
            raise Denial("SAVE-TRUNCATED", f"{self.label} archive is truncated: {type(exc).__name__}")

        if "oci-layout" in self._members and "index.json" in self._members:
            self.layout = "oci"
            self._load_oci()
        elif "manifest.json" in self._members:
            self.layout = "classic"
            self._load_classic()
        else:
            raise Denial("SAVE-MANIFEST-MISSING", f"{self.label} has no manifest.json or OCI index.json")

    def _read_descriptor(self, descriptor: object, code: str, label: str,
                         max_size: int | None = None) -> tuple[str, str, int]:
        _require(isinstance(descriptor, dict), code, f"{label} is not a descriptor object")
        media_type = descriptor.get("mediaType")
        digest = descriptor.get("digest")
        size = descriptor.get("size")
        _require(isinstance(media_type, str) and media_type, code, f"{label} mediaType is missing")
        _require(
            isinstance(digest, str) and DIGEST_RE.match(digest) is not None,
            code,
            f"{label} digest is malformed",
        )
        _require(
            isinstance(size, int) and not isinstance(size, bool) and 0 < size
            and size <= (MAX_MANIFEST_BYTES if max_size is None else max_size),
            code,
            f"{label} size is malformed or exceeds the budget",
        )
        return media_type, digest, size

    def _blob_bytes(self, digest: str, size: int, code: str, label: str) -> bytes:
        name = "blobs/sha256/" + digest.split(":", 1)[1]
        _require(name in self._members, "SAVE-CONFIG-MISSING" if "config" in label else "SAVE-LAYER-MISSING",
                 f"{self.label} {label} blob is absent")
        data = self._read_member(name, code)
        _require(
            len(data) == size and hashlib.sha256(data).hexdigest() == digest.split(":", 1)[1],
            "SAVE-BLOB-DIGEST",
            f"{self.label} {label} blob does not match its descriptor digest/size",
        )
        return data

    def _load_oci(self) -> None:
        layout = _parse_json(self._read_member("oci-layout", "SAVE-UNSUPPORTED-ARCHIVE"), "SAVE-UNSUPPORTED-ARCHIVE",
                             f"{self.label} oci-layout")
        _require(
            isinstance(layout, dict) and layout.get("imageLayoutVersion") == "1.0.0",
            "SAVE-UNSUPPORTED-ARCHIVE",
            f"{self.label} OCI layout version is unsupported",
        )
        oci_index = _parse_json(self._read_member("index.json", "SAVE-MANIFEST-INVALID"), "SAVE-MANIFEST-INVALID",
                                f"{self.label} index.json")
        _require(isinstance(oci_index, dict), "SAVE-MANIFEST-INVALID", f"{self.label} index.json is not an object")
        _require(oci_index.get("schemaVersion") == 2, "SAVE-MANIFEST-INVALID", f"{self.label} index schema is not 2")
        top_manifests = oci_index.get("manifests")
        _require(
            isinstance(top_manifests, list) and len(top_manifests) == 1,
            "SAVE-MANIFEST-AMBIGUOUS",
            f"{self.label} index.json must describe exactly one image",
        )
        top_media_type, top_digest, top_size = self._read_descriptor(
            top_manifests[0], "SAVE-MANIFEST-INVALID", f"{self.label} index descriptor"
        )
        top_bytes = self._blob_bytes(top_digest, top_size, "SAVE-MANIFEST-INVALID", "index manifest")
        top_platform = top_manifests[0].get("platform")
        if top_media_type in MANIFEST_MEDIA_TYPES and isinstance(top_platform, dict):
            _require(
                top_platform.get("os") == EXPECTED_PLATFORM[0]
                and top_platform.get("architecture") == EXPECTED_PLATFORM[1],
                "PLATFORM-MISMATCH",
                f"{self.label} index platform is not linux/amd64",
            )

        top_document = _parse_json(top_bytes, "SAVE-MANIFEST-INVALID", f"{self.label} index manifest")
        if top_media_type in INDEX_MEDIA_TYPES or (
            isinstance(top_document, dict) and "manifests" in top_document
        ):
            child_index = top_document
            _require(
                isinstance(child_index, dict) and child_index.get("schemaVersion") == 2,
                "SAVE-MANIFEST-INVALID",
                f"{self.label} nested index is unsupported",
            )
            children = child_index.get("manifests")
            _require(isinstance(children, list) and children, "SAVE-MANIFEST-INVALID",
                     f"{self.label} nested index has no manifests")
            selected = []
            for descriptor in children:
                platform = descriptor.get("platform") if isinstance(descriptor, dict) else None
                if isinstance(platform, dict) and platform.get("os") == EXPECTED_PLATFORM[0] and platform.get(
                    "architecture"
                ) == EXPECTED_PLATFORM[1]:
                    selected.append(descriptor)
            _require(
                len(selected) == 1,
                "SAVE-MANIFEST-AMBIGUOUS",
                f"{self.label} nested index must contain exactly one linux/amd64 manifest",
            )
            child_media_type, child_digest, child_size = self._read_descriptor(
                selected[0], "SAVE-MANIFEST-INVALID", f"{self.label} platform descriptor"
            )
            _require(child_media_type in MANIFEST_MEDIA_TYPES, "SAVE-UNSUPPORTED-ARCHIVE",
                     f"{self.label} platform descriptor is not an image manifest")
            manifest_bytes = self._blob_bytes(
                child_digest, child_size, "SAVE-MANIFEST-INVALID", "platform manifest"
            )
            self.top_index_digest = top_digest
        else:
            _require(top_media_type in MANIFEST_MEDIA_TYPES, "SAVE-UNSUPPORTED-ARCHIVE",
                     f"{self.label} top-level descriptor is not an image manifest")
            manifest_bytes, child_digest, child_size = top_bytes, top_digest, top_size
            self.top_index_digest = top_digest
        self.platform_manifest_digest = child_digest

        manifest = _parse_json(manifest_bytes, "SAVE-MANIFEST-INVALID", f"{self.label} platform manifest")
        _require(isinstance(manifest, dict), "SAVE-MANIFEST-INVALID", f"{self.label} platform manifest is not an object")
        _require(manifest.get("schemaVersion") == 2, "SAVE-MANIFEST-INVALID",
                 f"{self.label} platform manifest schema is not 2")
        config_digest, config_size = self._read_descriptor(
            manifest.get("config"), "SAVE-CONFIG-INVALID", f"{self.label} config descriptor"
        )[1:]
        layer_descriptors = manifest.get("layers")
        _require(
            isinstance(layer_descriptors, list) and layer_descriptors,
            "SAVE-LAYER-AMBIGUOUS",
            f"{self.label} platform manifest lists no layers",
        )
        layer_digests: list[str] = []
        layer_sizes: list[int] = []
        for descriptor in layer_descriptors:
            _, digest, size = self._read_descriptor(
                descriptor, "SAVE-MANIFEST-INVALID", f"{self.label} layer descriptor", max_size=MAX_SAVE_BYTES
            )
            layer_digests.append(digest)
            layer_sizes.append(size)

        compat = _parse_json(self._read_member("manifest.json", "SAVE-MANIFEST-INVALID"), "SAVE-MANIFEST-INVALID",
                             f"{self.label} manifest.json")
        _require(
            isinstance(compat, list) and len(compat) == 1 and isinstance(compat[0], dict),
            "SAVE-MANIFEST-AMBIGUOUS",
            f"{self.label} manifest.json must describe exactly one image",
        )
        compat_entry = compat[0]
        compat_config = compat_entry.get("Config")
        _require(
            isinstance(compat_config, str) and _normalize_member_name(compat_config, "SAVE-MANIFEST-INVALID")
            == "blobs/sha256/" + config_digest.split(":", 1)[1],
            "SAVE-CONFIG-MISMATCH",
            f"{self.label} manifest.json config does not match the platform manifest config",
        )
        compat_layers = compat_entry.get("Layers")
        _require(
            isinstance(compat_layers, list) and len(compat_layers) == len(layer_digests),
            "SAVE-LAYER-AMBIGUOUS",
            f"{self.label} manifest.json layer count does not match the platform manifest",
        )
        for reference, digest in zip(compat_layers, layer_digests):
            _require(
                isinstance(reference, str)
                and _normalize_member_name(reference, "SAVE-MANIFEST-INVALID")
                == "blobs/sha256/" + digest.split(":", 1)[1],
                "SAVE-LAYER-AMBIGUOUS",
                f"{self.label} manifest.json layer does not match the platform manifest",
            )

        self._apply_config(
            self._blob_bytes(config_digest, config_size, "SAVE-CONFIG-INVALID", "config"),
            config_digest,
            len(layer_digests),
        )
        self.layer_names = ["blobs/sha256/" + digest.split(":", 1)[1] for digest in layer_digests]
        self.layer_compressed_digests = layer_digests
        self.layer_compressed_sizes = layer_sizes
        self.identity_digests = {
            digest for digest in (self.config_digest, self.platform_manifest_digest, self.top_index_digest) if digest
        }

    def _load_classic(self) -> None:
        manifest = self._read_member("manifest.json", "SAVE-MANIFEST-INVALID")
        document = _parse_json(manifest, "SAVE-MANIFEST-INVALID", f"{self.label} manifest.json")
        _require(
            isinstance(document, list) and len(document) == 1,
            "SAVE-MANIFEST-AMBIGUOUS",
            f"{self.label} manifest.json must describe exactly one image",
        )
        entry = document[0]
        _require(isinstance(entry, dict), "SAVE-MANIFEST-INVALID", f"{self.label} manifest entry is not an object")
        config_name = entry.get("Config")
        _require(isinstance(config_name, str), "SAVE-MANIFEST-INVALID", f"{self.label} manifest has no Config")
        config_name = _normalize_member_name(config_name, "SAVE-MANIFEST-INVALID")
        config_match = CONFIG_NAME_RE.match(config_name)
        _require(config_match is not None, "SAVE-CONFIG-INVALID", f"{self.label} config member name is malformed")
        _require(config_name in self._members, "SAVE-CONFIG-MISSING", f"{self.label} config member is absent")

        layers = entry.get("Layers")
        _require(
            isinstance(layers, list) and layers,
            "SAVE-LAYER-AMBIGUOUS",
            f"{self.label} manifest lists no layers",
        )
        _require(all(isinstance(item, str) for item in layers), "SAVE-MANIFEST-INVALID",
                 f"{self.label} layer references are malformed")
        _require(len(set(layers)) == len(layers), "SAVE-LAYER-AMBIGUOUS", f"{self.label} repeats a layer reference")
        unreferenced = set()
        for name in self._members:
            if posixpath.basename(name) == "layer.tar" and name not in layers:
                unreferenced.add(name)
        _require(not unreferenced, "SAVE-LAYER-AMBIGUOUS", f"{self.label} carries unreferenced layer members")
        for layer_name in layers:
            normalized = _normalize_member_name(layer_name, "SAVE-LAYER-MISSING")
            _require(normalized in self._members, "SAVE-LAYER-MISSING", f"{self.label} layer member is absent")
        self.layer_names = list(layers)

        config_bytes = self._read_member(config_name, "SAVE-CONFIG-INVALID")
        config_digest = "sha256:" + config_match.group(1)
        _require(
            hashlib.sha256(config_bytes).hexdigest() == config_match.group(1),
            "SAVE-CONFIG-DIGEST",
            f"{self.label} config bytes do not match the config member name",
        )
        self._apply_config(config_bytes, config_digest, len(layers))
        self.identity_digests = {self.config_digest}

    def _apply_config(self, config_bytes: bytes, config_digest: str, layer_count: int) -> None:
        config = _parse_json(config_bytes, "SAVE-CONFIG-INVALID", f"{self.label} config")
        _require(isinstance(config, dict), "SAVE-CONFIG-INVALID", f"{self.label} config is not an object")
        os_name = config.get("os")
        architecture = config.get("architecture")
        _require(isinstance(os_name, str) and os_name, "SAVE-CONFIG-INVALID", f"{self.label} config has no os")
        _require(
            isinstance(architecture, str) and architecture,
            "SAVE-CONFIG-INVALID",
            f"{self.label} config has no architecture",
        )
        rootfs = config.get("rootfs")
        _require(isinstance(rootfs, dict), "SAVE-CONFIG-INVALID", f"{self.label} config has no rootfs")
        diff_ids = rootfs.get("diff_ids")
        _require(
            isinstance(diff_ids, list) and diff_ids,
            "SAVE-CONFIG-INVALID",
            f"{self.label} config has no diff_ids",
        )
        for diff_id in diff_ids:
            _require(
                isinstance(diff_id, str) and DIGEST_RE.match(diff_id) is not None,
                "SAVE-CONFIG-INVALID",
                f"{self.label} config diff_id is malformed",
            )
        _require(
            len(diff_ids) == layer_count,
            "SAVE-LAYER-AMBIGUOUS",
            f"{self.label} manifest layer count and config diff_ids disagree",
        )
        self.config_bytes = config_bytes
        self.config_digest = config_digest
        self.config = config
        self.os = os_name
        self.architecture = architecture
        self.layer_diff_ids = list(diff_ids)
        if self.os != EXPECTED_PLATFORM[0] or self.architecture != EXPECTED_PLATFORM[1]:
            raise Denial(
                "PLATFORM-MISMATCH",
                f"{self.label} archive platform is {self.os}/{self.architecture}, expected linux/amd64",
            )

    def _read_member(self, name: str, code: str) -> bytes:
        _require(name in self._members, code, f"{self.label} member is absent")
        member = self._members[name]
        _require(
            member.size <= MAX_MANIFEST_BYTES,
            "CONFIG-SIZE-BUDGET",
            f"{self.label} member exceeds the {MAX_MANIFEST_BYTES} byte manifest/config budget",
        )
        try:
            with tarfile.open(self.path, mode="r:") as archive:
                extracted = archive.extractfile(archive.getmember(self._raw_names[name]))
                if extracted is None:
                    raise Denial(code, f"{self.label} member cannot be read")
                data = extracted.read(MAX_MANIFEST_BYTES + 1)
        except Denial:
            raise
        except (tarfile.TarError, OSError, EOFError) as exc:
            raise Denial("SAVE-TRUNCATED", f"{self.label} member read failed: {type(exc).__name__}")
        _require(
            len(data) == member.size,
            "SAVE-TRUNCATED",
            f"{self.label} member is truncated",
        )
        _require(
            len(data) <= MAX_MANIFEST_BYTES,
            "CONFIG-SIZE-BUDGET",
            f"{self.label} member exceeds the {MAX_MANIFEST_BYTES} byte manifest/config budget",
        )
        return data

    # -- layer streaming ---------------------------------------------------------

    def _layer_raw_stream(self, archive: tarfile.TarFile, index: int):
        try:
            member = archive.getmember(self._raw_names[self.layer_names[index]])
            stream = archive.extractfile(member)
        except (tarfile.TarError, OSError, EOFError) as exc:
            raise Denial("SAVE-TRUNCATED", f"{self.label} layer stream failed: {type(exc).__name__}")
        if stream is None:
            raise Denial("SAVE-TRUNCATED", f"{self.label} layer stream is unavailable")
        return member, stream

    def scan_layer(self, index: int, handler) -> str:
        try:
            with tarfile.open(self.path, mode="r:") as archive:
                return self._scan_layer_stream(archive, index, handler)
        except Denial:
            raise
        except (tarfile.TarError, OSError, EOFError) as exc:
            raise Denial("SAVE-TRUNCATED", f"{self.label} layer stream is truncated: {type(exc).__name__}")

    def _scan_layer_stream(self, archive: tarfile.TarFile, index: int, handler) -> str:
        """Stream one layer through ``handler`` and return its uncompressed DiffID.

        ``handler(name, member, extract)`` runs for every tar member; ``extract``
        returns at most ``MAX_RPM_DB_BYTES`` bytes and refuses larger content.
        """
        self._check_deadline()
        member, raw_stream = self._layer_raw_stream(archive, index)
        buffered = io.BufferedReader(raw_stream)
        try:
            magic = buffered.peek(2)[:2]
        except (OSError, EOFError) as exc:
            raise Denial("SAVE-TRUNCATED", f"{self.label} layer peek failed: {type(exc).__name__}")
        compressed = _HashingReader(buffered, MAX_SAVE_BYTES, "SAVE-TRUNCATED")
        declared_digest = None
        declared_size = None
        if self.layer_compressed_digests is not None:
            declared_digest = self.layer_compressed_digests[index]
            declared_size = self.layer_compressed_sizes[index]
        if magic == b"\x1f\x8b":
            try:
                decompressed = gzip.GzipFile(fileobj=compressed, mode="rb")
            except (OSError, EOFError) as exc:
                raise Denial("LAYER-DECOMPRESSION", f"{self.label} layer compression is unsupported: {type(exc).__name__}")
        else:
            decompressed = compressed

        hashing = _HashingReader(decompressed, MAX_LAYER_BYTES, "LAYER-SIZE-BUDGET")
        seen_members: set[str] = set()
        try:
            with tarfile.open(fileobj=hashing, mode="r|") as layer_tar:
                for layer_member in layer_tar:
                    self._check_deadline()
                    self.member_total += 1
                    if self.member_total > MAX_TAR_MEMBERS:
                        raise Denial(
                            "SAVE-MEMBER-BUDGET",
                            f"{self.label} exceeds the {MAX_TAR_MEMBERS} member budget",
                        )
                    name = _normalize_member_name(layer_member.name, "LAYER-INVALID")
                    _require(name not in seen_members, "LAYER-INVALID", "layer repeats a tar member")
                    seen_members.add(name)

                    def extract(limit: int | None = None, _member=layer_member, _tar=layer_tar):
                        limit = MAX_RPM_DB_BYTES if limit is None else limit
                        if _member.size > limit:
                            raise Denial("RPMDB-SIZE-BUDGET" if limit == MAX_RPM_DB_BYTES else "LAYER-SIZE-BUDGET",
                                         f"layer member exceeds the {limit} byte budget")
                        handle = _tar.extractfile(_member)
                        if handle is None:
                            raise Denial("LAYER-INVALID", "layer member cannot be read")
                        data = handle.read(limit + 1)
                        if len(data) > limit:
                            raise Denial("RPMDB-SIZE-BUDGET" if limit == MAX_RPM_DB_BYTES else "LAYER-SIZE-BUDGET",
                                         f"layer member exceeds the {limit} byte budget")
                        if len(data) != _member.size:
                            raise Denial("SAVE-TRUNCATED", "layer member is truncated")
                        return data

                    handler(name, layer_member, extract)
            while hashing.read(READ_CHUNK):
                self._check_deadline()
            if declared_digest is not None:
                while compressed.read(READ_CHUNK):
                    self._check_deadline()
        except Denial:
            raise
        except (tarfile.TarError, gzip.BadGzipFile, EOFError, OSError, zlib.error) as exc:
            raise Denial(
                "SAVE-TRUNCATED",
                f"{self.label} layer stream is truncated or unsupported: {type(exc).__name__}",
            )

        self.uncompressed_total += hashing.count
        _require(
            self.uncompressed_total <= MAX_SAVE_UNCOMPRESSED_BYTES,
            "SAVE-UNCOMPRESSED-BUDGET",
            f"{self.label} exceeds the {MAX_SAVE_UNCOMPRESSED_BYTES} byte uncompressed budget",
        )
        if declared_digest is not None:
            _require(
                compressed.digest() == declared_digest and compressed.count == declared_size,
                "LAYER-COMPRESSED-DIGEST",
                f"{self.label} compressed layer blob does not match its manifest descriptor digest/size",
            )
        diff_id = hashing.digest()
        _require(
            diff_id == self.layer_diff_ids[index],
            "LAYER-DIFFID",
            f"{self.label} layer {index} DiffID does not match the archive config",
        )
        return diff_id


def _decode_rpm_header(blob: bytes) -> dict:
    """Decode both real RPM header shapes: magic-prefixed and magicless."""
    _require(
        isinstance(blob, (bytes, bytearray, memoryview)),
        "RPMDB-RECORD-INVALID",
        "RPM package blob is not bytes",
    )
    blob = bytes(blob)
    _require(len(blob) <= MAX_RPM_HEADER_BYTES, "RPMDB-HEADER-BUDGET",
             f"RPM header exceeds the {MAX_RPM_HEADER_BYTES} byte budget")
    start = 0
    if blob[:4] == b"\x8e\xad\xe8\x01":
        _require(len(blob) >= 16 and blob[4:8] == b"\x00\x00\x00\x00", "RPMDB-RECORD-INVALID",
                 "RPM header magic is malformed")
        start = 8
    _require(len(blob) >= start + 8, "RPMDB-RECORD-INVALID", "RPM header is truncated")
    il, dl = struct.unpack(">II", blob[start:start + 8])
    entries_start = start + 8
    store_start = entries_start + il * 16
    _require(il <= MAX_RPM_HEADER_BYTES // 16, "RPMDB-RECORD-INVALID", "RPM header index count is implausible")
    _require(store_start <= len(blob), "RPMDB-RECORD-INVALID", "RPM header index is truncated")
    _require(store_start + dl <= len(blob), "RPMDB-RECORD-INVALID", "RPM header store is truncated")
    tags: dict[int, tuple[int, int, int]] = {}
    for position in range(il):
        offset = entries_start + position * 16
        tag, typ, data_offset, count = struct.unpack(">IIII", blob[offset:offset + 16])
        _require(tag not in tags, "RPMDB-RECORD-INVALID", "RPM header repeats a tag")
        _require(data_offset <= dl, "RPMDB-RECORD-INVALID", "RPM header entry escapes the store")
        tags[tag] = (typ, data_offset, count)

    def read_string(tag: int) -> str:
        entry = tags.get(tag)
        _require(entry is not None, "RPMDB-RECORD-INVALID", f"RPM header lacks tag {tag}")
        typ, data_offset, _count = entry
        _require(typ == 6, "RPMDB-RECORD-INVALID", f"RPM header tag {tag} is not a string")
        begin = store_start + data_offset
        end = blob.find(b"\x00", begin, store_start + dl)
        _require(end != -1, "RPMDB-RECORD-INVALID", f"RPM header tag {tag} is not terminated")
        try:
            value = blob[begin:end].decode("utf-8")
        except UnicodeDecodeError:
            raise Denial("RPMDB-RECORD-INVALID", f"RPM header tag {tag} is not UTF-8")
        _require(bool(value), "RPMDB-RECORD-INVALID", f"RPM header tag {tag} is empty")
        _require(len(value) <= 128, "RPMDB-RECORD-INVALID", f"RPM header tag {tag} is implausibly long")
        return value

    epoch = 0
    if 1003 in tags:
        typ, data_offset, count = tags[1003]
        _require(
            typ == 4 and count == 1 and data_offset + 4 <= dl,
            "RPMDB-RECORD-INVALID",
            "RPM epoch tag is malformed",
        )
        epoch = struct.unpack(">I", blob[store_start + data_offset:store_start + data_offset + 4])[0]
    record = {
        "name": read_string(1000),
        "version": read_string(1001),
        "release": read_string(1002),
        "arch": read_string(1022),
        "epoch": epoch,
    }
    for key in ("version", "release"):
        _require(EVR_RE.match(record[key]) is not None, "RPMDB-EVR-INVALID", f"RPM {key} is malformed")
    return record


def _normalized_evr(record: dict) -> str:
    base = f"{record['version']}-{record['release']}"
    return base if record["epoch"] == 0 else f"{record['epoch']}:{base}"


def _load_rpm_records(db_bytes: bytes, label: str) -> dict:
    _require(len(db_bytes) >= 20, "RPMDB-INVALID", f"{label} database is truncated")
    payload = bytearray(db_bytes)
    header = bytes(payload[18:20])
    if header == b"\x02\x02":
        payload[18] = 1
        payload[19] = 1
    elif b"\x02" in header:
        raise Denial("RPMDB-WAL-UNSUPPORTED", f"{label} database carries an unsupported WAL header state")
    connection = sqlite3.connect(":memory:")
    try:
        try:
            connection.deserialize(bytes(payload))
        except sqlite3.Error as exc:
            raise Denial("RPMDB-INVALID", f"{label} database cannot be deserialized: {_safe_text(exc)}")
        records: dict[str, dict] = {}
        for package in REQUIRED_PACKAGES:
            try:
                rows = connection.execute(RPM_QUERY, (package,)).fetchall()
            except sqlite3.Error as exc:
                raise Denial("RPMDB-INVALID", f"{label} RPM query failed: {_safe_text(exc)}")
            _require(rows, "RPMDB-RECORD-MISSING", f"{label} has no record for {package}")
            _require(len(rows) == 1, "RPMDB-RECORD-AMBIGUOUS", f"{label} has ambiguous records for {package}")
            key, blob = rows[0]
            _require(key == package, "RPMDB-RECORD-INVALID", f"{label} record name does not match the query")
            _require(
                isinstance(blob, (bytes, bytearray, memoryview)),
                "RPMDB-RECORD-INVALID",
                f"{label} {package} blob is not bytes",
            )
            blob = bytes(blob)
            _require(
                len(blob) <= MAX_RPM_HEADER_BYTES,
                "RPMDB-HEADER-BUDGET",
                f"{label} {package} header exceeds the {MAX_RPM_HEADER_BYTES} byte budget",
            )
            record = _decode_rpm_header(blob)
            _require(record["name"] == package, "RPMDB-RECORD-INVALID", f"{label} {package} header name disagrees")
            _require(record["arch"] == RPM_ARCH, "RPMDB-ARCH-MISMATCH", f"{label} {package} architecture is not x86_64")
            records[package] = {
                "evr": _normalized_evr(record),
                "arch": record["arch"],
            }
        return records
    finally:
        connection.close()


def _monitored_target(name: str) -> tuple[str | None, bool]:
    if name in RPMDB_MONITORED or name in RPMDB_ANCESTORS:
        return name, False
    basename = posixpath.basename(name)
    if basename.startswith(WHITEOUT_PREFIX):
        parent = posixpath.dirname(name)
        target = parent if basename == OPAQUE_MARKER else posixpath.join(parent, basename[len(WHITEOUT_PREFIX):])
        if target in RPMDB_MONITORED or target in RPMDB_ANCESTORS:
            return target, True
    return None, False


def _scan_rpmdb(archive: SaveArchive) -> dict:
    """Stream the vendor prefix and locate the effective RPM database layer."""
    found_index: int | None = None
    found_diff_id: str | None = None
    db_bytes: bytes | None = None
    wal_size: int | None = None

    for index in range(len(archive.layer_diff_ids)):
        layer_hits: list[str] = []
        layer_db: bytes | None = None
        layer_wal: int | None = None

        def handler(name: str, member: tarfile.TarInfo, extract) -> None:
            nonlocal layer_db, layer_wal
            target, is_whiteout = _monitored_target(name)
            if target is None:
                return
            layer_hits.append(target)
            if is_whiteout:
                raise Denial("RPMDB-CHANGED-LATER", f"{archive.label} whiteouts an RPM database path")
            if member.issym() or member.islnk() or member.ischr() or member.isblk() or member.isfifo():
                raise Denial("RPMDB-PATH-UNSUPPORTED", f"{archive.label} RPM database path is a link or special file")
            if name in RPMDB_ANCESTORS:
                _require(
                    member.isdir(),
                    "RPMDB-PATH-UNSUPPORTED",
                    f"{archive.label} RPM database ancestor is not a directory",
                )
                return
            _require(
                not _is_whiteout(name),
                "RPMDB-CHANGED-LATER",
                f"{archive.label} whiteouts an RPM database path",
            )
            if name == RPMDB_PATH:
                _require(
                    member.isreg(),
                    "RPMDB-PATH-UNSUPPORTED",
                    f"{archive.label} rpmdb.sqlite is not a regular file",
                )
                layer_db = extract(MAX_RPM_DB_BYTES)
                return
            if member.issym() or member.islnk() or not member.isreg():
                raise Denial("RPMDB-SIDECAR-INVALID", f"{archive.label} RPM database sidecar is not a regular file")
            size = member.size
            _require(size <= MAX_RPM_DB_BYTES, "RPMDB-SIZE-BUDGET",
                     f"{archive.label} RPM database sidecar exceeds the budget")
            if name == RPMDB_PATH + "-wal":
                layer_wal = size

        archive.scan_layer(index, handler)
        if layer_db is not None:
            _require(
                layer_wal is not None,
                "RPMDB-WAL-MISSING",
                f"{archive.label} RPM database layer has no rpmdb.sqlite-wal",
            )
            # A vendor base may legitimately replace its RPM database in a later
            # layer; the latest supplied database is the effective one.
            found_index = index
            found_diff_id = archive.layer_diff_ids[index]
            db_bytes = layer_db
            wal_size = layer_wal
        elif found_index is not None and layer_hits:
            raise Denial("RPMDB-CHANGED-LATER", f"{archive.label} changes the RPM database after it is supplied")
        elif found_index is None:
            sidecars = [hit for hit in layer_hits if hit in RPMDB_MONITORED and hit != RPMDB_PATH]
            _require(
                not sidecars,
                "RPMDB-SIDECAR-INVALID",
                f"{archive.label} carries RPM database sidecars without a database",
            )

    _require(db_bytes is not None, "RPMDB-MISSING", f"{archive.label} has no var/lib/rpm/rpmdb.sqlite layer")
    _require(wal_size == 0, "RPMDB-WAL-NONEMPTY", f"{archive.label} RPM database WAL is not empty")
    return {
        "layer_index": found_index,
        "layer_diff_id": found_diff_id,
        "db_sha256": "sha256:" + hashlib.sha256(db_bytes).hexdigest(),
        "records": _load_rpm_records(db_bytes, f"{archive.label} RPM database"),
    }


def _validate_added_layer(archive: SaveArchive, index: int) -> None:
    def handler(name: str, member: tarfile.TarInfo, extract) -> None:
        basename = posixpath.basename(name)
        if basename == OPAQUE_MARKER:
            raise Denial("ADDED-LAYER-OPAQUE", "added layer contains an opaque directory marker")
        if basename.startswith(WHITEOUT_PREFIX):
            raise Denial("ADDED-LAYER-WHITEOUT", "added layer contains a whiteout entry")
        if member.issym() or member.islnk():
            raise Denial("ADDED-LAYER-LINK", "added layer contains a link entry")
        if member.ischr() or member.isblk() or member.isfifo():
            raise Denial("ADDED-LAYER-SPECIAL", "added layer contains a special entry")
        _require(
            member.isreg() or member.isdir(),
            "ADDED-LAYER-SPECIAL",
            "added layer contains an unsupported entry",
        )
        if name in (ADDED_ROOT, ADDED_SUBTREE):
            _require(member.isdir(), "ADDED-LAYER-INVALID", "added layer places a file at an opt ancestor")
            return
        _require(
            name.startswith(ADDED_SUBTREE + "/"),
            "ADDED-LAYER-PATH",
            "added layer writes outside opt/keycloak",
        )

    archive.scan_layer(index, handler)


def _load_report(path: str, label: str) -> tuple[bytes, dict]:
    raw = _read_file_bytes(path, MAX_MANIFEST_BYTES, "REPORT-INVALID", label)
    document = _parse_json(raw, "REPORT-INVALID", label)
    _require(isinstance(document, dict), "REPORT-INVALID", f"{label} is not an object")
    schema = document.get("SchemaVersion")
    _require(
        isinstance(schema, int) and not isinstance(schema, bool) and schema == 2,
        "REPORT-INVALID",
        f"{label} SchemaVersion is not 2",
    )
    _require(isinstance(document.get("Metadata"), dict), "REPORT-INVALID", f"{label} has no Metadata object")
    _require(isinstance(document.get("Results"), list) and document["Results"], "REPORT-INVALID",
             f"{label} has no Results rows")
    return raw, document


def _report_image_id(value: object) -> str | None:
    digest = _digest_hex(value)
    return "sha256:" + digest if digest else None


def _validate_report_binding(report: dict, evidence: dict, archive: SaveArchive, label: str) -> None:
    metadata = report["Metadata"]
    image_id = _report_image_id(metadata.get("ImageID"))
    _require(image_id is not None, "REPORT-IMAGE-ID", f"{label} ImageID is malformed")
    _require(
        image_id == evidence["imageId"],
        "REPORT-IMAGE-ID",
        f"{label} ImageID does not match the bound evidence receipt",
    )
    diff_ids = metadata.get("DiffIDs")
    _require(isinstance(diff_ids, list), "REPORT-DIFFIDS", f"{label} Metadata.DiffIDs is missing")
    for diff_id in diff_ids:
        _require(
            isinstance(diff_id, str) and DIGEST_RE.match(diff_id) is not None,
            "REPORT-DIFFIDS",
            f"{label} Metadata.DiffIDs entry is malformed",
        )
    _require(
        diff_ids == archive.layer_diff_ids,
        "REPORT-DIFFIDS",
        f"{label} Metadata.DiffIDs does not match the archive config",
    )
    image_config = metadata.get("ImageConfig")
    _require(isinstance(image_config, dict), "REPORT-PLATFORM", f"{label} Metadata.ImageConfig is missing")
    _require(
        image_config.get("os") == EXPECTED_PLATFORM[0]
        and image_config.get("architecture") == EXPECTED_PLATFORM[1],
        "REPORT-PLATFORM",
        f"{label} Metadata.ImageConfig is not linux/amd64",
    )
    os_metadata = metadata.get("OS")
    _require(isinstance(os_metadata, dict), "REPORT-OS", f"{label} Metadata.OS is missing")
    for key in ("Family", "Name"):
        value = os_metadata.get(key)
        _require(isinstance(value, str) and value, "REPORT-OS", f"{label} Metadata.OS.{key} is missing")


def _report_package_rows(report: dict, label: str) -> dict[str, list[dict]]:
    rows_by_package: dict[str, list[dict]] = {package: [] for package in REQUIRED_PACKAGES}
    os_pkgs_seen = False
    identities: set[tuple] = set()
    for result in report["Results"]:
        _require(isinstance(result, dict), "REPORT-INVALID", f"{label} result row is not an object")
        target = result.get("Target")
        _require(isinstance(target, str) and target, "REPORT-INVALID", f"{label} result row has no Target")
        row_class = result.get("Class")
        _require(row_class in ("os-pkgs", "lang-pkgs"), "REPORT-INVALID", f"{label} result row has an unknown Class")
        row_type = result.get("Type")
        _require(isinstance(row_type, str) and row_type, "REPORT-INVALID", f"{label} result row has no Type")
        if row_class == "os-pkgs":
            os_pkgs_seen = True
        findings = result.get("Vulnerabilities")
        if findings is None:
            continue
        _require(isinstance(findings, list), "REPORT-INVALID", f"{label} Vulnerabilities is not a list")
        for finding in findings:
            _require(isinstance(finding, dict), "REPORT-INVALID", f"{label} finding row is not an object")
            for key in ("VulnerabilityID", "PkgName", "InstalledVersion"):
                value = finding.get(key)
                _require(
                    isinstance(value, str) and value,
                    "REPORT-INVALID",
                    f"{label} finding row has no {key}",
                )
            _require(finding.get("Severity") in SEVERITIES, "REPORT-INVALID", f"{label} finding Severity is unknown")
            status = finding.get("Status")
            if status is None or status == "":
                status = "unknown"
            _require(status in STATUSES, "REPORT-INVALID", f"{label} finding Status is unknown")
            for key in ("FixedVersion", "PkgID", "PkgPath"):
                if key in finding and finding[key] is not None:
                    _require(isinstance(finding[key], str), "REPORT-INVALID", f"{label} finding {key} is not a string")
            layer = finding.get("Layer")
            if layer is not None:
                _require(isinstance(layer, dict), "REPORT-INVALID", f"{label} finding Layer is not an object")
                diff_id = layer.get("DiffID")
                if diff_id is not None:
                    _require(
                        isinstance(diff_id, str) and DIGEST_RE.match(diff_id) is not None,
                        "REPORT-INVALID",
                        f"{label} finding Layer.DiffID is malformed",
                    )
            identity = (
                target,
                row_class,
                row_type,
                finding["VulnerabilityID"],
                finding["PkgName"],
                finding["InstalledVersion"],
                finding.get("FixedVersion") or "",
            )
            _require(identity not in identities, "REPORT-AMBIGUOUS", f"{label} repeats a finding identity")
            identities.add(identity)
            if row_class == "os-pkgs" and row_type == "redhat" and finding["PkgName"] in REQUIRED_PACKAGES:
                rows_by_package[finding["PkgName"]].append(finding)
    _require(os_pkgs_seen, "REPORT-INVALID", f"{label} has no os-pkgs result")
    return rows_by_package


def _finding_tuple(row: dict) -> tuple[str, str, str, str]:
    """The exact finding identity that must be present in both reports."""
    return (
        row["VulnerabilityID"],
        row["PkgName"],
        row["InstalledVersion"],
        row.get("FixedVersion") or "",
    )


def _eligible_finding(row: dict) -> bool:
    """Whether a required-package row blocks under the native policy.

    Only HIGH/CRITICAL rows that are fixed and carry a nonempty fixed version
    are eligible for finding attribution. Ineligible rows are still validated;
    they never attribute and never create a one-sided denial.
    """
    if row.get("Severity") not in ELIGIBLE_SEVERITIES:
        return False
    if row.get("Status") != "fixed":
        return False
    fixed_version = row.get("FixedVersion")
    return isinstance(fixed_version, str) and bool(fixed_version)


def _index_side_rows(
    rows_by_package: dict[str, list[dict]],
    records: dict,
    archive: SaveArchive,
    vendor_prefix: list[str],
    db_layer_index: int,
    label: str,
) -> dict[str, dict[tuple[str, str, str, str], str | None]]:
    """Validate one side's required-package rows and index the eligible ones.

    Every required-package row is validated (single installed version, EVR
    match, ordered DiffID inside the shared vendor prefix and at or before the
    effective RPM database layer). Only native-policy-eligible rows are indexed
    by finding tuple for attribution.
    """
    indexed: dict[str, dict[tuple, str | None]] = {package: {} for package in REQUIRED_PACKAGES}
    for package in REQUIRED_PACKAGES:
        rows = rows_by_package[package]
        if not rows:
            continue
        versions = {row["InstalledVersion"] for row in rows}
        _require(
            len(versions) == 1,
            "REPORT-PACKAGE-AMBIGUOUS",
            f"{label} reports different installed versions for {package}",
        )
        _require(
            next(iter(versions)) == records[package]["evr"],
            "REPORT-PACKAGE-MISMATCH",
            f"{label} InstalledVersion for {package} does not match the RPM database",
        )
        for row in rows:
            layer = row.get("Layer")
            diff_id = None if layer is None else layer.get("DiffID")
            if diff_id is not None:
                _require(
                    diff_id in archive.layer_diff_ids,
                    "REPORT-LAYER-MISMATCH",
                    f"{label} Layer.DiffID for {package} is not an ordered image DiffID",
                )
                _require(
                    diff_id in vendor_prefix,
                    "REPORT-LAYER-MISMATCH",
                    f"{label} Layer.DiffID for {package} is outside the shared vendor prefix",
                )
                _require(
                    archive.layer_diff_ids.index(diff_id) <= db_layer_index,
                    "REPORT-LAYER-MISMATCH",
                    f"{label} Layer.DiffID for {package} is after the RPM database layer",
                )
            if not _eligible_finding(row):
                continue
            finding = _finding_tuple(row)
            _require(
                finding not in indexed[package],
                "REPORT-AMBIGUOUS",
                f"{label} repeats a {package} finding tuple",
            )
            indexed[package][finding] = diff_id
    return indexed


def _attribute_findings(
    candidate_rows: dict[str, list[dict]],
    base_rows: dict[str, list[dict]],
    candidate_db: dict,
    base_db: dict,
    candidate_archive: SaveArchive,
    base_archive: SaveArchive,
) -> tuple[str, int]:
    """Require exact two-sided eligible-finding attribution and return ``(mode, counts)``.

    ``counts`` counts each eligible finding tuple attributed on both reports
    once; it never counts the same tuple twice for the two sides. Ineligible
    rows never participate in attribution or one-sided denial.
    """
    vendor_prefix = base_archive.layer_diff_ids
    candidate_index = _index_side_rows(
        candidate_rows,
        candidate_db["records"],
        candidate_archive,
        vendor_prefix,
        candidate_db["layer_index"],
        "candidate report",
    )
    base_index = _index_side_rows(
        base_rows,
        base_db["records"],
        base_archive,
        vendor_prefix,
        base_db["layer_index"],
        "base report",
    )
    if not any(candidate_index[package] or base_index[package] for package in REQUIRED_PACKAGES):
        # Neither report carries an eligible required-package finding: prove
        # the RPM database layer only and never claim finding attribution.
        return "rpm-only", 0
    counts = 0
    for package in REQUIRED_PACKAGES:
        candidate_findings = candidate_index[package]
        base_findings = base_index[package]
        if bool(candidate_findings) != bool(base_findings):
            raise Denial(
                "RPM-JOIN-ONE-SIDED",
                f"{package} eligible findings are present in only one report",
            )
        _require(
            set(candidate_findings) == set(base_findings),
            "RPM-JOIN-MISMATCH",
            f"candidate and base reports disagree on the {package} eligible finding tuples",
        )
        for finding, candidate_layer in candidate_findings.items():
            base_layer = base_findings[finding]
            if candidate_layer is not None and base_layer is not None:
                _require(
                    candidate_layer == base_layer,
                    "REPORT-LAYER-MISMATCH",
                    f"candidate and base reports disagree on the {package} finding layer",
                )
            counts += 1
    return "finding-attribution", counts


def verify_provenance(
    *,
    candidate_save: str,
    base_save: str,
    candidate_report: str,
    base_report: str,
    candidate_evidence: str,
    base_evidence: str,
    runtime_path: str | None = None,
) -> dict:
    candidate_receipt = validate_evidence_receipt(
        _parse_json(
            _read_file_bytes(candidate_evidence, MAX_MANIFEST_BYTES, "EVIDENCE-INVALID", "candidate evidence receipt"),
            "EVIDENCE-INVALID",
            "candidate evidence receipt",
        ),
        "candidate evidence receipt",
    )
    base_receipt = validate_evidence_receipt(
        _parse_json(
            _read_file_bytes(base_evidence, MAX_MANIFEST_BYTES, "EVIDENCE-INVALID", "base evidence receipt"),
            "EVIDENCE-INVALID",
            "base evidence receipt",
        ),
        "base evidence receipt",
    )
    snapshot = _bind_evidence_pair(candidate_receipt, base_receipt)

    base_image = _read_runtime_base_image(runtime_path)
    vendor, _child_bytes, child = _vendor_child_manifest(base_image)

    base_save_archive = SaveArchive(base_save, "base save")
    candidate_save_archive = SaveArchive(candidate_save, "candidate save")

    _require(
        base_save_archive.config_digest == vendor["config_digest"]
        and len(base_save_archive.config_bytes) == vendor["config_size"],
        "VENDOR-CONFIG-MISMATCH",
        "base archive config does not match the vendor platform manifest config descriptor",
    )
    _require(
        len(base_save_archive.layer_diff_ids) == vendor["layer_count"],
        "VENDOR-LAYER-COUNT",
        "base archive layer count does not match the vendor platform manifest",
    )
    if base_save_archive.layout == "oci":
        _require(
            base_save_archive.top_index_digest == vendor["index_digest"]
            and base_save_archive.platform_manifest_digest == vendor["child_digest"],
            "VENDOR-DIGEST-MISMATCH",
            "base OCI index/platform manifest digests do not match the vendor registry chain",
        )
        child_layer_digests = [descriptor["digest"] for descriptor in child["layers"]]
        _require(
            base_save_archive.layer_compressed_digests == child_layer_digests,
            "VENDOR-LAYER-MISMATCH",
            "base layer blobs do not match the vendor platform manifest layer digests",
        )

    _require(
        len(candidate_save_archive.layer_diff_ids) == len(base_save_archive.layer_diff_ids) + 1,
        "PREFIX-MISMATCH",
        "candidate must add exactly one layer to the vendor prefix",
    )
    _require(
        candidate_save_archive.layer_diff_ids[:-1] == base_save_archive.layer_diff_ids,
        "PREFIX-MISMATCH",
        "candidate layers do not begin with the verified vendor prefix DiffIDs",
    )
    if candidate_save_archive.layer_compressed_digests is not None:
        _require(
            base_save_archive.layer_compressed_digests is not None
            and candidate_save_archive.layer_compressed_digests[:-1]
            == base_save_archive.layer_compressed_digests,
            "PREFIX-MISMATCH",
            "candidate compressed layer blobs do not begin with the verified vendor prefix",
        )

    _require(
        candidate_receipt["imageId"] in candidate_save_archive.identity_digests,
        "EVIDENCE-IMAGE-ID",
        "candidate evidence imageId does not bind the candidate archive manifest/config",
    )
    _require(
        base_receipt["imageId"] in base_save_archive.identity_digests,
        "EVIDENCE-IMAGE-ID",
        "base evidence imageId does not bind the base archive manifest/config",
    )

    candidate_report_bytes, candidate_report_document = _load_report(candidate_report, "candidate report")
    base_report_bytes, base_report_document = _load_report(base_report, "base report")
    _require(
        hashlib.sha256(candidate_report_bytes).hexdigest() == candidate_receipt["reportSha256"],
        "EVIDENCE-REPORT-HASH",
        "candidate report bytes do not match the bound receipt digest",
    )
    _require(
        hashlib.sha256(base_report_bytes).hexdigest() == base_receipt["reportSha256"],
        "EVIDENCE-REPORT-HASH",
        "base report bytes do not match the bound receipt digest",
    )
    _validate_report_binding(candidate_report_document, candidate_receipt, candidate_save_archive, "candidate report")
    _validate_report_binding(base_report_document, base_receipt, base_save_archive, "base report")
    _require(
        candidate_report_document["Metadata"].get("OS") == base_report_document["Metadata"].get("OS"),
        "REPORT-OS-MISMATCH",
        "candidate and base reports describe different OS metadata",
    )

    _validate_added_layer(candidate_save_archive, len(candidate_save_archive.layer_diff_ids) - 1)
    candidate_db = _scan_rpmdb(candidate_save_archive)
    base_db = _scan_rpmdb(base_save_archive)
    _require(
        candidate_db["records"] == base_db["records"],
        "BASE-RECORD-MISMATCH",
        "candidate and base RPM records disagree",
    )

    candidate_rows = _report_package_rows(candidate_report_document, "candidate report")
    base_rows = _report_package_rows(base_report_document, "base report")
    mode, counts = _attribute_findings(
        candidate_rows,
        base_rows,
        candidate_db,
        base_db,
        candidate_save_archive,
        base_save_archive,
    )

    packages = [
        {
            "name": package,
            "evr": candidate_db["records"][package]["evr"],
            "arch": candidate_db["records"][package]["arch"],
            "layer_diff_id": candidate_db["layer_diff_id"],
            "db_sha256": candidate_db["db_sha256"],
        }
        for package in REQUIRED_PACKAGES
    ]
    return {
        "packages": packages,
        "db_snapshot": snapshot,
        "mode": mode,
        "counts": counts,
        "db_layer_index": candidate_db["layer_index"],
        "db_sha256": candidate_db["db_sha256"],
        "vendor": vendor,
        "layout": {"candidate": candidate_save_archive.layout, "base": base_save_archive.layout},
    }


class _UsageError(Exception):
    pass


class _ArgumentParser(argparse.ArgumentParser):
    def error(self, message: str) -> None:  # pragma: no cover - exercised through main
        raise _UsageError(message)


def _build_parser() -> argparse.ArgumentParser:
    parser = _ArgumentParser(description="Prove the Keycloak RPM database layer from docker-save archives")
    parser.add_argument("--candidate-save", required=True)
    parser.add_argument("--base-save", required=True)
    parser.add_argument("--candidate-report", required=True)
    parser.add_argument("--base-report", required=True)
    parser.add_argument("--image-evidence", required=True)
    parser.add_argument("--base-evidence", required=True)
    return parser


def main(argv: list[str] | None = None) -> int:
    try:
        arguments = _build_parser().parse_args(argv)
    except _UsageError as exc:
        print(f"Keycloak RPM layer proof FAIL INTERNAL: invalid usage: {_safe_text(exc)}")
        return 1
    try:
        result = verify_provenance(
            candidate_save=arguments.candidate_save,
            base_save=arguments.base_save,
            candidate_report=arguments.candidate_report,
            base_report=arguments.base_report,
            candidate_evidence=arguments.image_evidence,
            base_evidence=arguments.base_evidence,
        )
    except Denial as denial:
        print(f"Keycloak RPM layer proof FAIL {denial.code}: {denial.message}")
        return 2
    except Exception as exc:  # noqa: BLE001 - unexpected internal failure is exit 1
        print(f"Keycloak RPM layer proof FAIL INTERNAL: unexpected {_safe_text(type(exc).__name__)}")
        return 1

    print("Keycloak RPM layer proof PASS")
    print(f"mode={result['mode']}")
    for package in result["packages"]:
        print(
            f"package={package['name']} evr={package['evr']} arch={package['arch']} "
            f"layerDiffId={package['layer_diff_id']} dbSha256={package['db_sha256']}"
        )
    snapshot = result["db_snapshot"]
    print(
        f"dbSnapshot=vulnerability={snapshot['vulnerabilityManifestSha256']} "
        f"java={snapshot['javaManifestSha256']} counts={result['counts']}"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
