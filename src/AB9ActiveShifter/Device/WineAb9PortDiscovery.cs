using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AB9ActiveShifter.Core;
using Microsoft.Win32.SafeHandles;

namespace AB9ActiveShifter.Device
{
    /// <summary>
    /// Wine has live COM aliases without Windows USB/usbser registry entries. Validate the
    /// physical CDC interface in sysfs, then match file identities through prefix/dosdevices.
    /// Zero-access metadata handles perform no serial reads, writes or line configuration.
    /// Only the normal checked transaction opens the single selected SerialPort afterward.
    /// </summary>
    public static class WineAb9PortDiscovery
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);
        // Resolve Wine extensions only inside the Wine path. Native Windows has no such
        // exports; a static import would also break the Windows binding-verification probe.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate IntPtr UnixFileName(string directory);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private delegate IntPtr DosFileName(string directory);
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetProcessHeap();
        [DllImport("kernel32.dll")]
        private static extern bool HeapFree(IntPtr heap, uint flags, IntPtr memory);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share,
            IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoData data);

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInfoData
        {
            public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WrittenLow, WrittenHigh;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        public static bool IsWine
        {
            get { return GetProcAddress(GetModuleHandle("ntdll.dll"), "wine_get_version") != IntPtr.Zero; }
        }

        public static string FindPort()
        {
            string root = DosPath("/");
            string ttyRoot = Path.Combine(root, @"sys\class\tty");
            if (!Directory.Exists(ttyRoot))
                throw new IOException("Wine cannot access Linux sysfs. Expose the Linux root in this Wine prefix.");
            var devices = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string directory in Directory.GetDirectories(ttyRoot, "ttyACM*"))
            {
                try
                {
                    string device;
                    if (Ab9PortDiscovery.TryLinuxCdc(Path.GetFileName(directory),
                        File.ReadAllText(Path.Combine(directory, @"device\uevent")), out device))
                        devices.Add(device, directory);
                }
                catch (IOException) { } // Hot-unplugged while enumerating; never keep a cached identity.
                catch (UnauthorizedAccessException) { }
            }
            // Refuse multiple physical AB9s even if only one happens to have a usable COM alias.
            Ab9PortDiscovery.SelectMappedPort(devices.Keys, new KeyValuePair<string, string>[0]);
            if (devices.Count == 0) return null;

            string prefix = Environment.GetEnvironmentVariable("WINEPREFIX");
            if (string.IsNullOrEmpty(prefix))
            {
                string drive = UnixPath(@"C:\").TrimEnd('/');
                prefix = drive.Substring(0, drive.LastIndexOf('/'));
            }
            if (!prefix.StartsWith("/", StringComparison.Ordinal))
                throw new IOException("Wine prefix must have an absolute Linux path.");
            string aliases = Path.Combine(root, prefix.TrimStart('/').Replace('/', '\\'), "dosdevices");
            if (!Directory.Exists(aliases))
                throw new IOException("Wine's dosdevices directory is unavailable in this prefix.");
            var aliasNames = new List<string>();
            foreach (string entry in Directory.GetFileSystemEntries(aliases)) aliasNames.Add(Path.GetFileName(entry));
            var matches = new List<KeyValuePair<string, string>>();
            // SerialPort.GetPortNames() depends on the Windows serial inventory, which may
            // omit a usable Wine alias. Resolve only names currently present in this prefix.
            foreach (string port in Ab9PortDiscovery.ComAliases(aliasNames))
            {
                string aliasId = Identity(Path.Combine(aliases, port.ToLowerInvariant()));
                if (aliasId == null) continue;
                foreach (string device in devices.Keys)
                {
                    string path = Path.Combine(root, device.TrimStart('/').Replace('/', '\\'));
                    if (aliasId == Identity(path)) matches.Add(new KeyValuePair<string, string>(port, device));
                }
            }
            string selected = Ab9PortDiscovery.SelectMappedPort(devices.Keys, matches);
            if (selected == null)
                throw new IOException("AB9 is present in Linux, but no live Wine COM alias maps to its CDC interface. Restart SimHub after connecting the base.");
            foreach (var match in matches)
                if (match.Key == selected) Log.Info("AB9 discovery: Wine sysfs " + match.Value + " -> " + selected + ".");
            return selected;
        }

        private static string Identity(string path)
        {
            // No GENERIC_READ/WRITE, no SerialPort, no modem/baud IOCTL and no exclusive grab.
            using (var handle = CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
            {
                FileInfoData info;
                if (handle.IsInvalid || !GetFileInformationByHandle(handle, out info)
                    || (info.IndexHigh == 0 && info.IndexLow == 0)) return null;
                return info.Volume + ":" + info.IndexHigh + ":" + info.IndexLow;
            }
        }

        private static string DosPath(string unixDirectory)
        {
            var map = (DosFileName)Marshal.GetDelegateForFunctionPointer(WineExport("wine_get_dos_file_name"), typeof(DosFileName));
            IntPtr memory = map(unixDirectory);
            if (memory == IntPtr.Zero) throw new IOException("Wine cannot map the Linux filesystem.");
            try { return Marshal.PtrToStringUni(memory); }
            finally { HeapFree(GetProcessHeap(), 0, memory); }
        }

        private static string UnixPath(string dosDirectory)
        {
            var map = (UnixFileName)Marshal.GetDelegateForFunctionPointer(WineExport("wine_get_unix_file_name"), typeof(UnixFileName));
            IntPtr memory = map(dosDirectory);
            if (memory == IntPtr.Zero) throw new IOException("Wine cannot identify its prefix directory.");
            try
            {
                var bytes = new List<byte>();
                for (int i = 0; i < 65536; i++)
                {
                    byte value = Marshal.ReadByte(memory, i);
                    if (value == 0) return Encoding.UTF8.GetString(bytes.ToArray());
                    bytes.Add(value);
                }
                throw new IOException("Wine returned an invalid prefix path.");
            }
            finally { HeapFree(GetProcessHeap(), 0, memory); }
        }

        private static IntPtr WineExport(string name)
        {
            IntPtr address = GetProcAddress(GetModuleHandle("kernel32.dll"), name);
            if (address == IntPtr.Zero) throw new IOException("This Wine build does not expose " + name + ".");
            return address;
        }
    }
}
