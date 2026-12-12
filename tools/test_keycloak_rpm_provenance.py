#!/usr/bin/env python3
"""Behavioral tests for tools/check-keycloak-rpm-provenance.py.

Every fixture here is synthetic. It is a deterministic stand-in for real
docker-save archives and Trivy reports; it is never hosted evidence.
"""

from __future__ import annotations

import contextlib
import gzip
import hashlib
import importlib.util
import io
import json
import os
import shutil
import sqlite3
import struct
import subprocess
import sys
import tarfile
import tempfile
import unittest

TOOL_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "check-keycloak-rpm-provenance.py")
SPEC = importlib.util.spec_from_file_location("keycloak_rpm_provenance", TOOL_PATH)
verifier = importlib.util.module_from_spec(SPEC)
sys.modules["keycloak_rpm_provenance"] = verifier
SPEC.loader.exec_module(verifier)

OCI_MANIFEST = "application/vnd.oci.image.manifest.v1+json"
OCI_INDEX = "application/vnd.oci.image.index.v1+json"
OCI_CONFIG = "application/vnd.oci.image.config.v1+json"
OCI_LAYER = "application/vnd.oci.image.layer.v1.tar+gzip"
PACKAGES = ("glibc", "glibc-common", "glibc-langpack-en")
DB_LAYER_INDEX = 1


def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def canonical(document: object) -> bytes:
    return json.dumps(document, sort_keys=True, separators=(",", ":")).encode()


def build_tar(entries: list[tuple]) -> bytes:
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode="w", format=tarfile.PAX_FORMAT) as archive:
        for entry in entries:
            kind, name = entry[0], entry[1]
            info = tarfile.TarInfo(name)
            info.mtime = 0
            if kind == "dir":
                info.type = tarfile.DIRTYPE
                info.mode = 0o755
                archive.addfile(info)
            elif kind == "file":
                data = entry[2]
                info.type = tarfile.REGTYPE
                info.mode = 0o644
                info.size = len(data)
                archive.addfile(info, io.BytesIO(data))
            elif kind == "symlink":
                info.type = tarfile.SYMTYPE
                info.linkname = entry[2]
                archive.addfile(info)
            elif kind == "hardlink":
                info.type = tarfile.LNKTYPE
                info.linkname = entry[2]
                archive.addfile(info)
            elif kind == "chr":
                info.type = tarfile.CHRTYPE
                info.devmajor = 0
                info.devminor = 0
                archive.addfile(info)
            else:  # pragma: no cover - fixture programmer error
                raise AssertionError(f"unknown fixture entry {kind}")
    return buffer.getvalue()


def make_layer(entries: list[tuple]) -> dict:
    tar_bytes = build_tar(entries)
    return {
        "tar": tar_bytes,
        "diffid": "sha256:" + sha256(tar_bytes),
        "blob": gzip.compress(tar_bytes, mtime=0),
    }


def build_rpm_header(
    name: str,
    *,
    version: str = "2.34",
    release: str = "290.el9_9",
    epoch: int | None = None,
    arch: str = "x86_64",
    magic: bool = False,
    omit: tuple[int, ...] = (),
) -> bytes:
    entries: list[tuple[int, int, object]] = [
        (1000, 6, name),
        (1001, 6, version),
        (1002, 6, release),
        (1022, 6, arch),
    ]
    if epoch is not None:
        entries.append((1003, 4, epoch))
    entries = [entry for entry in entries if entry[0] not in omit]
    entries.sort()
    store = bytearray()
    offsets: dict[int, int] = {}
    for tag, kind, value in entries:
        offsets[tag] = len(store)
        if kind == 6:
            store += str(value).encode() + b"\x00"
        else:
            store += struct.pack(">I", int(value))
    out = bytearray()
    if magic:
        out += b"\x8e\xad\xe8\x01\x00\x00\x00\x00"
    out += struct.pack(">II", len(entries), len(store))
    for tag, kind, value in entries:
        out += struct.pack(">IIII", tag, kind, offsets[tag], 1)
    out += store
    return bytes(out)


def make_sqlite(records: list[tuple[str, bytes]]) -> bytes:
    handle, path = tempfile.mkstemp(suffix=".sqlite")
    os.close(handle)
    try:
        connection = sqlite3.connect(path)
        connection.execute("CREATE TABLE Packages (hnum INTEGER PRIMARY KEY, blob BLOB NOT NULL)")
        connection.execute("CREATE TABLE Name (hnum INTEGER, key TEXT NOT NULL)")
        for position, (name, blob) in enumerate(records, start=1):
            connection.execute("INSERT INTO Packages (hnum, blob) VALUES (?, ?)", (position, blob))
            connection.execute("INSERT INTO Name (hnum, key) VALUES (?, ?)", (position, name))
        connection.commit()
        connection.close()
        with open(path, "rb") as handle:
            data = bytearray(handle.read())
    finally:
        os.unlink(path)
    # The real vendor database is in WAL mode: bytes 18/19 are 2/2.
    data[18] = 2
    data[19] = 2
    return bytes(data)


def default_records() -> dict[str, bytes]:
    return {name: build_rpm_header(name) for name in PACKAGES}


def default_db_bytes() -> bytes:
    return make_sqlite([(name, blob) for name, blob in default_records().items()])


def db_from_headers(**overrides) -> bytes:
    records = default_records()
    records.update(overrides)
    return make_sqlite([(name, blob) for name, blob in records.items()])


def build_registry_chain(
    config_bytes: bytes,
    layers: list[dict],
    *,
    child_mutator=None,
    index_mutator=None,
) -> dict:
    config_digest = sha256(config_bytes)
    child = {
        "schemaVersion": 2,
        "mediaType": OCI_MANIFEST,
        "config": {"mediaType": OCI_CONFIG, "digest": "sha256:" + config_digest, "size": len(config_bytes)},
        "layers": [
            {"mediaType": OCI_LAYER, "digest": "sha256:" + sha256(layer["blob"]), "size": len(layer["blob"])}
            for layer in layers
        ],
    }
    if child_mutator is not None:
        child_mutator(child)
    child_bytes = canonical(child)
    child_digest = sha256(child_bytes)
    index = {
        "schemaVersion": 2,
        "mediaType": OCI_INDEX,
        "manifests": [
            {
                "mediaType": OCI_MANIFEST,
                "digest": "sha256:" + child_digest,
                "size": len(child_bytes),
                "platform": {"os": "linux", "architecture": "amd64"},
            }
        ],
    }
    if index_mutator is not None:
        index_mutator(index)
    index_bytes = canonical(index)
    return {
        "config_bytes": config_bytes,
        "config_digest": "sha256:" + config_digest,
        "child_bytes": child_bytes,
        "child_digest": "sha256:" + child_digest,
        "index_bytes": index_bytes,
        "index_digest": "sha256:" + sha256(index_bytes),
    }


def build_oci_save(
    directory: str,
    name: str,
    layers: list[dict],
    config_bytes: bytes,
    *,
    manifest_override: bytes | None = None,
    index_override: bytes | None = None,
) -> dict:
    config_digest = sha256(config_bytes)
    if manifest_override is None:
        manifest = {
            "schemaVersion": 2,
            "mediaType": OCI_MANIFEST,
            "config": {"mediaType": OCI_CONFIG, "digest": "sha256:" + config_digest, "size": len(config_bytes)},
            "layers": [
                {"mediaType": OCI_LAYER, "digest": "sha256:" + sha256(layer["blob"]), "size": len(layer["blob"])}
                for layer in layers
            ],
        }
        manifest_bytes = canonical(manifest)
    else:
        manifest_bytes = manifest_override
    manifest_digest = sha256(manifest_bytes)
    extra_blobs: dict[str, bytes] = {}
    if index_override is None:
        top = {"mediaType": OCI_MANIFEST, "digest": "sha256:" + manifest_digest, "size": len(manifest_bytes)}
        top_index_digest = "sha256:" + manifest_digest
        platform_manifest_digest = "sha256:" + manifest_digest
    else:
        inner = json.loads(index_override.decode())
        child = inner["manifests"][0]
        platform_manifest_digest = child["digest"]
        top = {"mediaType": OCI_INDEX, "digest": "sha256:" + sha256(index_override), "size": len(index_override)}
        top_index_digest = "sha256:" + sha256(index_override)
        extra_blobs["blobs/sha256/" + sha256(index_override)] = index_override
    index_document = {"schemaVersion": 2, "mediaType": OCI_INDEX, "manifests": [top]}
    compat = [
        {
            "Config": "blobs/sha256/" + config_digest,
            "RepoTags": [name],
            "Layers": ["blobs/sha256/" + sha256(layer["blob"]) for layer in layers],
        }
    ]
    members: dict[str, bytes] = {
        "oci-layout": canonical({"imageLayoutVersion": "1.0.0"}),
        "index.json": canonical(index_document),
        "manifest.json": canonical(compat),
        "blobs/sha256/" + config_digest: config_bytes,
        "blobs/sha256/" + manifest_digest: manifest_bytes,
    }
    members.update(extra_blobs)
    for layer in layers:
        members["blobs/sha256/" + sha256(layer["blob"])] = layer["blob"]
    path = os.path.join(directory, "save.tar")
    ordering = ["oci-layout", "index.json", "manifest.json"] + sorted(
        member for member in members if member not in ("oci-layout", "index.json", "manifest.json")
    )
    with open(path, "wb") as handle:
        handle.write(build_tar([("file", member, members[member]) for member in ordering]))
    return {
        "path": path,
        "config_digest": "sha256:" + config_digest,
        "manifest_digest": platform_manifest_digest,
        "top_index_digest": top_index_digest,
    }


def build_classic_save(directory: str, name: str, layers: list[dict], config_bytes: bytes) -> dict:
    config_digest = sha256(config_bytes)
    chain_ids = [sha256(b"chain-" + str(position).encode()) for position in range(len(layers))]
    manifest = [
        {
            "Config": config_digest + ".json",
            "RepoTags": [name],
            "Layers": [chain_id + "/layer.tar" for chain_id in chain_ids],
        }
    ]
    members: dict[str, bytes] = {
        "manifest.json": canonical(manifest),
        config_digest + ".json": config_bytes,
    }
    for chain_id, layer in zip(chain_ids, layers):
        members[chain_id + "/layer.tar"] = layer["tar"]
        members[chain_id + "/VERSION"] = b"1.0"
        members[chain_id + "/json"] = canonical({"id": chain_id})
    path = os.path.join(directory, "save.tar")
    ordering = ["manifest.json", config_digest + ".json"] + sorted(
        member for member in members if member not in ("manifest.json", config_digest + ".json")
    )
    with open(path, "wb") as handle:
        handle.write(build_tar([("file", member, members[member]) for member in ordering]))
    return {
        "path": path,
        "config_digest": "sha256:" + config_digest,
        "manifest_digest": "sha256:" + config_digest,
        "top_index_digest": "sha256:" + config_digest,
    }


def build_save(directory: str, name: str, layout: str, layers: list[dict], config_bytes: bytes, chain: dict) -> dict:
    if layout == "classic":
        return build_classic_save(directory, name, layers, config_bytes)
    return build_oci_save(
        directory,
        name,
        layers,
        config_bytes,
        manifest_override=chain["child_bytes"],
        index_override=chain["index_bytes"],
    )


def build_candidate_oci_save(directory: str, name: str, layers: list[dict], config_bytes: bytes) -> dict:
    return build_oci_save(directory, name, layers, config_bytes)


def base_config(diff_ids: list[str], platform: tuple[str, str] = ("linux", "amd64")) -> bytes:
    return canonical(
        {
            "architecture": platform[1],
            "os": platform[0],
            "rootfs": {"type": "layers", "diff_ids": diff_ids},
            "config": {},
        }
    )


def build_report(image_id: str, diff_ids: list[str], row_layer: str, os_metadata: dict | None = None) -> bytes:
    rows = []
    for index, package in enumerate(PACKAGES):
        rows.append(
            {
                "VulnerabilityID": f"CVE-2026-13627{index}",
                "PkgName": package,
                "InstalledVersion": "2.34-290.el9_9",
                "FixedVersion": "2.34-290.el9_9.2",
                "Severity": "HIGH",
                "Status": "fixed",
                "Layer": {"DiffID": row_layer},
            }
        )
    return canonical(
        {
            "SchemaVersion": 2,
            "Metadata": {
                "ImageID": image_id,
                "DiffIDs": diff_ids,
                "ImageConfig": {"os": "linux", "architecture": "amd64"},
                "OS": os_metadata or {"Family": "redhat", "Name": "9.4"},
            },
            "Results": [
                {"Target": "test image (redhat 9.4)", "Class": "os-pkgs", "Type": "redhat", "Vulnerabilities": rows}
            ],
        }
    )


def build_receipt(image_id: str, report_sha: str, snapshot: dict | None = None) -> dict:
    return {
        "checkout": "c" * 40,
        "eventSha": "c" * 40,
        "prHead": None,
        "prBase": None,
        "imageId": image_id,
        "platform": "linux/amd64",
        "reportSha256": report_sha,
        "trivyVersion": "0.76.2",
        "policyCommit": None,
        "dbSnapshot": snapshot
        or {
            "vulnerabilityManifestSha256": "a" * 64,
            "javaManifestSha256": "b" * 64,
        },
    }


FAKE_DOCKER = '''#!/usr/bin/env python3
import json
import os
import sys

root = os.environ["FAKE_DOCKER_ROOT"]
with open(os.path.join(root, "responses.json"), encoding="utf-8") as handle:
    responses = json.load(handle)
arguments = sys.argv[1:]
if (
    len(arguments) >= 4
    and arguments[0] == "buildx"
    and arguments[1] == "imagetools"
    and arguments[2] == "inspect"
    and "--raw" in arguments
):
    reference = arguments[arguments.index("--raw") + 1]
    member = responses.get(reference)
    if member is None:
        sys.stderr.write("unknown reference\\n")
        sys.exit(3)
    with open(os.path.join(root, member), "rb") as handle:
        sys.stdout.buffer.write(handle.read())
    sys.exit(0)
sys.exit(4)
'''

BASE_REF_REPOSITORY = "quay.io/keycloak/keycloak:26.8.2-4"


def install_fake_docker(root: str, served_index: bytes, served_child: bytes | None, child_descriptor: str) -> tuple[str, str]:
    bin_dir = os.path.join(root, "bin")
    response_dir = os.path.join(root, "docker-responses")
    os.makedirs(bin_dir, exist_ok=True)
    os.makedirs(response_dir, exist_ok=True)
    script = os.path.join(bin_dir, "docker")
    with open(script, "w", encoding="utf-8") as handle:
        handle.write(FAKE_DOCKER)
    os.chmod(script, 0o755)
    with open(os.path.join(response_dir, "index.bin"), "wb") as handle:
        handle.write(served_index)
    responses = {BASE_REF_REPOSITORY + "@sha256:" + sha256(served_index): "index.bin"}
    if served_child is not None:
        with open(os.path.join(response_dir, "child.bin"), "wb") as handle:
            handle.write(served_child)
        responses[BASE_REF_REPOSITORY + "@sha256:" + child_descriptor] = "child.bin"
    with open(os.path.join(response_dir, "responses.json"), "w", encoding="utf-8") as handle:
        json.dump(responses, handle)
    return bin_dir, response_dir


def make_fixture(
    root: str,
    *,
    layout: str = "oci",
    rpmdb: bytes | None = None,
    wal_bytes: bytes | None = b"",
    extra_base_layers: list[list[tuple]] | None = None,
    added_entries: list[tuple] | None = None,
    candidate_platform: tuple[str, str] = ("linux", "amd64"),
    base_config_bytes: bytes | None = None,
    vendor_config_bytes: bytes | None = None,
    vendor_child_mutator=None,
    vendor_index_mutator=None,
    served_vendor=None,
    report_mutator=None,
    candidate_receipt_mutator=None,
    base_receipt_mutator=None,
    report_os: dict | None = None,
) -> dict:
    directory = tempfile.mkdtemp(dir=root)
    database = rpmdb if rpmdb is not None else default_db_bytes()

    base_specs: list[list[tuple]] = [
        [("dir", "etc"), ("file", "etc/os-release", b"ID=redhat\n")],
        [
            ("dir", "var"),
            ("dir", "var/lib"),
            ("dir", "var/lib/rpm"),
            ("file", verifier.RPMDB_PATH, database),
        ],
    ]
    if wal_bytes is not None:
        base_specs[1].append(("file", verifier.RPMDB_PATH + "-wal", wal_bytes))
    for spec in extra_base_layers or []:
        base_specs.append(spec)
    base_layers = [make_layer(spec) for spec in base_specs]
    base_diff_ids = [layer["diffid"] for layer in base_layers]
    saved_base_config = base_config_bytes if base_config_bytes is not None else base_config(base_diff_ids)
    chained_config = vendor_config_bytes if vendor_config_bytes is not None else saved_base_config
    chain = build_registry_chain(
        chained_config,
        base_layers,
        child_mutator=vendor_child_mutator,
        index_mutator=vendor_index_mutator,
    )

    if added_entries is None:
        added_entries = [
            ("dir", "opt"),
            ("dir", "opt/keycloak"),
            ("dir", "opt/keycloak/providers"),
            ("file", "opt/keycloak/providers/teck-keycloak-theme.jar", b"synthetic-theme"),
            ("file", "opt/keycloak/providers/teck-keycloak-theme.LICENSE", b"license"),
        ]
    added_layer = make_layer(added_entries)
    candidate_layers = base_layers + [added_layer]
    candidate_diff_ids = [layer["diffid"] for layer in candidate_layers]
    candidate_config_bytes = base_config(candidate_diff_ids, candidate_platform)

    if vendor_config_bytes is not None:
        base_save = (
            build_classic_save(directory, "localhost/test:base", base_layers, saved_base_config)
            if layout == "classic"
            else build_candidate_oci_save(directory, "localhost/test:base", base_layers, saved_base_config)
        )
    else:
        base_save = build_save(directory, "localhost/test:base", layout, base_layers, saved_base_config, chain)
    os.makedirs(os.path.join(directory, "candidate"), exist_ok=True)
    if layout == "classic":
        candidate_save = build_classic_save(
            os.path.join(directory, "candidate"), "localhost/test:candidate", candidate_layers, candidate_config_bytes
        )
    else:
        candidate_save = build_candidate_oci_save(
            os.path.join(directory, "candidate"), "localhost/test:candidate", candidate_layers, candidate_config_bytes
        )

    if layout == "classic":
        candidate_image_id = candidate_save["config_digest"]
        base_image_id = base_save["config_digest"]
    else:
        candidate_image_id = candidate_save["top_index_digest"]
        base_image_id = base_save["top_index_digest"]

    candidate_report = build_report(candidate_image_id, candidate_diff_ids, base_diff_ids[0], report_os)
    base_report = build_report(base_image_id, base_diff_ids, base_diff_ids[0], report_os)
    if report_mutator is not None:
        candidate_report = report_mutator(candidate_report, {"image_id": candidate_image_id, "diff_ids": candidate_diff_ids,
                                                             "row_layer": base_diff_ids[0], "label": "candidate"})
        base_report = report_mutator(base_report, {"image_id": base_image_id, "diff_ids": base_diff_ids,
                                                   "row_layer": base_diff_ids[0], "label": "base"})
    candidate_receipt = build_receipt(candidate_image_id, sha256(candidate_report))
    base_receipt = build_receipt(base_image_id, sha256(base_report))
    if candidate_receipt_mutator is not None:
        candidate_receipt_mutator(candidate_receipt)
    if base_receipt_mutator is not None:
        base_receipt_mutator(base_receipt)

    served_index = chain["index_bytes"]
    served_child = chain["child_bytes"]
    if served_vendor is not None:
        overrides = served_vendor(chain)
        served_index = overrides.get("index", served_index)
        served_child = overrides.get("child", served_child)
    docker_bin, docker_root = install_fake_docker(
        directory, served_index, served_child, chain["child_digest"].split(":", 1)[1]
    )

    runtime_path = os.path.join(directory, "runtime.json")
    with open(runtime_path, "w", encoding="utf-8") as handle:
        json.dump(
            {
                "image": "localhost/teck/keycloak:test",
                "baseImage": BASE_REF_REPOSITORY + "@" + chain["index_digest"],
                "optimized": True,
            },
            handle,
        )

    def write(name: str, data: bytes) -> str:
        path = os.path.join(directory, name)
        with open(path, "wb") as handle:
            handle.write(data)
        return path

    return {
        "directory": directory,
        "runtime": runtime_path,
        "docker_bin": docker_bin,
        "docker_root": docker_root,
        "candidate_save": candidate_save["path"],
        "base_save": base_save["path"],
        "candidate_report": write("candidate-report.json", candidate_report),
        "base_report": write("base-report.json", base_report),
        "candidate_evidence": write("candidate-evidence.json", canonical(candidate_receipt)),
        "base_evidence": write("base-evidence.json", canonical(base_receipt)),
        "report_bytes": {"candidate": candidate_report, "base": base_report},
        "receipts": {"candidate": candidate_receipt, "base": base_receipt},
        "db_bytes": database,
        "layer_diff_ids": candidate_diff_ids,
        "base_diff_ids": base_diff_ids,
        "db_layer_diff_id": base_diff_ids[DB_LAYER_INDEX],
        "db_sha256": "sha256:" + sha256(database),
        "layout": layout,
        "chain": chain,
        "candidate_image_id": candidate_image_id,
        "base_image_id": base_image_id,
        "candidate_layers": candidate_layers,
        "base_layers": base_layers,
    }


class ProvenanceTest(unittest.TestCase):
    def setUp(self) -> None:
        self._root = tempfile.TemporaryDirectory()
        self.root = self._root.name
        self._original = {name: os.environ.get(name) for name in ("PATH", "FAKE_DOCKER_ROOT")}

    def tearDown(self) -> None:
        for name, value in self._original.items():
            if value is None:
                os.environ.pop(name, None)
            else:
                os.environ[name] = value
        self._root.cleanup()

    # -- helpers -------------------------------------------------------------

    def fixture(self, **options) -> dict:
        return make_fixture(self.root, **options)

    def activate(self, fixture: dict) -> None:
        os.environ["PATH"] = fixture["docker_bin"] + os.pathsep + (self._original["PATH"] or "")
        os.environ["FAKE_DOCKER_ROOT"] = fixture["docker_root"]

    def verify(self, fixture: dict, **overrides):
        self.activate(fixture)
        arguments = {
            "candidate_save": fixture["candidate_save"],
            "base_save": fixture["base_save"],
            "candidate_report": fixture["candidate_report"],
            "base_report": fixture["base_report"],
            "candidate_evidence": fixture["candidate_evidence"],
            "base_evidence": fixture["base_evidence"],
            "runtime_path": fixture["runtime"],
        }
        arguments.update(overrides)
        return verifier.verify_provenance(**arguments)

    def assert_denied(self, code: str, *, fixture: dict | None = None, overrides: dict | None = None, **options) -> None:
        fixture = fixture or self.fixture(**options)
        with self.assertRaises(verifier.Denial) as caught:
            self.verify(fixture, **(overrides or {}))
        self.assertEqual(caught.exception.code, code, caught.exception.message)
        self.assertTrue(caught.exception.message)
        self.assertLessEqual(len(caught.exception.message), 400)

    @contextlib.contextmanager
    def cap(self, name: str, value):
        previous = getattr(verifier, name)
        setattr(verifier, name, value)
        try:
            yield
        finally:
            setattr(verifier, name, previous)

    def cli_tree(self, fixture: dict) -> str:
        tree = tempfile.mkdtemp(dir=self.root)
        tools = os.path.join(tree, "tools")
        os.makedirs(tools)
        shutil.copyfile(TOOL_PATH, os.path.join(tools, "check-keycloak-rpm-provenance.py"))
        runtime_dir = os.path.join(tree, "src", "aspire", "Teck.Cloud.AppHost", "Identity")
        os.makedirs(runtime_dir)
        shutil.copyfile(fixture["runtime"], os.path.join(runtime_dir, "runtime.json"))
        return tree

    def run_cli(self, fixture: dict, extra_arguments: list[str] | None = None):
        tree = self.cli_tree(fixture)
        self.activate(fixture)
        script = os.path.join(tree, "tools", "check-keycloak-rpm-provenance.py")
        arguments = [sys.executable, script]
        if extra_arguments is None:
            arguments += [
                "--candidate-save",
                fixture["candidate_save"],
                "--base-save",
                fixture["base_save"],
                "--candidate-report",
                fixture["candidate_report"],
                "--base-report",
                fixture["base_report"],
                "--image-evidence",
                fixture["candidate_evidence"],
                "--base-evidence",
                fixture["base_evidence"],
            ]
        else:
            arguments += extra_arguments
        return subprocess.run(
            arguments,
            capture_output=True,
            text=True,
            timeout=120,
            cwd=tree,
            env=dict(os.environ),
        )

    # -- positive cases ------------------------------------------------------

    def test_valid_oci_save_passes(self) -> None:
        fixture = self.fixture()
        result = self.verify(fixture)
        self.assertEqual(result["layout"], {"candidate": "oci", "base": "oci"})
        self.assertEqual(result["db_layer_index"], DB_LAYER_INDEX)
        self.assertEqual(result["db_sha256"], fixture["db_sha256"])
        self.assertEqual([entry["name"] for entry in result["packages"]], list(PACKAGES))
        for entry in result["packages"]:
            self.assertEqual(entry["evr"], "2.34-290.el9_9")
            self.assertEqual(entry["arch"], "x86_64")
            self.assertEqual(entry["layer_diff_id"], fixture["db_layer_diff_id"])
            self.assertEqual(entry["db_sha256"], fixture["db_sha256"])
        self.assertEqual(result["counts"], 3)
        self.assertEqual(result["mode"], "finding-attribution")
        self.assertEqual(result["vendor"]["index_digest"], fixture["chain"]["index_digest"])
        self.assertEqual(result["db_snapshot"], fixture["receipts"]["candidate"]["dbSnapshot"])
        # The finding row points at the layer that introduced glibc, not the RPM DB layer.
        with open(fixture["candidate_report"], encoding="utf-8") as handle:
            report = json.loads(handle.read())
        row_layer = report["Results"][0]["Vulnerabilities"][0]["Layer"]["DiffID"]
        self.assertEqual(row_layer, fixture["base_diff_ids"][0])
        self.assertNotEqual(row_layer, fixture["db_layer_diff_id"])

    def test_valid_classic_save_passes(self) -> None:
        fixture = self.fixture(layout="classic")
        result = self.verify(fixture)
        self.assertEqual(result["layout"], {"candidate": "classic", "base": "classic"})
        self.assertEqual(result["db_layer_index"], DB_LAYER_INDEX)
        self.assertEqual(result["db_sha256"], fixture["db_sha256"])

    def test_zero_byte_wal_is_accepted(self) -> None:
        fixture = self.fixture(wal_bytes=b"")
        self.assertEqual(self.verify(fixture)["db_layer_index"], DB_LAYER_INDEX)

    def test_magicless_and_magic_prefixed_headers_agree(self) -> None:
        magicless = build_rpm_header("glibc")
        index_count, data_length = struct.unpack(">II", magicless[:8])
        self.assertEqual(len(magicless), 8 + index_count * 16 + data_length)
        decoded = verifier._decode_rpm_header(magicless)
        self.assertEqual(decoded["name"], "glibc")
        self.assertEqual(verifier._normalized_evr(decoded), "2.34-290.el9_9")
        prefixed = build_rpm_header("glibc", magic=True)
        self.assertEqual(prefixed[:8], b"\x8e\xad\xe8\x01\x00\x00\x00\x00")
        self.assertEqual(verifier._decode_rpm_header(prefixed), decoded)

    def test_wal_mode_header_is_normalized_in_memory(self) -> None:
        fixture = self.fixture()
        self.assertEqual(fixture["db_bytes"][18:20], b"\x02\x02")
        records = verifier._load_rpm_records(fixture["db_bytes"], "fixture")
        self.assertEqual(records["glibc"], {"evr": "2.34-290.el9_9", "arch": "x86_64"})

    # -- CLI -----------------------------------------------------------------

    def test_cli_pass_receipt_exits_0(self) -> None:
        fixture = self.fixture()
        completed = self.run_cli(fixture)
        self.assertEqual(completed.returncode, 0, completed.stdout + completed.stderr)
        lines = completed.stdout.splitlines()
        self.assertEqual(lines[0], "Keycloak RPM layer proof PASS")
        self.assertIn("mode=finding-attribution", lines)
        for package in PACKAGES:
            self.assertTrue(any(line.startswith(f"package={package} evr=2.34-290.el9_9 arch=x86_64") for line in lines))
        self.assertTrue(any(line.startswith("dbSnapshot=") and "counts=3" in line for line in lines))
        self.assertNotIn("Traceback", completed.stdout + completed.stderr)

    def test_cli_denial_exits_2_with_typed_code(self) -> None:
        def corrupt(receipt: dict) -> None:
            receipt["reportSha256"] = "d" * 64

        fixture = self.fixture(candidate_receipt_mutator=corrupt)
        completed = self.run_cli(fixture)
        self.assertEqual(completed.returncode, 2, completed.stdout + completed.stderr)
        lines = completed.stdout.splitlines()
        self.assertEqual(len(lines), 1)
        self.assertTrue(lines[0].startswith("Keycloak RPM layer proof FAIL EVIDENCE-REPORT-HASH: "))
        self.assertNotIn("Traceback", completed.stdout + completed.stderr)

    def test_cli_usage_exits_1(self) -> None:
        fixture = self.fixture()
        completed = self.run_cli(fixture, extra_arguments=[])
        self.assertEqual(completed.returncode, 1)
        self.assertTrue(completed.stdout.startswith("Keycloak RPM layer proof FAIL INTERNAL: "))

    # -- identity and vendor binding ----------------------------------------

    def test_foreign_valid_save_same_platform_is_denied(self) -> None:
        fixture = self.fixture()
        foreign_entries = [
            ("dir", "opt"),
            ("dir", "opt/keycloak"),
            ("file", "opt/keycloak/providers/foreign.jar", b"foreign-image"),
        ]
        other = self.fixture(added_entries=foreign_entries)
        self.assertEqual(fixture["layout"], other["layout"])
        self.assertNotEqual(fixture["candidate_image_id"], other["candidate_image_id"])
        self.assert_denied(
            "EVIDENCE-IMAGE-ID", fixture=fixture, overrides={"candidate_save": other["candidate_save"]}
        )

    def test_different_supported_platform_is_denied(self) -> None:
        self.assert_denied("PLATFORM-MISMATCH", candidate_platform=("linux", "arm64"))

    def test_swapped_vendor_config_is_denied(self) -> None:
        foreign = base_config(["sha256:" + "1" * 64, "sha256:" + "2" * 64])
        self.assert_denied("VENDOR-CONFIG-MISMATCH", vendor_config_bytes=foreign)

    def test_swapped_vendor_child_bytes_are_denied(self) -> None:
        def served(chain: dict) -> dict:
            return {"index": chain["index_bytes"], "child": chain["child_bytes"] + b"\n"}

        self.assert_denied("VENDOR-DIGEST-MISMATCH", served_vendor=served)

    def test_vendor_index_platform_ambiguity_is_denied(self) -> None:
        def duplicate(index: dict) -> None:
            index["manifests"].append(dict(index["manifests"][0]))

        self.assert_denied("VENDOR-PLATFORM-AMBIGUOUS", layout="classic", vendor_index_mutator=duplicate)

    def test_vendor_lookup_failure_is_denied(self) -> None:
        def served(chain: dict) -> dict:
            return {"child": None}

        self.assert_denied("VENDOR-LOOKUP-FAILED", served_vendor=served)

    def test_vendor_output_budget_is_enforced(self) -> None:
        fixture = self.fixture()
        with self.cap("MAX_DOCKER_OUTPUT_BYTES", 16):
            self.assert_denied("VENDOR-OUTPUT-BUDGET", fixture=fixture)

    def test_candidate_receipt_image_id_mismatch_is_denied(self) -> None:
        def mutate(receipt: dict) -> None:
            receipt["imageId"] = "sha256:" + "e" * 64

        self.assert_denied("EVIDENCE-IMAGE-ID", candidate_receipt_mutator=mutate)

    def test_candidate_without_added_layer_is_denied(self) -> None:
        fixture = self.fixture()
        directory = os.path.join(fixture["directory"], "no-added-layer")
        os.makedirs(directory)
        config_bytes = base_config([layer["diffid"] for layer in fixture["base_layers"]])
        save = build_candidate_oci_save(directory, "localhost/test:nolayer", fixture["base_layers"], config_bytes)
        self.assert_denied("PREFIX-MISMATCH", fixture=fixture, overrides={"candidate_save": save["path"]})

    # -- reports and receipts ------------------------------------------------

    def test_cli_negative_codes_exit_2(self) -> None:
        def bad_hash(receipt: dict) -> None:
            receipt["reportSha256"] = "d" * 64

        symlink_entries = [
            ("dir", "opt"),
            ("dir", "opt/keycloak"),
            ("symlink", "opt/keycloak/link", "/etc/passwd"),
        ]
        cases = [
            (self.fixture(candidate_receipt_mutator=bad_hash), "EVIDENCE-REPORT-HASH"),
            (self.fixture(added_entries=symlink_entries), "ADDED-LAYER-LINK"),
            (self.fixture(candidate_platform=("linux", "arm64")), "PLATFORM-MISMATCH"),
        ]
        codes = set()
        for fixture, code in cases:
            completed = self.run_cli(fixture)
            self.assertEqual(completed.returncode, 2, completed.stdout + completed.stderr)
            lines = completed.stdout.splitlines()
            self.assertEqual(len(lines), 1)
            self.assertTrue(lines[0].startswith(f"Keycloak RPM layer proof FAIL {code}: "), lines[0])
            self.assertLessEqual(len(lines[0]), 300)
            codes.add(code)
        self.assertEqual(len(codes), 3)

    def test_compressed_layer_blob_digest_mismatch_is_denied(self) -> None:
        fixture = self.fixture()
        with tarfile.open(fixture["candidate_save"], mode="r:") as archive:
            members = {member.name: archive.extractfile(member).read() for member in archive if member.isreg()}
        added_digest = sha256(fixture["candidate_layers"][-1]["blob"])
        replacement = gzip.compress(
            build_tar([("file", "opt/keycloak/providers/replacement.jar", b"different")]), mtime=0
        )
        members["blobs/sha256/" + added_digest] = replacement
        tampered = os.path.join(fixture["directory"], "tampered-layer.tar")
        ordering = ["oci-layout", "index.json", "manifest.json"] + sorted(
            member for member in members if member not in ("oci-layout", "index.json", "manifest.json")
        )
        with open(tampered, "wb") as handle:
            handle.write(build_tar([("file", member, members[member]) for member in ordering]))
        self.assert_denied("LAYER-COMPRESSED-DIGEST", fixture=fixture, overrides={"candidate_save": tampered})

    def test_report_hash_mismatch_is_denied(self) -> None:
        def mutate(receipt: dict) -> None:
            receipt["reportSha256"] = "d" * 64

        self.assert_denied("EVIDENCE-REPORT-HASH", candidate_receipt_mutator=mutate)

    def test_report_image_id_mismatch_is_denied(self) -> None:
        def mutate(raw: bytes, context: dict) -> bytes:
            report = json.loads(raw.decode())
            if context["label"] == "candidate":
                report["Metadata"]["ImageID"] = "sha256:" + "f" * 64
            return canonical(report)

        self.assert_denied("REPORT-IMAGE-ID", report_mutator=mutate)

    def test_report_diff_ids_mismatch_is_denied(self) -> None:
        def mutate(raw: bytes, context: dict) -> bytes:
            report = json.loads(raw.decode())
            report["Metadata"]["DiffIDs"] = list(reversed(report["Metadata"]["DiffIDs"]))
            return canonical(report)

        self.assert_denied("REPORT-DIFFIDS", report_mutator=mutate)

    def test_report_installed_version_mismatch_is_denied(self) -> None:
        def mutate(raw: bytes, context: dict) -> bytes:
            report = json.loads(raw.decode())
            for finding in report["Results"][0]["Vulnerabilities"]:
                finding["InstalledVersion"] = "2.34-1"
            return canonical(report)

        self.assert_denied("REPORT-PACKAGE-MISMATCH", report_mutator=mutate)

    def test_report_layer_diff_id_must_be_an_ordered_image_diff_id(self) -> None:
        def mutate(raw: bytes, context: dict) -> bytes:
            report = json.loads(raw.decode())
            report["Results"][0]["Vulnerabilities"][0]["Layer"]["DiffID"] = "sha256:" + "f" * 64
            return canonical(report)

        self.assert_denied("REPORT-LAYER-MISMATCH", report_mutator=mutate)

    def test_one_sided_finding_is_denied(self) -> None:
        def mutate(raw: bytes, context: dict) -> bytes:
            if context["label"] != "candidate":
                return raw
            report = json.loads(raw.decode())
            findings = report["Results"][0]["Vulnerabilities"]
            report["Results"][0]["Vulnerabilities"] = [
                finding for finding in findings if finding["PkgName"] != "glibc-common"
            ]
            return canonical(report)

        self.assert_denied("RPM-JOIN-ONE-SIDED", report_mutator=mutate)

    def test_mismatched_finding_tuple_is_denied(self) -> None:
        def mutate(raw: bytes, context: dict) -> bytes:
            if context["label"] != "candidate":
                return raw
            report = json.loads(raw.decode())
            for finding in report["Results"][0]["Vulnerabilities"]:
                if finding["PkgName"] == "glibc":
                    finding["FixedVersion"] = "2.34-290.el9_9.3"
                    break
            return canonical(report)

        self.assert_denied("RPM-JOIN-MISMATCH", report_mutator=mutate)

    def test_contradictory_layer_is_denied(self) -> None:
        def outside_vendor_prefix(raw: bytes, context: dict) -> bytes:
            if context["label"] != "candidate":
                return raw
            report = json.loads(raw.decode())
            report["Results"][0]["Vulnerabilities"][0]["Layer"]["DiffID"] = context["diff_ids"][-1]
            return canonical(report)

        self.assert_denied("REPORT-LAYER-MISMATCH", report_mutator=outside_vendor_prefix)

        def different_vendor_layer(raw: bytes, context: dict) -> bytes:
            if context["label"] != "candidate":
                return raw
            report = json.loads(raw.decode())
            report["Results"][0]["Vulnerabilities"][0]["Layer"]["DiffID"] = context["diff_ids"][1]
            return canonical(report)

        self.assert_denied("REPORT-LAYER-MISMATCH", report_mutator=different_vendor_layer)

    def test_rpm_only_absent_findings_passes(self) -> None:
        def mutate(raw: bytes, context: dict) -> bytes:
            report = json.loads(raw.decode())
            for finding in report["Results"][0]["Vulnerabilities"]:
                finding["PkgName"] = "openssl-libs"
            return canonical(report)

        fixture = self.fixture(report_mutator=mutate)
        result = self.verify(fixture)
        self.assertEqual(result["mode"], "rpm-only")
        self.assertEqual(result["counts"], 0)
        self.assertEqual(result["db_sha256"], fixture["db_sha256"])
        completed = self.run_cli(fixture)
        self.assertEqual(completed.returncode, 0, completed.stdout + completed.stderr)
        lines = completed.stdout.splitlines()
        self.assertIn("mode=rpm-only", lines)
        self.assertTrue(any(line.startswith("dbSnapshot=") and "counts=0" in line for line in lines))
        self.assertNotIn("mode=finding-attribution", lines)

    def test_ineligible_matching_rows_are_rpm_only(self) -> None:
        def mutate(raw: bytes, context: dict) -> bytes:
            report = json.loads(raw.decode())
            for finding in report["Results"][0]["Vulnerabilities"]:
                if finding["PkgName"] in PACKAGES:
                    finding["Severity"] = "MEDIUM"
                    finding["Status"] = "fixed"
                    finding["FixedVersion"] = "2.34-290.el9_9.2"
            return canonical(report)

        fixture = self.fixture(report_mutator=mutate)
        result = self.verify(fixture)
        # Identical rows on both sides, but MEDIUM fixed is not native-policy
        # eligible: prove the RPM layer only and attribute nothing.
        self.assertEqual(result["mode"], "rpm-only")
        self.assertEqual(result["counts"], 0)

    def test_ineligible_one_sided_rows_are_rpm_only(self) -> None:
        def mutate(raw: bytes, context: dict) -> bytes:
            report = json.loads(raw.decode())
            findings = report["Results"][0]["Vulnerabilities"]
            for finding in findings:
                if finding["PkgName"] in PACKAGES:
                    finding["Severity"] = "LOW"
                    finding["Status"] = "affected"
                    finding["FixedVersion"] = ""
            if context["label"] == "candidate":
                report["Results"][0]["Vulnerabilities"] = [
                    finding for finding in findings if finding["PkgName"] != "glibc-common"
                ]
            return canonical(report)

        fixture = self.fixture(report_mutator=mutate)
        result = self.verify(fixture)
        # Only ineligible rows exist, and one package's rows are one-sided:
        # that is not finding attribution and not a one-sided denial.
        self.assertEqual(result["mode"], "rpm-only")
        self.assertEqual(result["counts"], 0)

    def test_eligible_one_sided_against_ineligible_counterpart_is_denied(self) -> None:
        def mutate(raw: bytes, context: dict) -> bytes:
            if context["label"] != "base":
                return raw
            report = json.loads(raw.decode())
            for finding in report["Results"][0]["Vulnerabilities"]:
                if finding["PkgName"] == "glibc-common":
                    finding["Severity"] = "MEDIUM"
                    finding["Status"] = "affected"
                    finding["FixedVersion"] = ""
            return canonical(report)

        self.assert_denied("RPM-JOIN-ONE-SIDED", report_mutator=mutate)

    def test_layer_after_rpm_database_layer_is_denied(self) -> None:
        later_layer = [("dir", "usr"), ("file", "usr/share/doc/teck", b"later vendor layer")]

        def mutate(raw: bytes, context: dict) -> bytes:
            report = json.loads(raw.decode())
            for finding in report["Results"][0]["Vulnerabilities"]:
                if finding["PkgName"] in PACKAGES:
                    finding["Layer"]["DiffID"] = context["diff_ids"][DB_LAYER_INDEX + 1]
            return canonical(report)

        # Both sides agree on an inherited vendor layer, but it was added after
        # the effective RPM database layer, so it cannot own these rows.
        self.assert_denied(
            "REPORT-LAYER-MISMATCH",
            extra_base_layers=[later_layer],
            report_mutator=mutate,
        )

    def test_ineligible_row_after_rpm_database_layer_is_denied(self) -> None:
        later_layer = [("dir", "usr"), ("file", "usr/share/doc/teck", b"later vendor layer")]

        def mutate(raw: bytes, context: dict) -> bytes:
            report = json.loads(raw.decode())
            for finding in report["Results"][0]["Vulnerabilities"]:
                if finding["PkgName"] in PACKAGES:
                    finding["Severity"] = "LOW"
                    finding["Status"] = "affected"
                    finding["FixedVersion"] = ""
                    finding["Layer"]["DiffID"] = context["diff_ids"][DB_LAYER_INDEX + 1]
            return canonical(report)

        # Layer bounds are validated on every required-package row, including
        # rows that are ineligible for attribution.
        self.assert_denied(
            "REPORT-LAYER-MISMATCH",
            extra_base_layers=[later_layer],
            report_mutator=mutate,
        )

    def test_row_layer_at_rpm_database_layer_is_accepted(self) -> None:
        def mutate(raw: bytes, context: dict) -> bytes:
            report = json.loads(raw.decode())
            for finding in report["Results"][0]["Vulnerabilities"]:
                if finding["PkgName"] in PACKAGES:
                    finding["Layer"]["DiffID"] = context["diff_ids"][DB_LAYER_INDEX]
            return canonical(report)

        fixture = self.fixture(report_mutator=mutate)
        result = self.verify(fixture)
        self.assertEqual(result["mode"], "finding-attribution")
        self.assertEqual(result["counts"], 3)

    def test_report_duplicate_identity_is_denied(self) -> None:
        def mutate(raw: bytes, context: dict) -> bytes:
            report = json.loads(raw.decode())
            findings = report["Results"][0]["Vulnerabilities"]
            findings.append(dict(findings[0]))
            return canonical(report)

        self.assert_denied("REPORT-AMBIGUOUS", report_mutator=mutate)

    def test_report_multiple_cves_for_one_package_are_joined(self) -> None:
        def mutate(raw: bytes, context: dict) -> bytes:
            report = json.loads(raw.decode())
            findings = report["Results"][0]["Vulnerabilities"]
            extra = dict(findings[0])
            extra["VulnerabilityID"] = "CVE-2026-999999"
            findings.append(extra)
            return canonical(report)

        fixture = self.fixture(report_mutator=mutate)
        result = self.verify(fixture)
        # Both the candidate and the base report gain one extra glibc CVE row;
        # the matched tuple is attributed once, not once per side.
        self.assertEqual(result["counts"], 4)
        self.assertEqual(result["mode"], "finding-attribution")
        self.assertEqual(result["packages"][0]["evr"], "2.34-290.el9_9")

    def test_report_conflicting_installed_versions_are_denied(self) -> None:
        def mutate(raw: bytes, context: dict) -> bytes:
            report = json.loads(raw.decode())
            findings = report["Results"][0]["Vulnerabilities"]
            extra = dict(findings[0])
            extra["VulnerabilityID"] = "CVE-2026-999999"
            extra["InstalledVersion"] = "2.34-290.el9_9.2"
            findings.append(extra)
            return canonical(report)

        self.assert_denied("REPORT-PACKAGE-AMBIGUOUS", report_mutator=mutate)

    def test_report_os_metadata_mismatch_is_denied(self) -> None:
        def mutate(raw: bytes, context: dict) -> bytes:
            report = json.loads(raw.decode())
            if context["label"] == "base":
                report["Metadata"]["OS"] = {"Family": "redhat", "Name": "9.5"}
            return canonical(report)

        self.assert_denied("REPORT-OS-MISMATCH", report_mutator=mutate)

    def test_evidence_extra_key_is_denied(self) -> None:
        def mutate(receipt: dict) -> None:
            receipt["unexpected"] = "value"

        self.assert_denied("EVIDENCE-INVALID", candidate_receipt_mutator=mutate)

    def test_evidence_platform_is_denied(self) -> None:
        def mutate(receipt: dict) -> None:
            receipt["platform"] = "linux/arm64"

        self.assert_denied("EVIDENCE-PLATFORM", candidate_receipt_mutator=mutate)

    def test_evidence_snapshot_mismatch_is_denied(self) -> None:
        def mutate(receipt: dict) -> None:
            receipt["dbSnapshot"] = {
                "vulnerabilityManifestSha256": "d" * 64,
                "javaManifestSha256": "e" * 64,
            }

        self.assert_denied("EVIDENCE-SNAPSHOT-MISMATCH", base_receipt_mutator=mutate)

    def test_evidence_checkout_binding_is_denied(self) -> None:
        def mutate(receipt: dict) -> None:
            receipt["eventSha"] = "d" * 40

        self.assert_denied("EVIDENCE-BINDING-MISMATCH", base_receipt_mutator=mutate)

    # -- RPM database --------------------------------------------------------

    def test_absent_package_record_is_denied(self) -> None:
        records = default_records()
        records.pop("glibc")
        database = make_sqlite(list(records.items()))
        self.assert_denied("RPMDB-RECORD-MISSING", rpmdb=database)

    def test_absent_version_is_denied(self) -> None:
        database = db_from_headers(glibc=build_rpm_header("glibc", omit=(1001,)))
        self.assert_denied("RPMDB-RECORD-INVALID", rpmdb=database)

    def test_absent_architecture_is_denied(self) -> None:
        database = db_from_headers(glibc=build_rpm_header("glibc", omit=(1022,)))
        self.assert_denied("RPMDB-RECORD-INVALID", rpmdb=database)

    def test_wrong_architecture_is_denied(self) -> None:
        database = db_from_headers(glibc=build_rpm_header("glibc", arch="aarch64"))
        self.assert_denied("RPMDB-ARCH-MISMATCH", rpmdb=database)

    def test_duplicate_records_are_denied(self) -> None:
        records = [(name, blob) for name, blob in default_records().items()]
        records.append(("glibc", build_rpm_header("glibc", release="290.el9_9.2")))
        database = make_sqlite(records)
        self.assert_denied("RPMDB-RECORD-AMBIGUOUS", rpmdb=database)

    def test_nonempty_wal_is_denied(self) -> None:
        self.assert_denied("RPMDB-WAL-NONEMPTY", wal_bytes=b"pending")

    def test_missing_wal_is_denied(self) -> None:
        self.assert_denied("RPMDB-WAL-MISSING", wal_bytes=None)

    def test_rpmdb_replaced_by_later_layer_uses_latest(self) -> None:
        replacement = make_sqlite(list(default_records().items()))
        extra = [
            ("dir", "var/lib/rpm"),
            ("file", "var/lib/rpm/rpmdb.sqlite", replacement),
            ("file", "var/lib/rpm/rpmdb.sqlite-wal", b""),
        ]
        fixture = self.fixture(extra_base_layers=[extra])
        result = self.verify(fixture)
        self.assertEqual(result["db_layer_index"], DB_LAYER_INDEX + 1)
        self.assertEqual(
            result["db_sha256"], "sha256:" + hashlib.sha256(replacement).hexdigest()
        )

    def test_rpmdb_changed_after_latest_layer_is_denied(self) -> None:
        self.assert_denied("RPMDB-CHANGED-LATER", extra_base_layers=[[("dir", "var/lib/rpm")]])

    # -- added layer shape ---------------------------------------------------

    def test_added_layer_whiteout_is_denied(self) -> None:
        entries = [("dir", "opt"), ("dir", "opt/keycloak"), ("chr", "opt/keycloak/.wh.providers")]
        self.assert_denied("ADDED-LAYER-WHITEOUT", added_entries=entries)

    def test_added_layer_symlink_is_denied(self) -> None:
        entries = [("dir", "opt"), ("dir", "opt/keycloak"), ("symlink", "opt/keycloak/link", "/etc/passwd")]
        self.assert_denied("ADDED-LAYER-LINK", added_entries=entries)

    def test_added_layer_path_escape_is_denied(self) -> None:
        entries = [("dir", "opt"), ("file", "etc/passwd", b"nope")]
        self.assert_denied("ADDED-LAYER-PATH", added_entries=entries)

    def test_added_layer_special_entry_is_denied(self) -> None:
        entries = [("dir", "opt"), ("dir", "opt/keycloak"), ("chr", "opt/keycloak/device")]
        self.assert_denied("ADDED-LAYER-SPECIAL", added_entries=entries)

    # -- budgets and truncation ---------------------------------------------

    def test_truncated_save_is_denied(self) -> None:
        fixture = self.fixture()
        with open(fixture["candidate_save"], "rb") as handle:
            data = handle.read()
        truncated = os.path.join(fixture["directory"], "truncated.tar")
        with open(truncated, "wb") as handle:
            handle.write(data[: len(data) // 2])
        self.assert_denied("SAVE-TRUNCATED", fixture=fixture, overrides={"candidate_save": truncated})

    def test_save_byte_budget(self) -> None:
        fixture = self.fixture()
        with self.cap("MAX_SAVE_BYTES", 64):
            self.assert_denied("SAVE-SIZE-BUDGET", fixture=fixture)

    def test_layer_byte_budget(self) -> None:
        fixture = self.fixture()
        with self.cap("MAX_LAYER_BYTES", 100):
            self.assert_denied("LAYER-SIZE-BUDGET", fixture=fixture)

    def test_save_uncompressed_budget(self) -> None:
        fixture = self.fixture()
        with self.cap("MAX_SAVE_UNCOMPRESSED_BYTES", 100):
            self.assert_denied("SAVE-UNCOMPRESSED-BUDGET", fixture=fixture)

    def test_tar_member_budget(self) -> None:
        fixture = self.fixture()
        with self.cap("MAX_TAR_MEMBERS", 3):
            self.assert_denied("SAVE-MEMBER-BUDGET", fixture=fixture)

    def test_manifest_config_budget(self) -> None:
        fixture = self.fixture()
        with self.cap("MAX_MANIFEST_BYTES", 64):
            with self.assertRaises(verifier.Denial) as caught:
                verifier.SaveArchive(fixture["candidate_save"], "candidate save")
        self.assertEqual(caught.exception.code, "CONFIG-SIZE-BUDGET", caught.exception.message)

    def test_rpm_db_budget(self) -> None:
        fixture = self.fixture()
        with self.cap("MAX_RPM_DB_BYTES", 32):
            self.assert_denied("RPMDB-SIZE-BUDGET", fixture=fixture)

    def test_rpm_header_budget(self) -> None:
        fixture = self.fixture()
        with self.cap("MAX_RPM_HEADER_BYTES", 32):
            self.assert_denied("RPMDB-HEADER-BUDGET", fixture=fixture)

    def test_save_time_budget(self) -> None:
        fixture = self.fixture()
        with self.cap("MAX_SAVE_SECONDS", 0):
            self.assert_denied("SAVE-TIME-BUDGET", fixture=fixture)


if __name__ == "__main__":
    unittest.main()
