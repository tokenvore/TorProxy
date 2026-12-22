using System;
using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace TorUploadTray
{
    internal sealed class BridgeCandidate
    {
        public string Type;
        public string Line;

        public BridgeCandidate(string line)
        {
            Line = line.Trim();
            string[] parts = Line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            Type = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";
        }
    }

    internal static class BridgePool
    {
        public static string Key(string line)
        {
            if (line == null) return "";
            string[] parts = line.Trim().Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3) return (parts[0] + ":" + parts[2]).ToLowerInvariant();
            return line.Trim().ToLowerInvariant();
        }

        public static List<BridgeCandidate> FromLines(IEnumerable<string> lines)
        {
            List<BridgeCandidate> list = new List<BridgeCandidate>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in lines)
            {
                if (raw == null) continue;
                string line = raw.Trim();
                if (line.StartsWith("Bridge ", StringComparison.OrdinalIgnoreCase))
                    line = line.Substring(7).Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                string[] parts = line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3) continue;
                string type = parts[0].ToLowerInvariant();
                if (type != "webtunnel" && type != "obfs4") continue;
                string key = Key(line);
                if (seen.Add(key)) list.Add(new BridgeCandidate(line));
            }
            return list;
        }

        public static List<BridgeCandidate> Merge(IEnumerable<BridgeCandidate> fresh,
                                                   IEnumerable<BridgeCandidate> old,
                                                   int limit)
        {
            List<BridgeCandidate> list = new List<BridgeCandidate>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Add(list, seen, fresh, limit);
            Add(list, seen, old, limit);
            return list;
        }

        private static void Add(List<BridgeCandidate> list, HashSet<string> seen,
                                IEnumerable<BridgeCandidate> items, int limit)
        {
            if (items == null) return;
            foreach (BridgeCandidate item in items)
            {
                if (item == null || string.IsNullOrEmpty(item.Line)) continue;
                if (list.Count >= limit) return;
                if (seen.Add(Key(item.Line))) list.Add(item);
            }
        }

        public static List<BridgeCandidate> ParseMoatSettings(string json)
        {
            List<BridgeCandidate> result = new List<BridgeCandidate>();
            if (string.IsNullOrEmpty(json)) return result;
            try
            {
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                Dictionary<string, object> root = serializer.DeserializeObject(json) as Dictionary<string, object>;
                if (root == null) return result;
                object settingsValue;
                if (!root.TryGetValue("settings", out settingsValue)) return result;
                object[] settings = settingsValue as object[];
                if (settings == null) return result;
                foreach (object setting in settings)
                {
                    Dictionary<string, object> settingDict = setting as Dictionary<string, object>;
                    if (settingDict == null) continue;
                    object bridgesValue;
                    if (!settingDict.TryGetValue("bridges", out bridgesValue)) continue;
                    Dictionary<string, object> bridges = bridgesValue as Dictionary<string, object>;
                    if (bridges == null) continue;
                    object stringsValue;
                    if (!bridges.TryGetValue("bridge_strings", out stringsValue)) continue;
                    object[] strings = stringsValue as object[];
                    if (strings == null) continue;
                    foreach (object item in strings)
                    {
                        string value = item as string;
                        if (value == null) continue;
                        foreach (BridgeCandidate c in FromLines(new string[] { value }))
                            result.Add(c);
                    }
                }
            }
            catch { }
            return Merge(result, result, 32);
        }
    }
}
