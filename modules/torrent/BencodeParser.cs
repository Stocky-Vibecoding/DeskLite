using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DeskLite.Modules.Torrent
{
    internal sealed class TorrentFileEntry
    {
        public int Index; // 1-based for aria2c --select-file
        public string Path;
        public long Size;
    }

    internal sealed class TorrentMetaInfo
    {
        public string Name;
        public string InfoHashHex;
        public bool IsPrivate;
        public long TotalSize;
        public List<TorrentFileEntry> Files = new List<TorrentFileEntry>();
    }

    internal static class BencodeInspector
    {
        private sealed class BNode
        {
            public char Kind; // 'i', 's', 'l', 'd'
            public long IntVal;
            public byte[] BytesVal;
            public List<BNode> ListVal;
            public Dictionary<string, BNode> DictVal;
            public int RawStart;
            public int RawEnd;

            public string AsUtf8()
            {
                if (BytesVal == null) return "";
                try { return Encoding.UTF8.GetString(BytesVal); }
                catch { return Encoding.Default.GetString(BytesVal); }
            }
        }

        public static TorrentMetaInfo InspectTorrentFile(string filePath)
        {
            byte[] data = File.ReadAllBytes(filePath);
            return InspectBytes(data, Path.GetFileNameWithoutExtension(filePath));
        }

        public static TorrentMetaInfo InspectBytes(byte[] data, string fallbackName)
        {
            if (data == null || data.Length == 0) return null;
            int pos = 0;
            BNode root = ParseNode(data, ref pos);
            if (root == null || root.Kind != 'd' || root.DictVal == null) return null;

            BNode infoNode;
            if (!root.DictVal.TryGetValue("info", out infoNode) || infoNode == null || infoNode.Kind != 'd')
                return null;

            var meta = new TorrentMetaInfo();
            meta.InfoHashHex = ComputeSha1Hex(data, infoNode.RawStart, infoNode.RawEnd - infoNode.RawStart);

            BNode privNode;
            if (infoNode.DictVal.TryGetValue("private", out privNode) && privNode != null && privNode.Kind == 'i')
                meta.IsPrivate = (privNode.IntVal == 1);

            string name = GetDictString(infoNode.DictVal, "name.utf-8");
            if (string.IsNullOrEmpty(name)) name = GetDictString(infoNode.DictVal, "name");
            if (string.IsNullOrEmpty(name)) name = fallbackName ?? "Torrent";
            meta.Name = SanitizePathPart(name);

            BNode filesNode;
            if (infoNode.DictVal.TryGetValue("files", out filesNode) && filesNode != null && filesNode.Kind == 'l' && filesNode.ListVal != null)
            {
                int idx = 1;
                long total = 0;
                foreach (var fItem in filesNode.ListVal)
                {
                    if (fItem == null || fItem.Kind != 'd' || fItem.DictVal == null) continue;
                    long len = 0;
                    BNode lenNode;
                    if (fItem.DictVal.TryGetValue("length", out lenNode) && lenNode != null && lenNode.Kind == 'i')
                        len = lenNode.IntVal;

                    BNode pathNode = null;
                    if (!fItem.DictVal.TryGetValue("path.utf-8", out pathNode))
                        fItem.DictVal.TryGetValue("path", out pathNode);

                    var parts = new List<string>();
                    if (pathNode != null && pathNode.Kind == 'l' && pathNode.ListVal != null)
                    {
                        foreach (var seg in pathNode.ListVal)
                        {
                            string s = seg != null ? SanitizePathPart(seg.AsUtf8()) : "";
                            if (!string.IsNullOrEmpty(s)) parts.Add(s);
                        }
                    }
                    string relPath = parts.Count > 0 ? string.Join("/", parts.ToArray()) : ("file_" + idx);
                    meta.Files.Add(new TorrentFileEntry { Index = idx, Path = relPath, Size = len });
                    total += len;
                    idx++;
                }
                meta.TotalSize = total;
            }
            else
            {
                long len = 0;
                BNode lenNode;
                if (infoNode.DictVal.TryGetValue("length", out lenNode) && lenNode != null && lenNode.Kind == 'i')
                    len = lenNode.IntVal;
                meta.TotalSize = len;
                meta.Files.Add(new TorrentFileEntry { Index = 1, Path = meta.Name, Size = len });
            }

            return meta;
        }

        private static BNode ParseNode(byte[] data, ref int pos)
        {
            if (pos >= data.Length) return null;
            int start = pos;
            byte b = data[pos];

            if (b == (byte)'i')
            {
                pos++;
                int end = Array.IndexOf(data, (byte)'e', pos);
                if (end < 0) return null;
                string numStr = Encoding.ASCII.GetString(data, pos, end - pos);
                long val;
                if (!long.TryParse(numStr, out val)) return null;
                pos = end + 1;
                return new BNode { Kind = 'i', IntVal = val, RawStart = start, RawEnd = pos };
            }

            if (b == (byte)'l')
            {
                pos++;
                var list = new List<BNode>();
                while (pos < data.Length && data[pos] != (byte)'e')
                {
                    BNode child = ParseNode(data, ref pos);
                    if (child == null) return null;
                    list.Add(child);
                }
                if (pos >= data.Length) return null;
                pos++;
                return new BNode { Kind = 'l', ListVal = list, RawStart = start, RawEnd = pos };
            }

            if (b == (byte)'d')
            {
                pos++;
                var dict = new Dictionary<string, BNode>(StringComparer.Ordinal);
                while (pos < data.Length && data[pos] != (byte)'e')
                {
                    BNode keyNode = ParseNode(data, ref pos);
                    if (keyNode == null || keyNode.Kind != 's') return null;
                    BNode valNode = ParseNode(data, ref pos);
                    if (valNode == null) return null;
                    dict[keyNode.AsUtf8()] = valNode;
                }
                if (pos >= data.Length) return null;
                pos++;
                return new BNode { Kind = 'd', DictVal = dict, RawStart = start, RawEnd = pos };
            }

            if (b >= (byte)'0' && b <= (byte)'9')
            {
                int colon = Array.IndexOf(data, (byte)':', pos);
                if (colon < 0) return null;
                string lenStr = Encoding.ASCII.GetString(data, pos, colon - pos);
                int len;
                if (!int.TryParse(lenStr, out len) || len < 0 || colon + 1 + len > data.Length) return null;
                byte[] buf = new byte[len];
                Buffer.BlockCopy(data, colon + 1, buf, 0, len);
                pos = colon + 1 + len;
                return new BNode { Kind = 's', BytesVal = buf, RawStart = start, RawEnd = pos };
            }

            return null;
        }

        private static string GetDictString(Dictionary<string, BNode> dict, string key)
        {
            BNode n;
            if (dict != null && dict.TryGetValue(key, out n) && n != null && n.Kind == 's')
                return n.AsUtf8();
            return "";
        }

        private static string SanitizePathPart(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace('\0', '_').Replace('/', '_').Replace('\\', '_').Trim();
            foreach (char c in Path.GetInvalidFileNameChars())
                s = s.Replace(c, '_');
            s = s.Trim().TrimEnd('.');
            if (s == "." || s == ".." || string.IsNullOrEmpty(s)) return "";
            return s;
        }

        private static string ComputeSha1Hex(byte[] buf, int offset, int count)
        {
            using (var sha = SHA1.Create())
            {
                byte[] hash = sha.ComputeHash(buf, offset, count);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                    sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
