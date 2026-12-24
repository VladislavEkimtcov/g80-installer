"""Tests for removable drive detection and ejection (macOS, Windows, Linux)."""

from pathlib import Path
import plistlib
import subprocess
import tempfile
import unittest

from tests.helpers import REPO_ROOT  # noqa: F401
from g80installer.drives import Drive, DriveError, eject, list_drives


def _plist_bytes(obj) -> bytes:
    return plistlib.dumps(obj)


class FakeRunner:
    def __init__(self, responses):
        self.responses = responses
        self.calls = []

    def __call__(self, cmd):
        key = tuple(cmd)
        self.calls.append(key)
        if key in self.responses:
            rc, out, err = self.responses[key]
            return subprocess.CompletedProcess(list(cmd), rc, out, err)
        return subprocess.CompletedProcess(list(cmd), 1, b"", b"unexpected command")


class FakeWinAPI:
    def __init__(self, mask, types, volumes, spaces):
        self.mask = mask
        self.types = types
        self.volumes = volumes
        self.spaces = spaces

    def get_logical_drives(self) -> int:
        return self.mask

    def get_drive_type(self, root_path: str) -> int:
        return self.types.get(root_path, 1)

    def get_volume_information(self, root_path: str):
        return self.volumes.get(root_path)

    def get_disk_free_space(self, root_path: str):
        return self.spaces.get(root_path, (0, 0))


class TestDrives(unittest.TestCase):
    def test_macos_recorded_plists_sd_usb_and_internal_excluded(self):
        list_plist = {
            "AllDisks": ["disk0", "disk0s2", "disk4", "disk4s1", "disk5", "disk5s1"],
            "AllDisksAndPartitions": [
                # Internal disk (must NOT appear even if present in plist)
                {
                    "Content": "GUID_partition_scheme",
                    "DeviceIdentifier": "disk0",
                    "OSInternal": True,
                    "Size": 1000555581440,
                    "Partitions": [
                        {
                            "Content": "Apple_APFS",
                            "DeviceIdentifier": "disk0s2",
                            "MountPoint": "/",
                            "Size": 994662584320,
                        }
                    ],
                },
                # SD card "NO NAME" FAT32 at /Volumes/NO NAME
                {
                    "Content": "FDisk_partition_scheme",
                    "DeviceIdentifier": "disk4",
                    "OSInternal": False,
                    "Size": 31914983424,
                    "Partitions": [
                        {
                            "Content": "DOS_FAT_32",
                            "DeviceIdentifier": "disk4s1",
                            "MountPoint": "/Volumes/NO NAME",
                            "Size": 31910789120,
                            "VolumeName": "NO NAME",
                        }
                    ],
                },
                # USB stick
                {
                    "Content": "FDisk_partition_scheme",
                    "DeviceIdentifier": "disk5",
                    "OSInternal": False,
                    "Size": 15630148864,
                    "Partitions": [
                        {
                            "Content": "DOS_FAT_32",
                            "DeviceIdentifier": "disk5s1",
                            "MountPoint": "/Volumes/APPSUSB",
                            "Size": 15629099008,
                            "VolumeName": "APPSUSB",
                        }
                    ],
                },
            ],
        }
        sd_info = {
            "BusProtocol": "Secure Digital",
            "DeviceIdentifier": "disk4s1",
            "DeviceNode": "/dev/disk4s1",
            "Ejectable": True,
            "FilesystemName": "MS-DOS FAT32",
            "FilesystemUserVisibleName": "MS-DOS (FAT32)",
            "FreeSpace": 14_000_000_000,
            "Internal": False,
            "MediaName": "Apple SDXC Reader Media",
            "MountPoint": "/Volumes/NO NAME",
            "RemovableMedia": True,
            "RemovableMediaOrExternalDevice": True,
            "TotalSize": 31_910_789_120,
            "VolumeName": "NO NAME",
        }
        usb_info = {
            "BusProtocol": "USB",
            "DeviceIdentifier": "disk5s1",
            "DeviceNode": "/dev/disk5s1",
            "Ejectable": True,
            "FilesystemName": "MS-DOS FAT32",
            "FilesystemUserVisibleName": "MS-DOS (FAT32)",
            "FreeSpace": 12_000_000_000,
            "Internal": False,
            "MediaName": "SanDisk Ultra USB",
            "MountPoint": "/Volumes/APPSUSB",
            "RemovableMedia": True,
            "RemovableMediaOrExternalDevice": True,
            "TotalSize": 15_629_099_008,
            "VolumeName": "APPSUSB",
        }

        runner = FakeRunner(
            {
                ("diskutil", "list", "-plist", "external", "physical"): (
                    0,
                    _plist_bytes(list_plist),
                    b"",
                ),
                ("diskutil", "info", "-plist", "disk4s1"): (0, _plist_bytes(sd_info), b""),
                ("diskutil", "info", "-plist", "disk5s1"): (0, _plist_bytes(usb_info), b""),
            }
        )

        drives = list_drives(platform="darwin", runner=runner)
        self.assertEqual(len(drives), 2)
        self.assertEqual(
            drives[0],
            Drive(
                mount="/Volumes/NO NAME",
                label="NO NAME",
                fs="MS-DOS (FAT32)",
                size_bytes=31_910_789_120,
                free_bytes=14_000_000_000,
                device="/dev/disk4s1",
                kind_hint="sd",
            ),
        )
        self.assertEqual(drives[1].mount, "/Volumes/APPSUSB")
        self.assertEqual(drives[1].kind_hint, "usb")

    def test_macos_kind_hint_sdxc_and_sandisk(self):
        from g80installer.drives import _macos_kind_hint

        self.assertEqual(_macos_kind_hint({"BusProtocol": "USB", "MediaName": "Generic SDXC Reader"}), "sd")
        self.assertEqual(_macos_kind_hint({"BusProtocol": "USB", "MediaName": "MicroSD Adapter"}), "sd")
        self.assertEqual(_macos_kind_hint({"BusProtocol": "USB", "MediaName": "Mass Storage MMC"}), "sd")
        self.assertEqual(_macos_kind_hint({"BusProtocol": "USB", "MediaName": "SanDisk Ultra USB"}), "usb")

    def test_macos_filters_internal_even_if_disk_flag_false(self):
        list_plist = {
            "AllDisksAndPartitions": [
                {
                    "DeviceIdentifier": "disk9",
                    "OSInternal": False,
                    "Partitions": [
                        {
                            "DeviceIdentifier": "disk9s1",
                            "MountPoint": "/Volumes/InternalVol",
                            "Size": 500_000_000_000,
                        }
                    ],
                }
            ]
        }
        internal_info = {
            "DeviceIdentifier": "disk9s1",
            "DeviceNode": "/dev/disk9s1",
            "Internal": True,
            "MountPoint": "/Volumes/InternalVol",
            "RemovableMediaOrExternalDevice": False,
            "TotalSize": 500_000_000_000,
            "FreeSpace": 100_000_000_000,
            "VolumeName": "InternalVol",
        }
        runner = FakeRunner(
            {
                ("diskutil", "list", "-plist", "external", "physical"): (
                    0,
                    _plist_bytes(list_plist),
                    b"",
                ),
                ("diskutil", "info", "-plist", "disk9s1"): (0, _plist_bytes(internal_info), b""),
            }
        )
        self.assertEqual(list_drives(platform="darwin", runner=runner), [])

    def test_windows_removable_drives_fake_api(self):
        # Bits: C (2), D (3), E (4), F (5)
        mask = (1 << 2) | (1 << 3) | (1 << 4) | (1 << 5)
        api = FakeWinAPI(
            mask=mask,
            types={
                "C:\\": 3,  # DRIVE_FIXED (must not appear)
                "D:\\": 2,  # DRIVE_REMOVABLE but empty card reader slot
                "E:\\": 2,  # DRIVE_REMOVABLE SD card
                "F:\\": 5,  # DRIVE_CDROM
            },
            volumes={
                "C:\\": ("Windows", "NTFS"),
                "D:\\": None,
                "E:\\": ("NO NAME", "FAT32"),
                "F:\\": ("DISC", "CDFS"),
            },
            spaces={
                "E:\\": (12_345_678, 32_000_000_000),
            },
        )
        drives = list_drives(platform="win32", win_api=api)
        self.assertEqual(
            drives,
            [
                Drive(
                    mount="E:\\",
                    label="NO NAME",
                    fs="FAT32",
                    size_bytes=32_000_000_000,
                    free_bytes=12_345_678,
                    device="E:\\",
                    kind_hint="removable",
                )
            ],
        )

    def test_linux_removable_drives_fake_proc_mounts(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            mounts = root / "mounts"
            mounts.write_text(
                "/dev/nvme0n1p1 / ext4 rw 0 0\n"
                "/dev/sdb1 /media/user/NO\\040NAME vfat rw 0 0\n",
                encoding="utf-8",
            )
            sys_block = root / "sys_block"
            (sys_block / "nvme0n1").mkdir(parents=True)
            (sys_block / "nvme0n1" / "removable").write_text("0\n", encoding="utf-8")
            (sys_block / "sdb").mkdir(parents=True)
            (sys_block / "sdb" / "removable").write_text("1\n", encoding="utf-8")

            drives = list_drives(
                platform="linux",
                proc_mounts_path=mounts,
                sys_block_dir=sys_block,
                disk_usage_fn=lambda m: (32_000_000_000, 14_000_000_000),
            )
            self.assertEqual(len(drives), 1)
            self.assertEqual(drives[0].mount, "/media/user/NO NAME")
            self.assertEqual(drives[0].kind_hint, "usb")

    def test_eject_calls_injected_runner_macos_and_windows(self):
        mac_runner = FakeRunner(
            {("diskutil", "eject", "/Volumes/NO NAME"): (0, b"Volume NO NAME ejected\n", b"")}
        )
        eject("/Volumes/NO NAME", platform="darwin", runner=mac_runner)
        self.assertEqual(mac_runner.calls, [("diskutil", "eject", "/Volumes/NO NAME")])

        win_calls = []

        def win_runner(cmd):
            win_calls.append(cmd)
            return subprocess.CompletedProcess(list(cmd), 0, b"", b"")

        eject("E:\\", platform="win32", runner=win_runner)
        self.assertEqual(len(win_calls), 1)
        self.assertEqual(win_calls[0][0], "powershell")
        self.assertIn("InvokeVerb('Eject')", win_calls[0][-1])
        self.assertIn("E:\\", win_calls[0][-1])

        bad_runner = FakeRunner(
            {("diskutil", "eject", "/Volumes/BUSY"): (1, b"", b"Resource busy")}
        )
        with self.assertRaises(DriveError):
            eject("/Volumes/BUSY", platform="darwin", runner=bad_runner)
        with self.assertRaises(DriveError):
            eject("/", platform="darwin", runner=mac_runner)


if __name__ == "__main__":
    unittest.main()
