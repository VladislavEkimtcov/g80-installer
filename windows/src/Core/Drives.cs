// Removable drives and safe eject, natively (mac: Drives.swift). The reference lists removable volumes via
// kernel32 and ejects through PowerShell's Shell.Application; here: DriveInfo plus the storage bus type
// (IOCTL_STORAGE_QUERY_PROPERTY) for SD vs USB, and an eject that locks, dismounts and ejects the volume
// itself (DeviceIoControl), falling back to Explorer's own Eject verb when Windows lets only Explorer do it.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace G80Apps
{
    public sealed class Drive
    {
        public string Mount;
        public string Label;
        public string Fs;
        public long SizeBytes;
        public long FreeBytes;
        public string Device;
        public string KindHint;  // sd | usb | removable

        public override bool Equals(object o)
        {
            Drive d = o as Drive;
            return d != null && d.Mount == Mount && d.Label == Label && d.Fs == Fs && d.SizeBytes == SizeBytes &&
                   d.FreeBytes == FreeBytes && d.Device == Device && d.KindHint == KindHint;
        }

        public override int GetHashCode() { return (Mount ?? "").GetHashCode(); }

        public static bool ListsEqual(List<Drive> a, List<Drive> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++) if (!a[i].Equals(b[i])) return false;
            return true;
        }
    }

    public sealed class DriveException : G80Exception
    {
        public DriveException(string m) : base(m) { }
    }

    // feature: drives.list, drives.eject
    public static class Drives
    {
        // ---- list

        /// <summary>Removable volumes, plus fixed ones on a USB, SD or MMC bus: some USB card readers and USB
        /// disks report themselves as fixed (Rufus and Etcher's drivelist decide by the bus for the same reason).
        /// Never the drive Windows, Program Files or the person's own folders are on.</summary>
        public static List<Drive> List()
        {
            List<Drive> o = new List<Drive>();
            if (!FS.IsWindows) return o;
            HashSet<string> system = SystemRoots();
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady || system.Contains(d.Name.ToUpperInvariant())) continue;
                    if (d.DriveType == DriveType.Fixed)
                    {
                        int bus = BusType(d.Name);
                        if (bus != BusUsb && bus != BusSd && bus != BusMmc) continue;
                    }
                    else if (d.DriveType != DriveType.Removable)
                    {
                        continue;
                    }
                    Drive x = new Drive();
                    x.Mount = d.Name;  // "E:\"
                    x.Label = d.VolumeLabel ?? "";
                    x.Fs = d.DriveFormat ?? "";
                    x.SizeBytes = d.TotalSize;
                    x.FreeBytes = d.AvailableFreeSpace;
                    x.Device = d.Name;
                    x.KindHint = KindHint(d.Name);
                    o.Add(x);
                }
                catch (Exception)
                {
                    // a slot with no card, or a drive that went away while we looked
                }
            }
            return o;
        }

        /// <summary>Every direct subfolder of folder is a drive (--fake-drives, as list_fake_drives).</summary>
        public static List<Drive> ListFake(string folder)
        {
            string root = FS.ExpandUser(folder);
            List<Drive> o = new List<Drive>();
            if (!FS.IsDir(root)) return o;
            List<string> names = FS.ListDirOrEmpty(root);
            names.Sort(delegate (string a, string b) { return Py.CodePointCompare(a.ToLowerInvariant(), b.ToLowerInvariant()); });
            foreach (string n in names)
            {
                if (n.StartsWith(".")) continue;
                string p = FS.Join(root, n);
                if (!FS.IsDir(p)) continue;
                long[] u = FS.DiskUsage(p);
                bool hasXml = FS.IsFile(FS.Join(p, ".lge.upgrade.xml")) || FS.IsFile(FS.Join(p, "g80apps", ".installer", "stash", ".lge.upgrade.xml"));
                Drive d = new Drive();
                d.Mount = p;
                d.Label = n;
                d.Fs = "FAT32";
                d.SizeBytes = u[0];
                d.FreeBytes = u[1];
                d.Device = "fake://" + n;
                d.KindHint = hasXml ? "sd" : "usb";
                o.Add(d);
            }
            return o;
        }

        const int BusUsb = 0x07, BusSd = 0x0C, BusMmc = 0x0D;

        static HashSet<string> SystemRoots()
        {
            HashSet<string> roots = new HashSet<string>();
            Environment.SpecialFolder[] folders = {
                Environment.SpecialFolder.Windows, Environment.SpecialFolder.System, Environment.SpecialFolder.ProgramFiles,
                Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.ApplicationData,
            };
            foreach (Environment.SpecialFolder f in folders)
            {
                try
                {
                    string p = Environment.GetFolderPath(f);
                    if (!string.IsNullOrEmpty(p)) roots.Add(Path.GetPathRoot(p).ToUpperInvariant());
                }
                catch (Exception) { }
            }
            return roots;
        }

        // ---- Win32

        const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
        const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2;
        const uint OPEN_EXISTING = 3;
        const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x2D1400;
        const uint FSCTL_LOCK_VOLUME = 0x90018, FSCTL_DISMOUNT_VOLUME = 0x90020;
        const uint IOCTL_STORAGE_MEDIA_REMOVAL = 0x2D4804, IOCTL_STORAGE_EJECT_MEDIA = 0x2D4808;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inSize, byte[] outBuf, int outSize, out int returned, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool FlushFileBuffers(SafeFileHandle h);

        static string VolumePath(string mount)
        {
            string letter = mount.TrimEnd('\\', '/');
            if (letter.Length != 2 || letter[1] != ':') throw new DriveException("refusing to eject invalid mount '" + mount + "'");
            return "\\\\.\\" + letter;
        }

        static int I32(byte[] b, int o) { return b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24; }

        static string AsciiAt(byte[] b, int off)
        {
            if (off <= 0 || off >= b.Length) return "";
            int end = off;
            while (end < b.Length && b[end] != 0) end++;
            return System.Text.Encoding.ASCII.GetString(b, off, end - off).Trim();
        }

        /// <summary>The storage descriptor of the volume's disk (IOCTL_STORAGE_QUERY_PROPERTY needs no access
        /// rights), or null.</summary>
        static byte[] Descriptor(string mount)
        {
            try
            {
                using (SafeFileHandle h = CreateFileW(VolumePath(mount), 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) return null;
                    byte[] query = new byte[12];  // StorageDeviceProperty (0), PropertyStandardQuery (0)
                    byte[] desc = new byte[1024];
                    int got;
                    if (!DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, query, query.Length, desc, desc.Length, out got, IntPtr.Zero) || got < 32)
                        return null;
                    return desc;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        static int BusType(string mount)
        {
            byte[] desc = Descriptor(mount);
            return desc == null ? -1 : I32(desc, 28);
        }

        /// <summary>SD (the bus says SD/MMC, or the reader names itself so), USB, else removable.</summary>
        public static string KindHint(string mount)
        {
            byte[] desc = Descriptor(mount);
            if (desc == null) return "removable";
            int bus = I32(desc, 28);
            string tokens = (AsciiAt(desc, I32(desc, 12)) + " " + AsciiAt(desc, I32(desc, 16))).ToLowerInvariant();
            if (bus == BusSd || bus == BusMmc || tokens.Contains("sd") || tokens.Contains("card") || tokens.Contains("mmc")) return "sd";
            if (bus == BusUsb) return "usb";
            return "removable";
        }

        // ---- eject

        static bool Mounted(string mount)
        {
            try { return new DriveInfo(mount).IsReady; }
            catch (Exception) { return false; }
        }

        /// <summary>Flush, lock, dismount and eject the volume. Throws DriveException with the system's reason.
        /// A slot that will not push the card out (a built-in reader) counts as ejected once the volume is
        /// dismounted, as Explorer's Eject leaves it.</summary>
        public static void Eject(string mount)
        {
            if (string.IsNullOrEmpty(mount) || mount == "/" || mount == "\\") throw new DriveException("refusing to eject invalid mount '" + mount + "'");
            string vol = VolumePath(mount);
            string reason = null;
            SafeFileHandle h0 = CreateFileW(vol, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h0.IsInvalid)
            {
                // a standard user may be refused write access to the volume; read access is enough to lock,
                // dismount and eject it (only the flush wants write access, and every file is flushed already)
                h0.Dispose();
                h0 = CreateFileW(vol, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            }
            using (SafeFileHandle h = h0)
            {
                if (h.IsInvalid)
                {
                    reason = new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message;
                }
                else
                {
                    int got;
                    FlushFileBuffers(h);
                    bool locked = false;
                    for (int i = 0; i < 20 && !locked; i++)
                    {
                        locked = DeviceIoControl(h, FSCTL_LOCK_VOLUME, null, 0, null, 0, out got, IntPtr.Zero);
                        if (!locked) Thread.Sleep(500);
                    }
                    if (!locked)
                    {
                        reason = "the card is in use (" + new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message + ")";
                    }
                    else if (!DeviceIoControl(h, FSCTL_DISMOUNT_VOLUME, null, 0, null, 0, out got, IntPtr.Zero))
                    {
                        reason = new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message;
                    }
                    else
                    {
                        byte[] allow = new byte[] { 0 };  // PREVENT_MEDIA_REMOVAL { FALSE }
                        DeviceIoControl(h, IOCTL_STORAGE_MEDIA_REMOVAL, allow, 1, null, 0, out got, IntPtr.Zero);
                        DeviceIoControl(h, IOCTL_STORAGE_EJECT_MEDIA, null, 0, null, 0, out got, IntPtr.Zero);
                        return;  // dismounted: safe to pull, whether or not the slot pushed it out
                    }
                }
            }
            // Windows lets only Explorer do it for this user: its own Eject verb, then wait for the volume to go
            if (ShellEject(mount))
            {
                for (int i = 0; i < 40; i++)
                {
                    if (!Mounted(mount)) return;
                    Thread.Sleep(500);
                }
            }
            throw new DriveException("could not eject " + mount + ": " + (reason ?? "Windows did not let go of it"));
        }

        /// <summary>Shell.Application's Eject verb on "This PC"'s item for the drive (what the reference runs
        /// through PowerShell), on an STA thread as the shell wants.</summary>
        static bool ShellEject(string mount)
        {
            bool ok = false;
            Thread t = new Thread(delegate ()
            {
                try
                {
                    Type shellType = Type.GetTypeFromProgID("Shell.Application");
                    if (shellType == null) return;
                    object shell = Activator.CreateInstance(shellType);
                    object folder = shellType.InvokeMember("NameSpace", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { 17 });
                    if (folder == null) return;
                    string root = mount.TrimEnd('\\', '/') + "\\";
                    object item = folder.GetType().InvokeMember("ParseName", System.Reflection.BindingFlags.InvokeMethod, null, folder, new object[] { root });
                    if (item == null) return;
                    item.GetType().InvokeMember("InvokeVerb", System.Reflection.BindingFlags.InvokeMethod, null, item, new object[] { "Eject" });
                    ok = true;
                }
                catch (Exception)
                {
                    ok = false;
                }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
            t.Join(30000);
            return ok;
        }
    }
}
