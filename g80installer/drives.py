"""Removable drive detection and safe ejection for macOS, Windows, and Linux."""

from dataclasses import dataclass
import ctypes
import os
from pathlib import Path
import plistlib
import re
import shutil
import subprocess
import sys
from typing import Any, Callable, Dict, List, Optional, Protocol, Sequence, Tuple, Union

from ._platform import g80card


DRIVE_REMOVABLE = 2


class DriveError(RuntimeError):
    """Raised when listing or ejecting a removable drive fails."""


@dataclass(frozen=True)
class Drive:
    """A mounted removable drive candidate."""

    mount: str
    label: str
    fs: str
    size_bytes: int
    free_bytes: int
    device: str
    kind_hint: str


class CommandResult(Protocol):
    returncode: int
    stdout: Union[bytes, str]
    stderr: Union[bytes, str]


CommandRunner = Callable[[Sequence[str]], CommandResult]


class WindowsDriveAPI(Protocol):
    """Injectable Windows drive query interface."""

    def get_logical_drives(self) -> int: ...

    def get_drive_type(self, root_path: str) -> int: ...

    def get_volume_information(self, root_path: str) -> Optional[Tuple[str, str]]: ...

    def get_disk_free_space(self, root_path: str) -> Tuple[int, int]: ...


def _default_runner(cmd: Sequence[str]) -> subprocess.CompletedProcess:
    return subprocess.run(list(cmd), capture_output=True, check=False)


class _CTypesWindowsDriveAPI:
    """Windows drive query implementation using kernel32 via ctypes."""

    def __init__(self) -> None:
        self._kernel32 = ctypes.windll.kernel32  # type: ignore[attr-defined]

    def get_logical_drives(self) -> int:
        return int(self._kernel32.GetLogicalDrives())

    def get_drive_type(self, root_path: str) -> int:
        return int(self._kernel32.GetDriveTypeW(ctypes.c_wchar_p(root_path)))

    def get_volume_information(self, root_path: str) -> Optional[Tuple[str, str]]:
        vol_name = ctypes.create_unicode_buffer(261)
        fs_name = ctypes.create_unicode_buffer(261)
        ok = self._kernel32.GetVolumeInformationW(
            ctypes.c_wchar_p(root_path),
            vol_name,
            len(vol_name),
            None,
            None,
            None,
            fs_name,
            len(fs_name),
        )
        if not ok:
            return None
        return vol_name.value, fs_name.value

    def get_disk_free_space(self, root_path: str) -> Tuple[int, int]:
        free_avail = ctypes.c_uint64(0)
        total_bytes = ctypes.c_uint64(0)
        total_free = ctypes.c_uint64(0)
        ok = self._kernel32.GetDiskFreeSpaceExW(
            ctypes.c_wchar_p(root_path),
            ctypes.byref(free_avail),
            ctypes.byref(total_bytes),
            ctypes.byref(total_free),
        )
        if not ok:
            return 0, 0
        return int(free_avail.value), int(total_bytes.value)


def _as_bytes(data: Union[bytes, str]) -> bytes:
    return data if isinstance(data, bytes) else data.encode("utf-8", errors="replace")


def _as_text(data: Union[bytes, str]) -> str:
    return data.decode("utf-8", errors="replace") if isinstance(data, bytes) else data


def _macos_kind_hint(info: Dict[str, Any]) -> str:
    tokens = " ".join(
        str(info.get(k, "") or "")
        for k in ("BusProtocol", "MediaName", "IORegistryEntryName", "DeviceTreePath")
    ).lower()
    if "secure digital" in tokens or "card reader" in tokens or re.search(
        r"\b(?:sd|sdhc|sdxc|microsd|mmc)\b", tokens
    ):
        return "sd"
    if "usb" in tokens:
        return "usb"
    return "removable"


_SKIP_PARTITION_CONTENT = {
    "EFI",
    "GUID_partition_scheme",
    "FDisk_partition_scheme",
    "Apple_partition_scheme",
    "Apple_APFS_Container",
}


def _list_macos_drives(runner: CommandRunner) -> List[Drive]:
    res = runner(["diskutil", "list", "-plist", "external", "physical"])
    if res.returncode != 0:
        raise DriveError(f"diskutil list failed: {_as_text(res.stderr).strip()}")

    try:
        plist = plistlib.loads(_as_bytes(res.stdout))
    except Exception as exc:
        raise DriveError(f"invalid plist from diskutil list: {exc}") from exc

    candidates: List[Dict[str, Any]] = []
    for disk in plist.get("AllDisksAndPartitions", []):
        if not isinstance(disk, dict):
            continue
        if disk.get("OSInternal") is True:
            continue

        parts = disk.get("Partitions") or []
        apfs_vols = disk.get("APFSVolumes") or []
        if parts:
            for part in parts:
                if isinstance(part, dict):
                    candidates.append(part)
        if apfs_vols:
            for vol in apfs_vols:
                if isinstance(vol, dict) and vol.get("OSInternal") is not True:
                    candidates.append(vol)
        if not parts and not apfs_vols and disk.get("MountPoint"):
            candidates.append(disk)

    drives: List[Drive] = []
    seen_mounts = set()
    for part in candidates:
        dev_id = part.get("DeviceIdentifier")
        if not isinstance(dev_id, str) or not dev_id:
            continue
        content = str(part.get("Content") or "")
        if content in _SKIP_PARTITION_CONTENT and not part.get("MountPoint"):
            continue
        if "MountPoint" in part and not part.get("MountPoint"):
            continue

        info_res = runner(["diskutil", "info", "-plist", dev_id])
        if info_res.returncode != 0:
            continue
        try:
            info = plistlib.loads(_as_bytes(info_res.stdout))
        except Exception:
            continue
        if not isinstance(info, dict):
            continue

        if info.get("Internal") is True or info.get("OSInternal") is True or info.get("OSInternalMedia") is True:
            continue
        if info.get("VirtualOrPhysical") == "Virtual":
            continue
        if info.get("RemovableMediaOrExternalDevice") is False:
            continue

        mount = info.get("MountPoint") or part.get("MountPoint") or ""
        if not isinstance(mount, str) or not mount:
            continue
        if mount == "/" or mount.startswith("/System/"):
            continue
        if mount in seen_mounts:
            continue
        seen_mounts.add(mount)

        label = str(info.get("VolumeName") or part.get("VolumeName") or Path(mount).name or "")
        fs = str(
            info.get("FilesystemUserVisibleName")
            or info.get("FilesystemName")
            or info.get("FilesystemType")
            or ""
        )
        size_bytes = int(info.get("TotalSize") or info.get("Size") or part.get("Size") or 0)
        if "FreeSpace" in info:
            free_bytes = int(info["FreeSpace"])
        elif "APFSContainerFree" in info:
            free_bytes = int(info["APFSContainerFree"])
        elif os.path.exists(mount):
            free_bytes = int(shutil.disk_usage(mount).free)
        else:
            free_bytes = 0

        device = str(info.get("DeviceNode") or f"/dev/{dev_id}")
        drives.append(
            Drive(
                mount=mount,
                label=label,
                fs=fs,
                size_bytes=size_bytes,
                free_bytes=free_bytes,
                device=device,
                kind_hint=_macos_kind_hint(info),
            )
        )

    return drives


def _list_windows_drives(win_api: WindowsDriveAPI) -> List[Drive]:
    mask = win_api.get_logical_drives()
    drives: List[Drive] = []
    for idx in range(26):
        if not (mask & (1 << idx)):
            continue
        letter = chr(ord("A") + idx)
        root_path = f"{letter}:\\"
        if win_api.get_drive_type(root_path) != DRIVE_REMOVABLE:
            continue
        vol_info = win_api.get_volume_information(root_path)
        if vol_info is None:
            continue
        label, fs_name = vol_info
        free_bytes, size_bytes = win_api.get_disk_free_space(root_path)
        drives.append(
            Drive(
                mount=root_path,
                label=label,
                fs=fs_name,
                size_bytes=int(size_bytes),
                free_bytes=int(free_bytes),
                device=root_path,
                kind_hint="removable",
            )
        )
    return drives


def _unescape_proc_mount(path_text: str) -> str:
    return (
        path_text.replace("\\040", " ")
        .replace("\\011", "\t")
        .replace("\\012", "\n")
        .replace("\\134", "\\")
    )


def _linux_base_block(dev_path: str) -> Optional[str]:
    if not dev_path.startswith("/dev/"):
        return None
    name = dev_path[len("/dev/"):]
    if name.startswith(("mmcblk", "nvme")):
        m = re.match(r"^((?:mmcblk|nvme)\d+(?:n\d+)?)p\d+$", name)
        return m.group(1) if m else name
    m = re.match(r"^([a-zA-Z]+)\d+$", name)
    return m.group(1) if m else name


def _list_linux_drives(
    *,
    proc_mounts_path: Union[str, Path] = "/proc/mounts",
    sys_block_dir: Union[str, Path] = "/sys/block",
    disk_usage_fn: Optional[Callable[[str], Tuple[int, int]]] = None,
) -> List[Drive]:
    mounts_file = Path(proc_mounts_path)
    if not mounts_file.is_file():
        return []
    sys_block = Path(sys_block_dir)
    drives: List[Drive] = []
    seen_mounts = set()

    for line in mounts_file.read_text(encoding="utf-8", errors="replace").splitlines():
        parts = line.split()
        if len(parts) < 3:
            continue
        dev, raw_mount, fs_type = parts[0], parts[1], parts[2]
        mount = _unescape_proc_mount(raw_mount)
        if mount in seen_mounts or mount == "/":
            continue
        base = _linux_base_block(dev)
        if not base:
            continue
        rem_file = sys_block / base / "removable"
        is_mmc = base.startswith("mmcblk")
        is_removable = rem_file.is_file() and rem_file.read_text(encoding="utf-8", errors="replace").strip() == "1"
        if not is_removable and not is_mmc:
            continue
        seen_mounts.add(mount)
        if disk_usage_fn is not None:
            total_b, free_b = disk_usage_fn(mount)
        elif os.path.exists(mount):
            du = shutil.disk_usage(mount)
            total_b, free_b = du.total, du.free
        else:
            total_b, free_b = 0, 0

        drives.append(
            Drive(
                mount=mount,
                label=Path(mount).name,
                fs=fs_type,
                size_bytes=int(total_b),
                free_bytes=int(free_b),
                device=dev,
                kind_hint="sd" if is_mmc else "usb",
            )
        )
    return drives


# feature: drives.list
def list_drives(
    *,
    platform: Optional[str] = None,
    runner: Optional[CommandRunner] = None,
    win_api: Optional[WindowsDriveAPI] = None,
    proc_mounts_path: Union[str, Path] = "/proc/mounts",
    sys_block_dir: Union[str, Path] = "/sys/block",
    disk_usage_fn: Optional[Callable[[str], Tuple[int, int]]] = None,
) -> List[Drive]:
    """List mounted removable drives for the current (or specified) OS."""
    plat = platform or sys.platform
    if plat == "darwin":
        return _list_macos_drives(runner or _default_runner)
    if plat == "win32":
        api = win_api if win_api is not None else _CTypesWindowsDriveAPI()
        return _list_windows_drives(api)
    if plat.startswith("linux"):
        return _list_linux_drives(
            proc_mounts_path=proc_mounts_path,
            sys_block_dir=sys_block_dir,
            disk_usage_fn=disk_usage_fn,
        )
    return []


def _windows_flush_volume(mount: str) -> None:
    """Best-effort flush of open filesystem buffers on Windows."""
    if sys.platform != "win32":
        return
    letter = mount.rstrip("\\/").rstrip(":")
    if len(letter) != 1:
        return
    # Flush via python os.sync if present; FlushFileBuffers on volume requires admin
    # unless write handles are already flushed (which apply/g80card does via os.fsync).
    if hasattr(os, "sync"):
        os.sync()


# feature: drives.eject
def eject(
    drive: Union[Drive, str, Path],
    *,
    platform: Optional[str] = None,
    runner: Optional[CommandRunner] = None,
) -> None:
    """Flush caches and safely eject a removable drive.

    Windows uses ``os.sync``/flushed writes followed by PowerShell
    ``Shell.Application`` ``InvokeVerb('Eject')`` rather than raw
    ``IOCTL_STORAGE_EJECT_MEDIA`` because Shell eject dismounts the filesystem
    and clears Explorer's volume state cleanly without Administrator privileges.
    """
    mount = drive.mount if isinstance(drive, Drive) else str(drive)
    if not mount or mount == "/":
        raise DriveError(f"refusing to eject invalid mount {mount!r}")

    g80card.sync_volume(mount)

    plat = platform or sys.platform
    run = runner or _default_runner

    if plat == "darwin":
        res = run(["diskutil", "eject", mount])
        if res.returncode != 0:
            msg = _as_text(res.stderr).strip() or _as_text(res.stdout).strip()
            raise DriveError(f"diskutil eject failed for {mount}: {msg}")
        return

    if plat == "win32":
        _windows_flush_volume(mount)
        drive_root = mount.rstrip("\\/")
        if len(drive_root) == 2 and drive_root[1] == ":":
            drive_root += "\\"
        ps_script = (
            "$ErrorActionPreference = 'Stop'; "
            f"$d = '{drive_root}'; "
            "$sh = New-Object -ComObject Shell.Application; "
            "$item = $sh.Namespace(17).ParseName($d); "
            "if (-not $item) { throw \"Drive not found: $d\" }; "
            "$item.InvokeVerb('Eject')"
        )
        res = run(["powershell", "-NoProfile", "-NonInteractive", "-Command", ps_script])
        if res.returncode != 0:
            msg = _as_text(res.stderr).strip() or _as_text(res.stdout).strip()
            raise DriveError(f"Windows eject failed for {mount}: {msg}")
        return

    if plat.startswith("linux"):
        res = run(["umount", mount])
        if res.returncode != 0:
            msg = _as_text(res.stderr).strip() or _as_text(res.stdout).strip()
            raise DriveError(f"umount failed for {mount}: {msg}")
        return

    raise DriveError(f"eject unsupported on platform {plat!r}")
