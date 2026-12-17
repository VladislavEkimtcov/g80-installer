"""Verified package download and sha256-keyed local cache."""

import os
from pathlib import Path
import shutil
from typing import Any, Callable, Dict, Optional, Tuple, Union
from urllib.error import HTTPError, URLError
from urllib.parse import urlsplit
from urllib.request import Request, url2pathname, urlopen

from ._platform import g80card


MAX_OVERHEAD_BYTES = 1024 * 1024  # 1 MB cap above entry size
DEFAULT_TIMEOUT = 30

Opener = Callable[..., Any]


class DownloadError(RuntimeError):
    """Raised when downloading or verifying a .g80pkg fails."""


def _validate_entry(entry: Dict[str, Any]) -> Tuple[str, str, str, str, str, int]:
    pkg_id = entry.get("id")
    version = entry.get("version")
    pkg_type = entry.get("type")
    url = entry.get("url")
    sha256 = entry.get("sha256")
    size = entry.get("size")
    if not isinstance(pkg_id, str) or not pkg_id:
        raise DownloadError("index entry missing valid 'id'")
    if not isinstance(version, str) or not version:
        raise DownloadError("index entry missing valid 'version'")
    if pkg_type not in ("app", "system"):
        raise DownloadError(f"index entry invalid 'type': {pkg_type!r}")
    if not isinstance(url, str) or not url:
        raise DownloadError("index entry missing 'url'")
    if not isinstance(sha256, str) or len(sha256) != 64:
        raise DownloadError("index entry missing valid 64-char 'sha256'")
    if not isinstance(size, int) or isinstance(size, bool) or size <= 0:
        raise DownloadError(f"index entry invalid 'size': {size!r}")
    return pkg_id, version, pkg_type, url, sha256, size


def _verify_pkg_file(pkg_path: Path, entry: Dict[str, Any]) -> None:
    pkg_id, version, pkg_type, _url, expected_sha, expected_size = _validate_entry(entry)
    actual_size = pkg_path.stat().st_size
    if actual_size != expected_size:
        raise DownloadError(
            f"size mismatch for {pkg_id} {version}: expected {expected_size} bytes, got {actual_size}"
        )
    actual_sha = g80card.sha256_file(pkg_path)
    if actual_sha != expected_sha:
        raise DownloadError(
            f"sha256 mismatch for {pkg_id} {version}: expected {expected_sha}, got {actual_sha}"
        )
    try:
        meta = g80card.check_package(pkg_path)
    except g80card.PackageError as exc:
        raise DownloadError(f"package validation failed for {pkg_id} {version}: {exc}") from exc
    if (
        meta.get("id") != pkg_id
        or meta.get("version") != version
        or meta.get("type") != pkg_type
    ):
        raise DownloadError(
            f"package.json mismatch for {pkg_id} {version}: "
            f"got id={meta.get('id')!r}, version={meta.get('version')!r}, type={meta.get('type')!r}"
        )


def _stream_to_file(src_stream: Any, dst_path: Path, max_bytes: int, url: str) -> None:
    total = 0
    with open(dst_path, "wb") as out:
        while True:
            chunk = src_stream.read(65536)
            if not chunk:
                break
            total += len(chunk)
            if total > max_bytes:
                raise DownloadError(
                    f"download from {url} exceeded size cap ({max_bytes} bytes)"
                )
            out.write(chunk)
        out.flush()
        os.fsync(out.fileno())


# feature: download.verify
def get(
    entry: Dict[str, Any],
    cache_dir: Union[str, Path],
    *,
    local_dir: Optional[Union[str, Path]] = None,
    opener: Optional[Opener] = None,
    timeout: int = DEFAULT_TIMEOUT,
) -> Path:
    """Download (or reuse from sha256 cache) and verify a .g80pkg matching entry."""
    pkg_id, _version, _pkg_type, url, sha256, expected_size = _validate_entry(entry)
    cdir = Path(cache_dir)
    cdir.mkdir(parents=True, exist_ok=True)
    cached_path = cdir / f"{sha256}.g80pkg"

    if cached_path.is_file():
        try:
            _verify_pkg_file(cached_path, entry)
            return cached_path
        except DownloadError:
            try:
                cached_path.unlink()
            except OSError:
                pass

    max_bytes = expected_size + MAX_OVERHEAD_BYTES
    tmp_path = cdir / f".tmp_{sha256}_{os.getpid()}.g80pkg"

    try:
        local_candidate: Optional[Path] = None
        if local_dir is not None:
            fname = Path(urlsplit(url).path).name
            cand = Path(local_dir) / fname
            if cand.is_file():
                local_candidate = cand
        elif url.startswith("file://"):
            local_candidate = Path(url2pathname(urlsplit(url).path))

        if local_candidate is not None:
            file_size = local_candidate.stat().st_size
            if file_size > max_bytes:
                raise DownloadError(
                    f"local package {local_candidate} exceeds size cap ({max_bytes} bytes)"
                )
            with open(local_candidate, "rb") as src:
                _stream_to_file(src, tmp_path, max_bytes, str(local_candidate))
        else:
            if not url.startswith("https://"):
                raise DownloadError(f"refusing non-HTTPS package URL for {pkg_id}: {url!r}")
            open_fn = opener or urlopen
            req = Request(url, headers={"User-Agent": "g80-installer/0.1"})
            try:
                resp = open_fn(req, timeout=timeout)
            except (HTTPError, URLError, OSError) as exc:
                raise DownloadError(f"failed to download {url}: {exc}") from exc

            with resp:
                headers = getattr(resp, "headers", None)
                if headers is not None:
                    raw_cl = headers.get("Content-Length")
                    if raw_cl is not None:
                        try:
                            cl = int(raw_cl)
                        except ValueError:
                            cl = None
                        if cl is not None and cl > max_bytes:
                            raise DownloadError(
                                f"download from {url} exceeds size cap ({cl} > {max_bytes} bytes)"
                            )
                _stream_to_file(resp, tmp_path, max_bytes, url)

        _verify_pkg_file(tmp_path, entry)
        os.replace(tmp_path, cached_path)
        return cached_path
    except Exception:
        if tmp_path.exists():
            try:
                tmp_path.unlink()
            except OSError:
                pass
        raise
