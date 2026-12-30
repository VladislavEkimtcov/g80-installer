"""Package source fetching, minisign verification, and TOFU pinning (spec 91)."""

from dataclasses import dataclass
import json
import os
import re
from pathlib import Path
from typing import Any, Callable, Dict, List, Optional, Tuple, Union
from urllib.error import HTTPError, URLError
from urllib.parse import urljoin, urlsplit
from urllib.request import Request, url2pathname, urlopen

from ._platform import g80card, get_config_dir


DEFAULT_SOURCE_URL = "https://VladislavEkimtcov.github.io/g80-source/"
DEFAULT_SOURCE_NAME = "G80 Apps"
SOURCE_TRUST_WARNING = (
    "Apps from this source can change anything in your car. Only add sources you trust."
)
MAX_INDEX_BYTES = 1024 * 1024  # 1 MB
DEFAULT_TIMEOUT = 15
_PLACEHOLDER_MARKER = "the default source has no key yet"


class SourceError(RuntimeError):
    """Raised when a source cannot be fetched, verified, or trusted."""


@dataclass(frozen=True)
class Source:
    """A configured or candidate package source."""

    url: str
    name: str
    pubkey_text: Optional[str]
    pinned: bool
    key_id: Optional[str] = None
    is_default: bool = False


@dataclass(frozen=True)
class ListedSource:
    """An entry of the default source's list of third-party sources (spec 91 section 5)."""

    url: str
    name: str
    maintainer: str
    repo: str
    description: str
    pubkey_text: str


Opener = Callable[..., Any]


def default_pubkey_path() -> Path:
    """Return the path to the bundled default source public key.

    G80_DEFAULT_PUBKEY_FILE replaces it (the tests point it at a placeholder, so they never reach the
    real default source over the network)."""
    override = os.environ.get("G80_DEFAULT_PUBKEY_FILE")
    if override:
        return Path(override)
    return Path(__file__).resolve().parent / "keys" / "default.pub"


def load_default_pubkey() -> str:
    """Load the bundled default source public key, refusing placeholder keys."""
    p = default_pubkey_path()
    if not p.is_file():
        raise SourceError(_PLACEHOLDER_MARKER)
    text = p.read_text(encoding="utf-8", errors="replace")
    if _PLACEHOLDER_MARKER in text or not text.strip():
        raise SourceError(_PLACEHOLDER_MARKER)
    lines = [ln for ln in text.splitlines() if ln.strip() and not ln.lstrip().startswith("#")]
    if len(lines) < 2:
        raise SourceError(_PLACEHOLDER_MARKER)
    try:
        g80card.parse_pubkey(text)
    except g80card.MinisignError as exc:
        raise SourceError(f"invalid default public key: {exc}") from exc
    return text


def normalize_source_url(url_or_path: Union[str, Path]) -> str:
    """Normalize a source URL or local directory path into a canonical base string."""
    raw = str(url_or_path).strip()
    if raw.startswith("https://") or raw.startswith("http://") or raw.startswith("file://"):
        if raw.endswith("/index.json"):
            raw = raw[: -len("index.json")]
        if not raw.endswith("/"):
            raw += "/"
        return raw
    p = Path(raw).expanduser().resolve()
    return str(p)


def source_key(url_or_path: Union[str, Path]) -> str:
    """What two source addresses are compared by: normalized, with the scheme and host in lower case (host
    names ignore case): typing a host in other capitals still finds the same source."""
    norm = normalize_source_url(url_or_path)
    m = re.match(r"^([A-Za-z][A-Za-z0-9+.-]*://)([^/]*)(.*)$", norm)
    if m and not norm.startswith("file://"):
        return m.group(1).lower() + m.group(2).lower() + m.group(3)
    return norm


def is_default_source(url_or_path: Union[str, Path]) -> bool:
    return source_key(url_or_path) == source_key(DEFAULT_SOURCE_URL)


def _is_https_url(s: str) -> bool:
    return s.startswith("https://")


def _is_file_url(s: str) -> bool:
    return s.startswith("file://")


def _local_dir_from_source(source_str: str) -> Optional[Path]:
    if _is_file_url(source_str):
        parsed = urlsplit(source_str)
        return Path(url2pathname(parsed.path))
    if not source_str.startswith(("http://", "https://")):
        return Path(source_str)
    return None


def _read_bounded_http(url: str, *, max_bytes: int, timeout: int, opener: Optional[Opener]) -> bytes:
    open_fn = opener or urlopen
    req = Request(url, headers={"User-Agent": "g80-installer/0.1"})
    try:
        resp = open_fn(req, timeout=timeout)
    except (HTTPError, URLError, OSError) as exc:
        raise SourceError(f"failed to fetch {url}: {exc}") from exc

    with resp:
        cl = None
        headers = getattr(resp, "headers", None)
        if headers is not None:
            raw_cl = headers.get("Content-Length")
            if raw_cl is not None:
                try:
                    cl = int(raw_cl)
                except ValueError:
                    cl = None
        if cl is not None and cl > max_bytes:
            raise SourceError(f"response from {url} exceeds {max_bytes} byte limit ({cl} bytes)")

        chunks: List[bytes] = []
        total = 0
        while True:
            chunk = resp.read(65536)
            if not chunk:
                break
            total += len(chunk)
            if total > max_bytes:
                raise SourceError(f"response from {url} exceeds {max_bytes} byte limit")
            chunks.append(chunk)
        return b"".join(chunks)


def _read_bounded_file(path: Path, *, max_bytes: int) -> bytes:
    if not path.is_file():
        raise SourceError(f"file not found: {path}")
    size = path.stat().st_size
    if size > max_bytes:
        raise SourceError(f"file {path} exceeds {max_bytes} byte limit ({size} bytes)")
    return path.read_bytes()


def _fetch_relative_bytes(
    source_str: str,
    rel_name: str,
    *,
    max_bytes: int = MAX_INDEX_BYTES,
    timeout: int = DEFAULT_TIMEOUT,
    opener: Optional[Opener] = None,
) -> bytes:
    local_dir = _local_dir_from_source(source_str)
    if local_dir is not None:
        return _read_bounded_file(local_dir / rel_name, max_bytes=max_bytes)
    if _is_https_url(source_str):
        target = urljoin(source_str, rel_name)
        return _read_bounded_http(target, max_bytes=max_bytes, timeout=timeout, opener=opener)
    raise SourceError(f"unsupported source URL (only https://, file://, or local folders allowed): {source_str}")


def _discover_pubkey(
    source_str: str,
    *,
    timeout: int = DEFAULT_TIMEOUT,
    opener: Optional[Opener] = None,
) -> str:
    """Find a .pub file at a source for initial TOFU trust or local-folder verify."""
    local_dir = _local_dir_from_source(source_str)
    if local_dir is not None:
        for cand_name in ("key.pub", "g80-source.pub", "test.pub"):
            cand = local_dir / cand_name
            if cand.is_file():
                return cand.read_text(encoding="utf-8")
        pubs = sorted(local_dir.glob("*.pub"))
        if len(pubs) == 1:
            return pubs[0].read_text(encoding="utf-8")
        raise SourceError(f"no public key (.pub) found in {local_dir}")

    for cand_name in ("key.pub", "g80-source.pub"):
        try:
            raw = _fetch_relative_bytes(
                source_str, cand_name, max_bytes=16384, timeout=timeout, opener=opener
            )
            return raw.decode("utf-8")
        except SourceError:
            continue
    raise SourceError(f"no public key found at {source_str} (provide a .pub key)")


def _sources_file(config_dir: Optional[Union[str, Path]] = None) -> Path:
    cfg = Path(config_dir) if config_dir is not None else get_config_dir()
    return cfg / "sources.json"


def _load_pinned_records(config_dir: Optional[Union[str, Path]] = None) -> List[Dict[str, Any]]:
    sf = _sources_file(config_dir)
    if not sf.is_file():
        return []
    try:
        data = json.loads(sf.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as exc:
        raise SourceError(f"corrupt sources config {sf}: {exc}") from exc
    if not isinstance(data, list):
        raise SourceError(f"corrupt sources config {sf}: expected JSON list")
    return [item for item in data if isinstance(item, dict)]


def _save_pinned_records(
    records: List[Dict[str, Any]], config_dir: Optional[Union[str, Path]] = None
) -> None:
    sf = _sources_file(config_dir)
    sf.parent.mkdir(parents=True, exist_ok=True)
    tmp = sf.with_suffix(".tmp")
    tmp.write_text(json.dumps(records, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    os.replace(tmp, sf)


# feature: sources.default
def default_source() -> Source:
    """Return the built-in default source descriptor."""
    pub: Optional[str] = None
    kid: Optional[str] = None
    try:
        pub = load_default_pubkey()
        kid = g80card.parse_pubkey(pub).key_id.hex()
    except SourceError:
        pass
    return Source(
        url=DEFAULT_SOURCE_URL,
        name=DEFAULT_SOURCE_NAME,
        pubkey_text=pub,
        pinned=True,
        key_id=kid,
        is_default=True,
    )


def list_sources(config_dir: Optional[Union[str, Path]] = None) -> List[Source]:
    """Return the default source followed by all pinned user-added sources."""
    out = [default_source()]
    for rec in _load_pinned_records(config_dir):
        url = str(rec.get("url") or "")
        if not url:
            continue
        out.append(
            Source(
                url=url,
                name=str(rec.get("name") or url),
                pubkey_text=rec.get("pubkey_text"),
                pinned=True,
                key_id=rec.get("key_id"),
                is_default=False,
            )
        )
    return out


def _find_pinned_record(
    norm_url: str, records: List[Dict[str, Any]]
) -> Optional[Dict[str, Any]]:
    key = source_key(norm_url)
    for rec in records:
        if isinstance(rec.get("url"), str) and source_key(rec["url"]) == key:
            return rec
    return None


def _same_key(a: object, b: object) -> bool:
    """The same signing key, whatever the comment line and line ends of the two .pub texts say."""
    try:
        ka, kb = g80card.parse_pubkey(a), g80card.parse_pubkey(b)
    except g80card.MinisignError:
        return False
    return (ka.key_id, ka.public_key) == (kb.key_id, kb.public_key)


def _pin_source(
    norm_url: str,
    name: str,
    pubkey_text: str,
    config_dir: Optional[Union[str, Path]] = None,
) -> Source:
    pk = g80card.parse_pubkey(pubkey_text)
    key_id_hex = pk.key_id.hex()
    records = _load_pinned_records(config_dir)
    existing = _find_pinned_record(norm_url, records)
    if existing is not None:
        if not _same_key(existing.get("pubkey_text"), pubkey_text):
            raise SourceError(
                f"key mismatch for pinned source {norm_url}: "
                f"pinned key {existing.get('key_id')}, got {key_id_hex}"
            )
        return Source(
            url=norm_url,
            name=str(existing.get("name") or name),
            pubkey_text=pubkey_text,
            pinned=True,
            key_id=key_id_hex,
            is_default=False,
        )

    records.append(
        {
            "url": norm_url,
            "name": name,
            "key_id": key_id_hex,
            "pubkey_text": pubkey_text,
        }
    )
    _save_pinned_records(records, config_dir)
    return Source(
        url=norm_url,
        name=name,
        pubkey_text=pubkey_text,
        pinned=True,
        key_id=key_id_hex,
        is_default=False,
    )


# feature: sources.tofu
def add_source(
    url: Union[str, Path],
    *,
    pubkey_text: Optional[str] = None,
    name: Optional[str] = None,
    config_dir: Optional[Union[str, Path]] = None,
    timeout: int = DEFAULT_TIMEOUT,
    opener: Optional[Opener] = None,
) -> Source:
    """Add and pin a source using Trust On First Use (spec 91 section 1)."""
    norm_url = normalize_source_url(url)
    if is_default_source(norm_url):
        raise SourceError("cannot override the built-in default source")

    records = _load_pinned_records(config_dir)
    existing = _find_pinned_record(norm_url, records)

    if pubkey_text is None:
        if existing is not None and isinstance(existing.get("pubkey_text"), str):
            pubkey_text = str(existing["pubkey_text"])
        else:
            pubkey_text = _discover_pubkey(norm_url, timeout=timeout, opener=opener)

    try:
        pk = g80card.parse_pubkey(pubkey_text)
    except g80card.MinisignError as exc:
        raise SourceError(f"invalid public key: {exc}") from exc

    if existing is not None:
        if not _same_key(existing.get("pubkey_text"), pubkey_text):
            raise SourceError(
                f"refusing key change for pinned source {norm_url} "
                f"(pinned {existing.get('key_id')}, got {pk.key_id.hex()})"
            )

    # Verify the source's index before pinning it.
    index_bytes = _fetch_relative_bytes(
        norm_url, "index.json", max_bytes=MAX_INDEX_BYTES, timeout=timeout, opener=opener
    )
    sig_bytes = _fetch_relative_bytes(
        norm_url, "index.json.minisig", max_bytes=MAX_INDEX_BYTES, timeout=timeout, opener=opener
    )
    try:
        parsed = g80card.verify_and_parse_index(
            index_bytes, sig_bytes.decode("utf-8"), pubkey_text
        )
    except (g80card.MinisignError, ValueError, UnicodeDecodeError) as exc:
        raise SourceError(f"source verification failed for {norm_url}: {exc}") from exc

    resolved_name = name or str(parsed.get("name") or norm_url)
    return _pin_source(norm_url, resolved_name, pubkey_text, config_dir=config_dir)


def remove_source(
    url: Union[str, Path], *, config_dir: Optional[Union[str, Path]] = None
) -> bool:
    """Remove a user-added source from config. Returns True if removed."""
    norm_url = normalize_source_url(url)
    if is_default_source(norm_url):
        raise SourceError("cannot remove the default source")
    records = _load_pinned_records(config_dir)
    new_records = [rec for rec in records if not (isinstance(rec.get("url"), str) and source_key(rec["url"]) == source_key(norm_url))]
    if len(new_records) == len(records):
        return False
    _save_pinned_records(new_records, config_dir)
    return True


# feature: sources.third_party
def fetch_listed(
    source: Optional[Union[str, Path]] = None,
    *,
    timeout: int = DEFAULT_TIMEOUT,
    opener: Optional[Opener] = None,
) -> List[ListedSource]:
    """The third-party sources an owner may turn on: community.json, signed with the default source's key.

    ``source`` (a dev override) replaces the default source, with the key found there."""
    if source is None or is_default_source(source):
        base, pub = DEFAULT_SOURCE_URL, load_default_pubkey()
    else:
        base = normalize_source_url(source)
        pub = _discover_pubkey(base, timeout=timeout, opener=opener)
    data = _fetch_relative_bytes(base, "community.json", timeout=timeout, opener=opener)
    sig = _fetch_relative_bytes(base, "community.json.minisig", timeout=timeout, opener=opener)
    try:
        parsed = g80card.verify_and_parse_community(data, sig.decode("utf-8"), pub)
    except (g80card.MinisignError, ValueError, UnicodeDecodeError) as exc:
        raise SourceError(f"list verification failed for {base}: {exc}") from exc
    return [
        ListedSource(
            url=e["url"],
            name=e["name"],
            maintainer=e["maintainer"],
            repo=e["repo"],
            description=e["description"],
            pubkey_text=g80card.pubkey_text_from_line(e["pubkey"]),
        )
        for e in parsed["sources"]
    ]


# feature: sources.first_wins
def package_owners(indexes: List[Dict[str, Any]]) -> Dict[str, int]:
    """Which index each package id comes from: the first that lists it (spec 91 section 6), so an added
    source can never replace the system or an app of a source before it, whatever version it claims."""
    owners: Dict[str, int] = {}
    for pos, index in enumerate(indexes):
        for pkg in index.get("packages", []):
            owners.setdefault(str(pkg.get("id")), pos)
    return owners


# feature: crypto.minisign
def fetch(
    source_or_url: Union[Source, str, Path],
    *,
    config_dir: Optional[Union[str, Path]] = None,
    pubkey_text: Optional[str] = None,
    allow_tofu: bool = True,
    pin_on_tofu: bool = True,
    timeout: int = DEFAULT_TIMEOUT,
    opener: Optional[Opener] = None,
) -> Dict[str, Any]:
    """Fetch, signature-verify, and parse index.json from a source.

    Enforces TOFU pinning for added sources: once a source URL is pinned in
    ``config_dir``, a subsequent index signed by any other key is refused.
    """
    if isinstance(source_or_url, Source):
        norm_url = normalize_source_url(source_or_url.url)
        is_def = source_or_url.is_default or is_default_source(norm_url)
        pinned_pub = source_or_url.pubkey_text if source_or_url.pinned else None
    else:
        norm_url = normalize_source_url(source_or_url)
        is_def = is_default_source(norm_url)
        pinned_pub = None

    if is_def:
        verify_pub = load_default_pubkey()
        already_pinned = True
    else:
        records = _load_pinned_records(config_dir)
        existing = _find_pinned_record(norm_url, records)
        if existing is not None and isinstance(existing.get("pubkey_text"), str):
            verify_pub = str(existing["pubkey_text"])
            if pubkey_text is not None:
                try:
                    passed_kid = g80card.parse_pubkey(pubkey_text).key_id.hex()
                except g80card.MinisignError as exc:
                    raise SourceError(f"invalid public key: {exc}") from exc
                if not _same_key(verify_pub, pubkey_text):
                    raise SourceError(
                        f"refusing key change for pinned source {norm_url} "
                        f"(pinned {existing.get('key_id')}, got {passed_kid})"
                    )
            already_pinned = True
        elif pinned_pub is not None:
            verify_pub = pinned_pub
            already_pinned = True
        elif allow_tofu:
            verify_pub = pubkey_text or _discover_pubkey(norm_url, timeout=timeout, opener=opener)
            already_pinned = False
        else:
            raise SourceError(f"source {norm_url} has no pinned public key")

    index_bytes = _fetch_relative_bytes(
        norm_url, "index.json", max_bytes=MAX_INDEX_BYTES, timeout=timeout, opener=opener
    )
    sig_bytes = _fetch_relative_bytes(
        norm_url, "index.json.minisig", max_bytes=MAX_INDEX_BYTES, timeout=timeout, opener=opener
    )

    try:
        parsed = g80card.verify_and_parse_index(
            index_bytes, sig_bytes.decode("utf-8"), verify_pub
        )
    except (g80card.MinisignError, ValueError, UnicodeDecodeError) as exc:
        raise SourceError(f"source verification failed for {norm_url}: {exc}") from exc

    if not already_pinned and pin_on_tofu:
        _pin_source(
            norm_url,
            str(parsed.get("name") or norm_url),
            verify_pub,
            config_dir=config_dir,
        )

    return parsed


def fetch_local_folder(folder: Union[str, Path]) -> Tuple[Dict[str, Any], Path]:
    """Verify and parse a local folder containing index.json + .minisig + .pub."""
    folder_path = Path(folder).expanduser().resolve()
    if not folder_path.is_dir():
        raise SourceError(f"local source folder does not exist: {folder}")
    pub = _discover_pubkey(str(folder_path))
    parsed = fetch(
        str(folder_path),
        pubkey_text=pub,
        allow_tofu=True,
        pin_on_tofu=False,
    )
    return parsed, folder_path
