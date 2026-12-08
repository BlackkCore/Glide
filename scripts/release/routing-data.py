"""Stage and verify the x64 routing-data edition using reviewed upstream files."""

import argparse
import gzip
from hashlib import sha256
from io import BytesIO
from pathlib import Path
from urllib.request import Request, urlopen
from zipfile import ZipFile


V2FLY_RELEASE = "https://github.com/v2fly/geoip/releases/download/202612050636/"
V2FLY_MIRROR = "https://raw.githubusercontent.com/v2fly/geoip/release/"
DBIP_FILE = "dbip-country-lite-2026-12.mmdb.gz"
# Country.mmdb is pinned after decompression, as on DB-IP's download page.
DATA = {
    "bin/geoip.dat": ((V2FLY_RELEASE + "geoip.dat", V2FLY_MIRROR + "geoip.dat"),
                     "abfb82e23d03573848fd58c2504813a95ad409abec6e2b234f287a69bae54579"),
    "bin/geoip-only-cn-private.dat": ((V2FLY_RELEASE + "geoip-only-cn-private.dat",
                                      V2FLY_MIRROR + "geoip-only-cn-private.dat"),
                                     "8d7156bb28f76e26eed184e39cf3f87e27300f0844086e998f448bb681ed62ba"),
    "bin/Country.mmdb": (("https://download.db-ip.com/free/" + DBIP_FILE,
                          "https://dbip.mirror.framasoft.org/files/" + DBIP_FILE),
                         "83d74f5ddede7aa8a842e4025318f5428e06db969593a9210b92c80b17c09c1d"),
}
NOTICE = "Licenses/routing-data/NOTICE.txt"
MAX_BYTES = 64 * 1024 * 1024


def notice_contents():
    repository = Path(__file__).resolve().parents[2]
    return (repository / "licenses/routing-data/NOTICE.txt").read_bytes().replace(b"\r\n", b"\n")


def check_digest(name, data, digest):
    if sha256(data).hexdigest() != digest:
        raise ValueError(f"SHA-256 mismatch for {name}")


def stage(package):
    for name, (urls, digest) in DATA.items():
        for url in urls:
            try:
                request = Request(url, headers={"User-Agent": "Glide release packaging"})
                with urlopen(request, timeout=60) as response:
                    data = response.read(MAX_BYTES + 1)
                break
            except OSError as error:
                print(f"Could not download {url}: {error}", flush=True)
        else:
            raise RuntimeError(f"All download sources failed for {name}")
        if len(data) > MAX_BYTES:
            raise ValueError(f"Download is too large for {name}")
        if url.endswith(".gz"):
            with gzip.GzipFile(fileobj=BytesIO(data)) as compressed:
                data = compressed.read(MAX_BYTES + 1)
        if len(data) > MAX_BYTES:
            raise ValueError(f"Extracted file is too large for {name}")
        check_digest(name, data, digest)
        (package / name).write_bytes(data)
    notice = package / NOTICE
    notice.parent.mkdir(parents=True, exist_ok=True)
    notice.write_bytes(notice_contents())


def files_in(archive):
    names = [entry.filename for entry in archive.infolist() if not entry.is_dir()]
    if len(set(names)) != len(names):
        raise ValueError(f"Duplicate file names in {archive.filename}")
    return set(names)


def verify(standard_path, edition_path):
    with ZipFile(standard_path) as standard, ZipFile(edition_path) as edition:
        shared = files_in(standard)
        extras = {f"Glide/{name}" for name in (*DATA, NOTICE)}
        if shared & extras or files_in(edition) != shared | extras:
            raise ValueError("Routing-data edition must add exactly the pinned data files and their notice")
        for name in sorted(shared):
            if standard.read(name) != edition.read(name):
                raise ValueError(f"Package contents differ: {name}")
        for name, (_, digest) in DATA.items():
            check_digest(name, edition.read(f"Glide/{name}"), digest)
        if edition.read(f"Glide/{NOTICE}") != notice_contents():
            raise ValueError("Routing-data attribution differs from the release source")
    print("Package parity and routing-data SHA-256 checks passed")


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    commands = cli.add_subparsers(dest="command", required=True)
    commands.add_parser("stage").add_argument("directory", type=Path)
    check = commands.add_parser("verify")
    check.add_argument("standard", type=Path)
    check.add_argument("edition", type=Path)
    args = cli.parse_args()
    if args.command == "stage":
        stage(args.directory)
    else:
        verify(args.standard, args.edition)


if __name__ == "__main__":
    main()
