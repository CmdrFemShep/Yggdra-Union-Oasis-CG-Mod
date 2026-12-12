// Offline archive codec. C# 5 / .NET Framework; no third-party packages.
// Source files are opened read-only. Rebuild writes a new, separate file.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace OasisPatcher
{
    public sealed class ArchiveEntry
    {
        public string Path;
        public int Size;
        public bool Compressed;
        public long PayloadOffset;
        public long AbsoluteOffset;
        public int RecordOffset;
    }

    public sealed class ArchiveBuildResult
    {
        public string SourcePath;
        public string DestinationPath;
        public string SourceSha256;
        public string OutputSha256;
        public string PreservedPayloadSha256;
        public long SourceSize;
        public long OutputSize;
        public long PreservedPayloadBytes;
        public int OriginalFileCount;
        public int OutputFileCount;
        public bool Validated;
    }

    public static class ArchiveCodec
    {
        internal static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        internal static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidDataException(message);
        }

        internal static uint U32(byte[] bytes, int offset)
        {
            Require(offset >= 0 && offset <= bytes.Length - 4, "Truncated 32-bit value.");
            return (uint)(bytes[offset] | (bytes[offset + 1] << 8) |
                (bytes[offset + 2] << 16) | (bytes[offset + 3] << 24));
        }

        internal static void Put32(byte[] bytes, int offset, uint value)
        {
            Require(offset >= 0 && offset <= bytes.Length - 4, "Invalid 32-bit output position.");
            bytes[offset] = (byte)value;
            bytes[offset + 1] = (byte)(value >> 8);
            bytes[offset + 2] = (byte)(value >> 16);
            bytes[offset + 3] = (byte)(value >> 24);
        }

        internal static int IntSize(uint value, string description)
        {
            Require(value <= Int32.MaxValue, description + " exceeds the supported memory size.");
            return (int)value;
        }

        internal static byte[] ReadExactly(Stream stream, int length)
        {
            byte[] result = new byte[length];
            int position = 0;
            while (position < length)
            {
                int amount = stream.Read(result, position, length - position);
                if (amount == 0) throw new EndOfStreamException("Archive was truncated.");
                position += amount;
            }
            return result;
        }

        internal static byte[] Slice(byte[] source, int offset, int length)
        {
            Require(offset >= 0 && length >= 0 && (long)offset + length <= source.Length,
                "Invalid data slice.");
            byte[] result = new byte[length];
            Buffer.BlockCopy(source, offset, result, 0, length);
            return result;
        }

        internal static bool Equal(byte[] first, byte[] second)
        {
            if (first.Length != second.Length) return false;
            for (int index = 0; index < first.Length; index++)
                if (first[index] != second[index]) return false;
            return true;
        }

        public static string Hex(byte[] bytes)
        {
            StringBuilder result = new StringBuilder(bytes.Length * 2);
            foreach (byte value in bytes) result.Append(value.ToString("x2"));
            return result.ToString();
        }

        public static string Sha256(byte[] bytes)
        {
            using (SHA256 hash = SHA256.Create()) return Hex(hash.ComputeHash(bytes));
        }

        public static byte[] AssetKey(string basename)
        {
            char[] name = basename.ToCharArray();
            for (int index = 0; index < name.Length; index++)
            {
                char c = name[index];
                if (c >= 'A' && c <= 'Z') name[index] = (char)('A' + (c - 'A' + 13) % 26);
                else if (c >= 'a' && c <= 'z') name[index] = (char)('a' + (c - 'a' + 13) % 26);
            }
            using (MD5 md5 = MD5.Create()) return md5.ComputeHash(Utf8.GetBytes(new string(name)));
        }

        public static byte[] XorData(byte[] bytes, byte[] key)
        {
            if (key == null || key.Length != 16) throw new ArgumentException("A 16-byte key is required.");
            byte[] result = new byte[bytes.Length];
            for (int index = 0; index < bytes.Length; index++) result[index] = (byte)(bytes[index] ^ key[index & 15]);
            return result;
        }

        public static uint Adler32(byte[] bytes)
        {
            uint a = 1, b = 0;
            int position = 0;
            while (position < bytes.Length)
            {
                int end = Math.Min(position + 5552, bytes.Length);
                while (position < end) { a += bytes[position++]; b += a; }
                a %= 65521; b %= 65521;
            }
            return (b << 16) | a;
        }

        // DeflateStream in .NET Framework consumes raw DEFLATE. This layer
        // supplies and verifies the RFC 1950 header and Adler-32 trailer.
        public static byte[] ZlibCompress(byte[] bytes)
        {
            using (MemoryStream result = new MemoryStream())
            {
                result.WriteByte(0x78); result.WriteByte(0xDA);
                if (bytes.Length == 0)
                {
                    result.WriteByte(3); result.WriteByte(0);
                }
                else
                {
                    using (DeflateStream deflater = new DeflateStream(result, CompressionMode.Compress, true))
                        deflater.Write(bytes, 0, bytes.Length);
                }
                uint adler = Adler32(bytes);
                result.WriteByte((byte)(adler >> 24)); result.WriteByte((byte)(adler >> 16));
                result.WriteByte((byte)(adler >> 8)); result.WriteByte((byte)adler);
                return result.ToArray();
            }
        }

        private static byte[] InflateZlib(byte[] packed, int offset, int length, int expected)
        {
            Require(length >= 6 && offset >= 0 && (long)offset + length <= packed.Length,
                "Compressed entry is too short.");
            int cmf = packed[offset], flg = packed[offset + 1];
            Require((cmf & 15) == 8 && (cmf >> 4) <= 7 && ((cmf << 8) + flg) % 31 == 0 && (flg & 32) == 0,
                "Unsupported or invalid zlib header.");
            int trailer = offset + length - 4;
            uint storedAdler = ((uint)packed[trailer] << 24) | ((uint)packed[trailer + 1] << 16) |
                ((uint)packed[trailer + 2] << 8) | packed[trailer + 3];
            byte[] result;
            using (MemoryStream input = new MemoryStream(packed, offset + 2, length - 6, false))
            using (DeflateStream inflater = new DeflateStream(input, CompressionMode.Decompress))
            using (MemoryStream output = new MemoryStream(Math.Min(expected, 1048576)))
            {
                byte[] buffer = new byte[65536];
                int amount;
                while ((amount = inflater.Read(buffer, 0, buffer.Length)) != 0)
                {
                    Require(output.Length + amount <= expected, "Decoded entry exceeds its recorded length.");
                    output.Write(buffer, 0, amount);
                }
                Require(output.Length == expected, "Decoded entry length does not match its header.");
                result = output.ToArray();
            }
            Require(Adler32(result) == storedAdler, "zlib Adler-32 validation failed.");
            return result;
        }

        public static byte[] DecodeCompressed(byte[] packed, bool allowIndexPadding)
        {
            Require(packed.Length >= 10, "Compressed entry is too short.");
            int expected = IntSize(U32(packed, 0), "Decoded entry");
            int attempts = allowIndexPadding ? 4 : 1;
            Exception last = null;
            for (int padding = 0; padding < attempts; padding++)
            {
                try { return InflateZlib(packed, 4, packed.Length - 4 - padding, expected); }
                catch (InvalidDataException error) { last = error; }
                catch (IOException error) { last = error; }
            }
            throw new InvalidDataException("Compressed entry failed length or Adler-32 validation.", last);
        }

        internal static byte[] EncodeCompressed(byte[] decoded)
        {
            byte[] zlib = ZlibCompress(decoded);
            byte[] result = new byte[checked(zlib.Length + 4)];
            Put32(result, 0, (uint)decoded.Length);
            Buffer.BlockCopy(zlib, 0, result, 4, zlib.Length);
            return result;
        }

        internal static string Name(byte[] bytes, int offset, int limit)
        {
            Require(offset >= 0 && limit >= offset && limit <= bytes.Length, "Invalid name bounds.");
            int end = offset;
            while (end < limit && bytes[end] != 0) end++;
            Require(end < limit, "Unterminated asset name.");
            return Utf8.GetString(bytes, offset, end - offset);
        }
    }

    public sealed class YggdraArchive
    {
        public string SourcePath { get; private set; }
        public long FileSize { get; private set; }
        public int IndexSize { get; private set; }
        public long PayloadSize { get; private set; }
        public long PayloadStart { get; private set; }
        public byte[] Index { get; private set; }
        public List<ArchiveEntry> Entries { get; private set; }
        private readonly Dictionary<string, ArchiveEntry> byPath = new Dictionary<string, ArchiveEntry>(StringComparer.Ordinal);
        internal string RootName;

        public YggdraArchive(string source)
        {
            SourcePath = System.IO.Path.GetFullPath(source);
            using (FileStream stream = new FileStream(SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                FileSize = stream.Length;
                byte[] header = ArchiveCodec.ReadExactly(stream, 8);
                IndexSize = ArchiveCodec.IntSize(ArchiveCodec.U32(header, 0), "Archive index");
                PayloadSize = ArchiveCodec.U32(header, 4);
                PayloadStart = 8L + IndexSize;
                ArchiveCodec.Require(PayloadStart + PayloadSize == FileSize, "Archive header sizes do not match its length.");
                byte[] encoded = ArchiveCodec.ReadExactly(stream, IndexSize);
                Index = ArchiveCodec.DecodeCompressed(ArchiveCodec.XorData(encoded, ArchiveCodec.AssetKey("InfoData")), true);
            }
            Entries = new List<ArchiveEntry>();
            ReadIndex();
        }

        private void ReadIndex()
        {
            ArchiveCodec.Require(Index.Length >= 20, "Decoded index is too short.");
            int tableSize = ArchiveCodec.IntSize(ArchiveCodec.U32(Index, 0), "Index table");
            int namesSize = ArchiveCodec.IntSize(ArchiveCodec.U32(Index, 4), "Name block");
            ArchiveCodec.Require(tableSize % 12 == 0 && 8L + tableSize + namesSize == Index.Length,
                "Invalid index table or name block length.");
            HashSet<int> visited = new HashSet<int>();
            Visit(0, "", tableSize, visited, 0);
            ArchiveCodec.Require(visited.Count == tableSize / 12, "Some directory records are unreachable.");
        }

        private void Visit(int position, string parent, int tableSize, HashSet<int> visited, int depth)
        {
            ArchiveCodec.Require(depth < 128, "Archive directory nesting exceeds the supported limit.");
            ArchiveCodec.Require(position >= 0 && position % 12 == 0 && position <= tableSize - 12,
                "Directory points outside its record table.");
            ArchiveCodec.Require(visited.Add(position), "Repeated or circular directory reference.");
            int nameOffset = ArchiveCodec.IntSize(ArchiveCodec.U32(Index, 8 + position), "Name offset");
            uint flags = ArchiveCodec.U32(Index, 12 + position);
            uint offset = ArchiveCodec.U32(Index, 16 + position);
            ArchiveCodec.Require(nameOffset < Index.Length - 8 - tableSize, "Name is outside its block.");
            string name = ArchiveCodec.Name(Index, 8 + tableSize + nameOffset, Index.Length);
            ArchiveCodec.Require(name.Length > 0 && name != "." && name != ".." && name.IndexOfAny(new char[] { '/', '\\', ':' }) < 0,
                "Invalid directory entry name.");
            string path = parent.Length == 0 ? name : parent + "/" + name;
            if (parent.Length == 0) RootName = name;
            if ((flags & 0x80000000U) != 0)
            {
                uint count = flags & 0x7FFFFFFFU;
                ArchiveCodec.Require((long)offset + (long)count * 12 <= tableSize, "Directory child list exceeds the table.");
                for (uint index = 0; index < count; index++) Visit((int)(offset + index * 12), path, tableSize, visited, depth + 1);
            }
            else
            {
                int size = (int)(flags & 0x3FFFFFFFU);
                ArchiveCodec.Require((long)offset + size <= PayloadSize, "File exceeds archive payload: " + path);
                ArchiveEntry entry = new ArchiveEntry { Path = path, Size = size, Compressed = (flags & 0x40000000U) != 0,
                    PayloadOffset = offset, AbsoluteOffset = PayloadStart + offset, RecordOffset = 8 + position };
                ArchiveCodec.Require(!byPath.ContainsKey(path), "Duplicate archive path: " + path);
                byPath.Add(path, entry); Entries.Add(entry);
            }
        }

        public ArchiveEntry Find(string path)
        {
            string normalized = path.Replace('\\', '/').Trim('/');
            ArchiveEntry entry;
            if (!byPath.TryGetValue(normalized, out entry) && !byPath.TryGetValue(RootName + "/" + normalized, out entry))
                throw new FileNotFoundException("Archive entry not found: " + path);
            return entry;
        }

        public byte[] Read(string path) { return Read(Find(path)); }

        public byte[] Read(ArchiveEntry entry)
        {
            ArchiveEntry actual;
            ArchiveCodec.Require(entry != null && byPath.TryGetValue(entry.Path, out actual) && Object.ReferenceEquals(actual, entry),
                "Entry does not belong to this archive.");
            byte[] encoded;
            using (FileStream stream = new FileStream(SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                ArchiveCodec.Require(stream.Length == FileSize, "Source archive length changed.");
                stream.Position = entry.AbsoluteOffset;
                encoded = ArchiveCodec.ReadExactly(stream, entry.Size);
            }
            string basename = entry.Path.Substring(entry.Path.LastIndexOf('/') + 1);
            byte[] decoded = ArchiveCodec.XorData(encoded, ArchiveCodec.AssetKey(basename));
            return entry.Compressed ? ArchiveCodec.DecodeCompressed(decoded, false) : decoded;
        }
    }

    internal sealed class ArchiveNode
    {
        internal string Name;
        internal bool Directory;
        internal uint SizeFlags;
        internal uint PayloadOffset;
        internal List<ArchiveNode> Children = new List<ArchiveNode>();
    }

    internal sealed class IndexRecord
    {
        internal uint NameOffset;
        internal uint Flags;
        internal uint Offset;
    }

    public static class ArchiveRebuilder
    {
        private static ArchiveNode SourceTree(YggdraArchive archive, int position)
        {
            byte[] index = archive.Index;
            int tableSize = (int)ArchiveCodec.U32(index, 0);
            uint nameOffset = ArchiveCodec.U32(index, 8 + position);
            uint flags = ArchiveCodec.U32(index, 12 + position);
            uint offset = ArchiveCodec.U32(index, 16 + position);
            ArchiveNode node = new ArchiveNode { Name = ArchiveCodec.Name(index, 8 + tableSize + (int)nameOffset, index.Length),
                Directory = (flags & 0x80000000U) != 0, SizeFlags = flags, PayloadOffset = offset };
            if (node.Directory)
                for (uint child = 0; child < (flags & 0x7FFFFFFFU); child++)
                    node.Children.Add(SourceTree(archive, (int)(offset + child * 12)));
            return node;
        }

        private static void Collect(ArchiveNode node, string parent, Dictionary<string, ArchiveNode> files)
        {
            string path = parent.Length == 0 ? node.Name : parent + "/" + node.Name;
            if (node.Directory) foreach (ArchiveNode child in node.Children) Collect(child, path, files);
            else files.Add(path, node);
        }

        private static string NormalPath(string path, string root)
        {
            if (path == null) throw new ArgumentNullException("path");
            string[] parts = path.Replace('\\', '/').Split('/');
            foreach (string part in parts)
                ArchiveCodec.Require(part.Length != 0 && part != "." && part != ".." && part.IndexOf(':') < 0 && part.IndexOf('\0') < 0,
                    "Invalid replacement path: " + path);
            string normalized = parts[0] == root ? String.Join("/", parts) : root + "/" + String.Join("/", parts);
            ArchiveCodec.Require(normalized != root, "An asset path must refer to a file below the root.");
            return normalized;
        }

        private static SortedDictionary<string, byte[]> Normalize(Dictionary<string, byte[]> mapping, string root)
        {
            SortedDictionary<string, byte[]> result = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
            if (mapping != null) foreach (KeyValuePair<string, byte[]> item in mapping)
            {
                string path = NormalPath(item.Key, root);
                ArchiveCodec.Require(item.Value != null, "Replacement bytes are missing: " + path);
                ArchiveCodec.Require(!result.ContainsKey(path), "Duplicate normalized path: " + path);
                result.Add(path, item.Value);
            }
            return result;
        }

        private static ArchiveNode AddNode(ArchiveNode root, string path)
        {
            string[] parts = path.Split('/');
            ArchiveNode parent = root;
            for (int index = 1; index < parts.Length; index++)
            {
                ArchiveNode found = null;
                foreach (ArchiveNode child in parent.Children) if (child.Name == parts[index]) { found = child; break; }
                if (index == parts.Length - 1)
                {
                    ArchiveCodec.Require(found == null, "Added path already exists: " + path);
                    found = new ArchiveNode { Name = parts[index], Directory = false };
                    parent.Children.Add(found); return found;
                }
                if (found == null)
                {
                    found = new ArchiveNode { Name = parts[index], Directory = true };
                    parent.Children.Add(found);
                }
                ArchiveCodec.Require(found.Directory, "A parent path is already a file: " + path);
                parent = found;
            }
            throw new InvalidDataException("Invalid added path: " + path);
        }

        private static void WriteNode(ArchiveNode node, int position, List<IndexRecord> records,
            MemoryStream names, Dictionary<string, uint> nameOffsets)
        {
            uint nameOffset;
            if (!nameOffsets.TryGetValue(node.Name, out nameOffset))
            {
                nameOffset = checked((uint)names.Length); nameOffsets.Add(node.Name, nameOffset);
                byte[] encodedName = ArchiveCodec.Utf8.GetBytes(node.Name);
                names.Write(encodedName, 0, encodedName.Length); names.WriteByte(0);
            }
            if (node.Directory)
            {
                int firstChild = records.Count;
                records[position] = new IndexRecord { NameOffset = nameOffset, Flags = 0x80000000U | (uint)node.Children.Count,
                    Offset = checked((uint)firstChild * 12U) };
                for (int index = 0; index < node.Children.Count; index++) records.Add(null);
                for (int index = 0; index < node.Children.Count; index++) WriteNode(node.Children[index], firstChild + index, records, names, nameOffsets);
            }
            else records[position] = new IndexRecord { NameOffset = nameOffset, Flags = node.SizeFlags, Offset = node.PayloadOffset };
        }

        private static byte[] EncodeIndex(ArchiveNode root)
        {
            List<IndexRecord> records = new List<IndexRecord>(); records.Add(null);
            using (MemoryStream names = new MemoryStream())
            {
                WriteNode(root, 0, records, names, new Dictionary<string, uint>(StringComparer.Ordinal));
                byte[] nameBytes = names.ToArray();
                byte[] plain = new byte[checked(8 + records.Count * 12 + nameBytes.Length)];
                ArchiveCodec.Put32(plain, 0, (uint)(records.Count * 12)); ArchiveCodec.Put32(plain, 4, (uint)nameBytes.Length);
                for (int index = 0; index < records.Count; index++)
                {
                    IndexRecord record = records[index];
                    ArchiveCodec.Put32(plain, 8 + index * 12, record.NameOffset);
                    ArchiveCodec.Put32(plain, 12 + index * 12, record.Flags);
                    ArchiveCodec.Put32(plain, 16 + index * 12, record.Offset);
                }
                Buffer.BlockCopy(nameBytes, 0, plain, 8 + records.Count * 12, nameBytes.Length);
                byte[] encoded = ArchiveCodec.XorData(ArchiveCodec.EncodeCompressed(plain), ArchiveCodec.AssetKey("InfoData"));
                byte[] padded = new byte[checked((encoded.Length + 3) & ~3)];
                Buffer.BlockCopy(encoded, 0, padded, 0, encoded.Length); return padded;
            }
        }

        private static string GuardDestination(string source, string destination)
        {
            string target = Path.GetFullPath(destination);
            string protectedDirectory = Path.GetDirectoryName(source);
            if (String.Equals(Path.GetFileName(protectedDirectory), "assets", StringComparison.OrdinalIgnoreCase))
                protectedDirectory = Path.GetDirectoryName(protectedDirectory);
            string prefix = protectedDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            ArchiveCodec.Require(!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !String.Equals(target, protectedDirectory, StringComparison.OrdinalIgnoreCase),
                "Rebuilt output must be outside the source/game installation directory.");
            ArchiveCodec.Require(!String.Equals(target, source, StringComparison.OrdinalIgnoreCase), "The source cannot be the output.");
            if (File.Exists(target) || Directory.Exists(target)) throw new IOException("Output already exists: " + target);
            return target;
        }

        private static void Feed(HashAlgorithm hash, byte[] data, int count)
        {
            hash.TransformBlock(data, 0, count, data, 0);
        }

        public static ArchiveBuildResult Rebuild(string source, string destination,
            Dictionary<string, byte[]> replacements, Dictionary<string, byte[]> additions)
        {
            return Rebuild(source, destination, replacements, additions, new HashSet<string>(StringComparer.Ordinal));
        }

        public static ArchiveBuildResult Rebuild(string source, string destination,
            Dictionary<string, byte[]> replacements, Dictionary<string, byte[]> additions, HashSet<string> compressedAdditions)
        {
            YggdraArchive archive = new YggdraArchive(source);
            destination = GuardDestination(archive.SourcePath, destination);
            DateTime sourceTime = File.GetLastWriteTimeUtc(archive.SourcePath);
            ArchiveNode root = SourceTree(archive, 0);
            Dictionary<string, ArchiveNode> nodes = new Dictionary<string, ArchiveNode>(StringComparer.Ordinal);
            Collect(root, "", nodes);
            SortedDictionary<string, byte[]> replace = Normalize(replacements, root.Name);
            SortedDictionary<string, byte[]> add = Normalize(additions, root.Name);
            ArchiveCodec.Require(replace.Count + add.Count > 0, "No archive changes were supplied.");
            HashSet<string> compressed = new HashSet<string>(StringComparer.Ordinal);
            if (compressedAdditions != null) foreach (string path in compressedAdditions)
            {
                string normalized = NormalPath(path, root.Name);
                ArchiveCodec.Require(add.ContainsKey(normalized), "Compressed addition is not in additions: " + normalized);
                compressed.Add(normalized);
            }
            foreach (string path in replace.Keys)
            {
                ArchiveCodec.Require(nodes.ContainsKey(path), "Replacement path does not exist: " + path);
                ArchiveCodec.Require(!add.ContainsKey(path), "Path is both added and replaced: " + path);
            }
            foreach (string path in add.Keys)
            {
                ArchiveCodec.Require(!nodes.ContainsKey(path), "Added file already exists: " + path);
                nodes.Add(path, AddNode(root, path));
            }

            List<byte[]> appended = new List<byte[]>();
            SortedDictionary<string, byte[]> changes = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, byte[]> item in replace) changes.Add(item.Key, item.Value);
            foreach (KeyValuePair<string, byte[]> item in add) changes.Add(item.Key, item.Value);
            long payloadSize = (archive.PayloadSize + 3L) & ~3L;
            foreach (KeyValuePair<string, byte[]> item in changes)
            {
                ArchiveNode node = nodes[item.Key];
                bool isCompressed = replace.ContainsKey(item.Key) ? (node.SizeFlags & 0x40000000U) != 0 : compressed.Contains(item.Key);
                byte[] packed = isCompressed ? ArchiveCodec.EncodeCompressed(item.Value) : item.Value;
                ArchiveCodec.Require(packed.Length <= 0x3FFFFFFF, "Entry exceeds the archive's size limit.");
                byte[] encoded = ArchiveCodec.XorData(packed, ArchiveCodec.AssetKey(node.Name));
                ArchiveCodec.Require(payloadSize <= UInt32.MaxValue, "Payload offset exceeds the format limit.");
                node.SizeFlags = (uint)encoded.Length | (isCompressed ? 0x40000000U : 0U);
                node.PayloadOffset = (uint)payloadSize;
                byte[] padded = new byte[checked((encoded.Length + 3) & ~3)];
                Buffer.BlockCopy(encoded, 0, padded, 0, encoded.Length); appended.Add(padded); payloadSize += padded.Length;
            }
            ArchiveCodec.Require(payloadSize <= UInt32.MaxValue, "Payload exceeds the archive's size limit.");
            byte[] indexBytes = EncodeIndex(root), header = new byte[8];
            ArchiveCodec.Put32(header, 0, (uint)indexBytes.Length); ArchiveCodec.Put32(header, 4, (uint)payloadSize);
            bool created = false;
            ArchiveBuildResult result = new ArchiveBuildResult { SourcePath = archive.SourcePath, DestinationPath = destination,
                SourceSize = archive.FileSize, PreservedPayloadBytes = archive.PayloadSize, OriginalFileCount = archive.Entries.Count };
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination));
                using (SHA256 sourceHash = SHA256.Create())
                using (SHA256 payloadHash = SHA256.Create())
                using (SHA256 outputHash = SHA256.Create())
                using (FileStream reader = new FileStream(archive.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (FileStream writer = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    writer.Write(header, 0, header.Length); Feed(outputHash, header, header.Length);
                    writer.Write(indexBytes, 0, indexBytes.Length); Feed(outputHash, indexBytes, indexBytes.Length);
                    byte[] oldPrefix = ArchiveCodec.ReadExactly(reader, checked((int)archive.PayloadStart));
                    Feed(sourceHash, oldPrefix, oldPrefix.Length);
                    byte[] buffer = new byte[1048576]; long remaining = archive.PayloadSize;
                    while (remaining > 0)
                    {
                        int amount = reader.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                        if (amount == 0) throw new EndOfStreamException("Source archive was truncated while copying.");
                        remaining -= amount; Feed(sourceHash, buffer, amount); Feed(payloadHash, buffer, amount);
                        writer.Write(buffer, 0, amount); Feed(outputHash, buffer, amount);
                    }
                    ArchiveCodec.Require(reader.ReadByte() == -1, "Source archive grew while copying.");
                    byte[] padding = new byte[(int)((4 - archive.PayloadSize % 4) % 4)];
                    writer.Write(padding, 0, padding.Length); Feed(outputHash, padding, padding.Length);
                    foreach (byte[] block in appended) { writer.Write(block, 0, block.Length); Feed(outputHash, block, block.Length); }
                    sourceHash.TransformFinalBlock(new byte[0], 0, 0); payloadHash.TransformFinalBlock(new byte[0], 0, 0);
                    outputHash.TransformFinalBlock(new byte[0], 0, 0);
                    result.SourceSha256 = ArchiveCodec.Hex(sourceHash.Hash); result.OutputSha256 = ArchiveCodec.Hex(outputHash.Hash);
                    result.PreservedPayloadSha256 = ArchiveCodec.Hex(payloadHash.Hash);
                }
                ArchiveCodec.Require(new FileInfo(archive.SourcePath).Length == archive.FileSize &&
                    File.GetLastWriteTimeUtc(archive.SourcePath) == sourceTime, "Source changed during the rebuild.");
                YggdraArchive rebuilt = new YggdraArchive(destination);
                ArchiveCodec.Require(rebuilt.Entries.Count == archive.Entries.Count + add.Count, "Unexpected output file inventory.");
                foreach (ArchiveEntry old in archive.Entries)
                {
                    ArchiveEntry current = rebuilt.Find(old.Path);
                    if (!replace.ContainsKey(old.Path)) ArchiveCodec.Require(current.Size == old.Size && current.Compressed == old.Compressed &&
                        current.PayloadOffset == old.PayloadOffset, "An unrelated directory entry changed: " + old.Path);
                }
                foreach (KeyValuePair<string, byte[]> item in changes)
                    ArchiveCodec.Require(ArchiveCodec.Equal(rebuilt.Read(item.Key), item.Value), "Rebuilt entry failed byte-for-byte validation: " + item.Key);
                using (SHA256 copied = SHA256.Create())
                using (FileStream reader = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    reader.Position = rebuilt.PayloadStart; long remaining = archive.PayloadSize; byte[] buffer = new byte[1048576];
                    while (remaining > 0)
                    {
                        int amount = reader.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                        if (amount == 0) throw new EndOfStreamException("Output payload was truncated.");
                        remaining -= amount; Feed(copied, buffer, amount);
                    }
                    copied.TransformFinalBlock(new byte[0], 0, 0);
                    ArchiveCodec.Require(ArchiveCodec.Hex(copied.Hash) == result.PreservedPayloadSha256,
                        "Original encoded payload was not preserved verbatim.");
                }
                result.OutputSize = new FileInfo(destination).Length; result.OutputFileCount = rebuilt.Entries.Count;
                result.Validated = true; return result;
            }
            catch
            {
                if (created && File.Exists(destination)) File.Delete(destination);
                throw;
            }
        }
    }

    public sealed class PackageMember
    {
        public string Name;
        public int Size;
        public int Offset;
        internal int RecordOffset;
    }

    public static class Package
    {
        public static List<PackageMember> Members(byte[] data)
        {
            ArchiveCodec.Require(data != null && data.Length >= 8, "Package header is too short.");
            uint count = ArchiveCodec.U32(data, 0), tableSize = ArchiveCodec.U32(data, 4);
            ArchiveCodec.Require(tableSize == 8L + count * 72L && tableSize <= data.Length, "Invalid package directory length.");
            List<PackageMember> result = new List<PackageMember>();
            HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
            for (uint index = 0; index < count; index++)
            {
                int position = (int)(8 + index * 72);
                string name = ArchiveCodec.Name(data, position, position + 64);
                int size = ArchiveCodec.IntSize(ArchiveCodec.U32(data, position + 64), "Package member");
                int offset = ArchiveCodec.IntSize(ArchiveCodec.U32(data, position + 68), "Package member offset");
                ArchiveCodec.Require(offset >= tableSize && (long)offset + size <= data.Length, "Package member exceeds its package.");
                ArchiveCodec.Require(name.Length != 0 && names.Add(name), "Missing or duplicated package member name.");
                result.Add(new PackageMember { Name = name, Size = size, Offset = offset, RecordOffset = position });
            }
            return result;
        }

        public static byte[] ReadMember(byte[] data, string name)
        {
            foreach (PackageMember member in Members(data))
                if (member.Name == name) return ArchiveCodec.Slice(data, member.Offset, member.Size);
            throw new FileNotFoundException("Package member not found: " + name);
        }

        public static byte[] ReplaceMember(byte[] original, string name, byte[] replacement)
        {
            if (replacement == null) throw new ArgumentNullException("replacement");
            List<PackageMember> members = Members(original);
            bool found = false;
            foreach (PackageMember member in members) if (member.Name == name) found = true;
            ArchiveCodec.Require(found, "Package member not found: " + name);
            int tableSize = (int)ArchiveCodec.U32(original, 4);
            byte[] table = ArchiveCodec.Slice(original, 0, tableSize);
            byte[] result;
            using (MemoryStream output = new MemoryStream())
            {
                output.Write(table, 0, table.Length);
                foreach (PackageMember member in members)
                {
                    byte[] content = member.Name == name ? replacement : ArchiveCodec.Slice(original, member.Offset, member.Size);
                    ArchiveCodec.Put32(table, member.RecordOffset + 64, (uint)content.Length);
                    ArchiveCodec.Put32(table, member.RecordOffset + 68, checked((uint)output.Position));
                    output.Write(content, 0, content.Length);
                    while ((output.Position & 3) != 0) output.WriteByte(0);
                }
                output.Position = 0; output.Write(table, 0, table.Length); result = output.ToArray();
            }
            foreach (PackageMember member in members)
            {
                byte[] expected = member.Name == name ? replacement : ArchiveCodec.Slice(original, member.Offset, member.Size);
                ArchiveCodec.Require(ArchiveCodec.Equal(ReadMember(result, member.Name), expected), "Rebuilt package member validation failed.");
            }
            return result;
        }
    }
}
