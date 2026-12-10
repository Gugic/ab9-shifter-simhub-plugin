using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AB9ActiveShifter.Core
{
    /// <summary>Linux CDC identity and COM selection policy. Input is metadata only; no port I/O.</summary>
    public static class Ab9PortDiscovery
    {
        public static bool IsComPort(string port)
        {
            int number;
            return port != null && Regex.IsMatch(port, @"\ACOM[1-9][0-9]{0,4}\z", RegexOptions.IgnoreCase)
                && int.TryParse(port.Substring(3), out number) && number <= 65535;
        }

        /// <summary>
        /// Wine's current dosdevices aliases are independent of Windows' reported serial
        /// inventory. Names alone never authorize a device: their targets must still match
        /// the freshly verified AB9 CDC identity before a port is opened.
        /// </summary>
        public static string[] ComAliases(IEnumerable<string> names)
        {
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in names)
                if (IsComPort(name)) unique.Add(name.ToUpperInvariant());
            var ports = new List<string>(unique);
            ports.Sort((left, right) => int.Parse(left.Substring(3)).CompareTo(int.Parse(right.Substring(3))));
            return ports.ToArray();
        }

        public static bool TryLinuxCdc(string name, string uevent, out string devicePath)
        {
            devicePath = null;
            if (name == null || !Regex.IsMatch(name, @"\AttyACM[0-9]+\z")
                || uevent == null || uevent.Length > 8192) return false;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string raw in uevent.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0) continue;
                int equal = line.IndexOf('=');
                if (equal < 1) return false;
                string key = line.Substring(0, equal);
                if (fields.ContainsKey(key)) return false;
                fields.Add(key, line.Substring(equal + 1));
            }
            string value;
            if (!fields.TryGetValue("DEVTYPE", out value) || value != "usb_interface"
                || !fields.TryGetValue("DRIVER", out value) || value != "cdc_acm"
                || !fields.TryGetValue("INTERFACE", out value) || value != "2/2/0"
                || !fields.TryGetValue("PRODUCT", out value)) return false;
            string[] product = value.Split('/');
            int vendor, model, revision;
            if (product.Length != 3
                || !int.TryParse(product[0], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out vendor)
                || !int.TryParse(product[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out model)
                || !int.TryParse(product[2], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out revision)
                || vendor != Ab9NativeProtocol.VendorId || model != Ab9NativeProtocol.ProductId
                || revision < 0 || revision > 65535) return false;
            if (!fields.TryGetValue("MODALIAS", out value)
                || !Regex.IsMatch(value, @"\Ausb:v346Ep1000d[0-9a-f]{4}dc[0-9a-f]{2}dsc[0-9a-f]{2}dp[0-9a-f]{2}ic02isc02ip00in00\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
            devicePath = "/dev/" + name;
            return true;
        }

        public static string SelectMappedPort(IEnumerable<string> verifiedDevices,
            IEnumerable<KeyValuePair<string, string>> portTargets)
        {
            var devices = new HashSet<string>(verifiedDevices, StringComparer.Ordinal);
            if (devices.Count > 1)
                throw new InvalidOperationException("Multiple AB9 bases are connected; connect one for native setup.");
            if (devices.Count == 0) return null;
            string selected = null;
            foreach (var mapping in portTargets)
            {
                if (!IsComPort(mapping.Key) || !devices.Contains(mapping.Value)) continue;
                // Several COM aliases of one physical file are not several physical bases.
                if (selected == null || int.Parse(mapping.Key.Substring(3)) < int.Parse(selected.Substring(3)))
                    selected = mapping.Key;
            }
            return selected;
        }
    }
}
