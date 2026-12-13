// Pure, version-locked port of oasis_exe_patch.py. C# 5 / .NET Framework.
// No file access, network access, process launches, or installed-game changes.
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace OasisPatcher
{
    public static class ExePatcher
    {
        public const int NewPortraitId = 94;
        public const string NewBasename = "bustup75_oasis.webp";
        public const string SourceSha256 = "16d5191f51f14fac0a860b27125efc31c0a9ac5b528034cad6d2b62cafdab817";
        public const string PatchedSha256 = "6076e853804f07532581221ae8e1f40fde3c8d32a44feeaf7dc2ee15b9867b93";
        public const string SourceScriptSha256 = "103e1192e6b945123f467d5a1509bf8fc6237bac0f02ef6c584fcfdd2bd8941a";
        public const string PatchedScriptSha256 = "47d59e80837962894ccc8ad841862e2572627be4f91f33b10a207579f6cb5e3b";

        private const uint TableRva = 0x2E53C0;
        private const int TableFileOffset = 0x2E31C0;
        private const int RowSize = 40;
        private const int PreservedRows = 94;
        private const int SourcePortraitId = 75;
        private static readonly int[] ScriptOffsets = { 0xACB8, 0xAE01, 0xAE53, 0xAFB2, 0xAFE8, 0xB043 };

        private sealed class IndexedReference
        {
            internal int Operand;
            internal uint Target;
            internal byte[] Prefix;
            internal IndexedReference(int operand, uint target, params byte[] prefix)
            { Operand = operand; Target = target; Prefix = prefix; }
        }

        private static readonly IndexedReference[] IndexedReferences = {
            new IndexedReference(0xC86D4, TableRva, 0x48,0x8D,0x86),
            new IndexedReference(0xEB722, TableRva, 0x4D,0x8B,0x8C,0xFC),
            new IndexedReference(0xEB7A8, TableRva, 0x4D,0x8B,0x8C,0xFC),
            new IndexedReference(0xEEA91, TableRva, 0x48,0x8B,0x94,0xDF),
            new IndexedReference(0xEEADD, TableRva, 0x48,0x8B,0x94,0xDF),
            new IndexedReference(0xEF5BD, TableRva+8, 0x41,0x0F,0xB6,0x84,0xC2),
            new IndexedReference(0xEF624, TableRva+8, 0x41,0x0F,0xB6,0x84,0xCA),
            new IndexedReference(0x93B0D, TableRva+16, 0x48,0x8B,0x94,0xD6),
            new IndexedReference(0x93B2F, TableRva+16, 0x48,0x8B,0x94,0xD6),
            new IndexedReference(0x945CD, TableRva+16, 0x48,0x8B,0x94,0xD7),
            new IndexedReference(0x945EF, TableRva+16, 0x48,0x8B,0x94,0xD7),
            new IndexedReference(0xA6F9D, TableRva+24, 0x48,0x8B,0x94,0xD5),
            new IndexedReference(0xA6FBF, TableRva+24, 0x48,0x8B,0x94,0xD5)
        };

        private sealed class Section
        { internal uint Rva, VirtualSize, RawSize, RawOffset; }

        private sealed class PeInfo
        {
            internal int Pe, Optional, Count, SectionTable;
            internal ulong ImageBase;
            internal uint SectionAlignment, FileAlignment;
            internal List<Section> Sections = new List<Section>();
        }

        private static void Require(bool condition, string message)
        { if (!condition) throw new InvalidDataException(message); }

        private static void Range(byte[] data, int offset, int count)
        { Require(offset >= 0 && count >= 0 && offset <= data.Length - count, "Binary range is outside the input."); }

        private static ushort U16(byte[] data, int offset)
        { Range(data, offset, 2); return (ushort)(data[offset] | (data[offset + 1] << 8)); }

        private static uint U32(byte[] data, int offset)
        {
            Range(data, offset, 4);
            return (uint)data[offset] | ((uint)data[offset + 1] << 8) |
                ((uint)data[offset + 2] << 16) | ((uint)data[offset + 3] << 24);
        }

        private static ulong U64(byte[] data, int offset)
        { return U32(data, offset) | ((ulong)U32(data, offset + 4) << 32); }

        private static void W16(byte[] data, int offset, ushort value)
        { Range(data, offset, 2); data[offset] = (byte)value; data[offset + 1] = (byte)(value >> 8); }

        private static void W32(byte[] data, int offset, uint value)
        {
            Range(data, offset, 4);
            for (int i = 0; i < 4; ++i) data[offset + i] = (byte)(value >> (i * 8));
        }

        private static void W64(byte[] data, int offset, ulong value)
        { W32(data, offset, (uint)value); W32(data, offset + 4, (uint)(value >> 32)); }

        private static uint Align(uint value, uint alignment)
        {
            Require(alignment != 0, "Invalid zero alignment.");
            return checked((value + alignment - 1) / alignment * alignment);
        }

        private static bool Matches(byte[] data, int offset, byte[] expected)
        {
            if (offset < 0 || offset > data.Length - expected.Length) return false;
            for (int i = 0; i < expected.Length; ++i) if (data[offset + i] != expected[i]) return false;
            return true;
        }

        private static byte[] Slice(byte[] data, int offset, int length)
        {
            Range(data, offset, length);
            byte[] result = new byte[length]; Buffer.BlockCopy(data, offset, result, 0, length); return result;
        }

        private static string Sha256(byte[] data)
        {
            using (SHA256 hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        }

        private static PeInfo ParsePe(byte[] data)
        {
            PeInfo info = new PeInfo();
            info.Pe = checked((int)U32(data, 0x3C));
            Require(Matches(data, info.Pe, new byte[] { 0x50, 0x45, 0, 0 }), "Not a PE executable.");
            info.Count = U16(data, info.Pe + 6);
            info.Optional = info.Pe + 24;
            Require(U16(data, info.Pe + 4) == 0x8664 && U16(data, info.Optional) == 0x20B,
                "Expected the supported x64 PE32+ executable.");
            info.SectionTable = info.Optional + U16(data, info.Pe + 20);
            for (int i = 0; i < info.Count; ++i)
            {
                int p = info.SectionTable + i * 40;
                Section section = new Section();
                section.VirtualSize = U32(data, p + 8); section.Rva = U32(data, p + 12);
                section.RawSize = U32(data, p + 16); section.RawOffset = U32(data, p + 20);
                info.Sections.Add(section);
            }
            info.ImageBase = U64(data, info.Optional + 24);
            info.SectionAlignment = U32(data, info.Optional + 32);
            info.FileAlignment = U32(data, info.Optional + 36);
            return info;
        }

        private static int RvaToFile(PeInfo info, uint rva)
        {
            foreach (Section section in info.Sections)
                if (rva >= section.Rva && rva - section.Rva < section.RawSize)
                    return checked((int)(section.RawOffset + rva - section.Rva));
            throw new InvalidDataException("RVA has no on-disk contents: 0x" + rva.ToString("X"));
        }

        private static uint FileToRva(PeInfo info, int offset)
        {
            Require(offset >= 0, "Negative file offset.");
            uint file = (uint)offset;
            foreach (Section section in info.Sections)
                if (file >= section.RawOffset && file - section.RawOffset < section.RawSize)
                    return checked(section.Rva + file - section.RawOffset);
            throw new InvalidDataException("File offset is outside sections: 0x" + offset.ToString("X"));
        }

        private static List<uint> RelocationSlots(byte[] data, int offset, int size)
        {
            Range(data, offset, size);
            List<uint> result = new List<uint>();
            int end = checked(offset + size), position = offset;
            while (position < end)
            {
                uint page = U32(data, position); int blockSize = checked((int)U32(data, position + 4));
                Require(blockSize >= 8 && blockSize % 4 == 0 && blockSize <= end - position,
                    "Invalid base-relocation block.");
                for (int entryOffset = position + 8; entryOffset < position + blockSize; entryOffset += 2)
                {
                    ushort entry = U16(data, entryOffset); int kind = entry >> 12;
                    Require(kind == 0 || kind == 10, "Unsupported relocation type.");
                    if (kind == 10) result.Add(checked(page + (uint)(entry & 0xFFF)));
                }
                position += blockSize;
            }
            Require(position == end, "Invalid relocation directory length.");
            return result;
        }

        private static byte[] MakeRelocationBlocks(List<uint> slots)
        {
            SortedSet<uint> unique = new SortedSet<uint>(slots);
            SortedDictionary<uint, List<ushort>> grouped = new SortedDictionary<uint, List<ushort>>();
            foreach (uint rva in unique)
            {
                uint page = rva & 0xFFFFF000U;
                if (!grouped.ContainsKey(page)) grouped.Add(page, new List<ushort>());
                grouped[page].Add((ushort)(0xA000U | (rva & 0xFFFU)));
            }
            int total = 0;
            foreach (List<ushort> entries in grouped.Values)
            {
                if (entries.Count % 2 != 0) entries.Add(0);
                total = checked(total + 8 + entries.Count * 2);
            }
            byte[] blocks = new byte[total]; int position = 0;
            foreach (KeyValuePair<uint, List<ushort>> pair in grouped)
            {
                int blockSize = 8 + pair.Value.Count * 2;
                W32(blocks, position, pair.Key); W32(blocks, position + 4, (uint)blockSize);
                for (int i = 0; i < pair.Value.Count; ++i) W16(blocks, position + 8 + i * 2, pair.Value[i]);
                position += blockSize;
            }
            return blocks;
        }

        private static uint Checksum(byte[] data, int checksumOffset)
        {
            uint value = 0;
            for (int position = 0; position < data.Length; position += 2)
            {
                if (position >= checksumOffset && position < checksumOffset + 4) continue;
                uint word = data[position];
                if (position + 1 < data.Length) word |= (uint)data[position + 1] << 8;
                value += word; value = (value & 0xFFFFU) + (value >> 16);
            }
            value = (value & 0xFFFFU) + (value >> 16);
            return unchecked(value + (uint)data.Length);
        }

        public static byte[] Patch(byte[] original)
        {
            if (original == null) throw new ArgumentNullException("original");
            string digest = Sha256(original);
            Require(digest == SourceSha256, "Unsupported or already modified executable. The original supported build is required. SHA-256: " + digest);
            PeInfo info = ParsePe(original); int optional = info.Optional;
            Require(info.Count == 7 && info.ImageBase == 0x140000000UL, "Unexpected supported-build layout.");
            Require(RvaToFile(info, TableRva) == TableFileOffset, "Unexpected portrait-table location.");
            int securityDirectory = optional + 112 + 4 * 8;
            Require(U32(original, securityDirectory) == 0 && U32(original, securityDirectory + 4) == 0,
                "Refusing to invalidate an Authenticode certificate.");
            int newHeader = info.SectionTable + info.Count * 40;
            Require(newHeader + 40 <= U32(original, optional + 60) && Matches(original, newHeader, new byte[40]),
                "No empty PE section-header slot.");
            uint lastRawEnd = 0, lastVirtualEnd = 0;
            foreach (Section section in info.Sections)
            {
                lastRawEnd = Math.Max(lastRawEnd, checked(section.RawOffset + section.RawSize));
                lastVirtualEnd = Math.Max(lastVirtualEnd, checked(section.Rva + Math.Max(section.VirtualSize, section.RawSize)));
            }
            Require(lastRawEnd == original.Length, "Unexpected executable overlay.");
            uint newRva = Align(lastVirtualEnd, info.SectionAlignment);
            int newRaw = checked((int)Align((uint)original.Length, info.FileAlignment));
            byte[] oldTable = Slice(original, TableFileOffset, PreservedRows * RowSize);
            byte[] newRow = Slice(original, TableFileOffset + SourcePortraitId * RowSize, RowSize);
            int nameOffset = (NewPortraitId + 1) * RowSize;
            uint nameRva = checked(newRva + (uint)nameOffset);
            W64(newRow, 0, checked(info.ImageBase + nameRva));
            byte[] name = Encoding.ASCII.GetBytes(NewBasename + "\0");
            int relocationPayloadOffset = checked((int)Align((uint)(nameOffset + name.Length), 4));

            int directoryOffset = optional + 112 + 5 * 8;
            uint oldRelocationRva = U32(original, directoryOffset);
            int oldRelocationSize = checked((int)U32(original, directoryOffset + 4));
            int oldRelocationFile = RvaToFile(info, oldRelocationRva);
            byte[] oldRelocations = Slice(original, oldRelocationFile, oldRelocationSize);
            List<uint> oldSlots = RelocationSlots(original, oldRelocationFile, oldRelocationSize);
            List<uint> copiedSlots = new List<uint>(), cloneSlots = new List<uint>();
            uint sourceRowRva = TableRva + SourcePortraitId * RowSize;
            foreach (uint slot in oldSlots)
            {
                if (slot >= TableRva && slot < TableRva + PreservedRows * RowSize)
                    copiedSlots.Add(checked(newRva + slot - TableRva));
                if (slot >= sourceRowRva && slot < sourceRowRva + RowSize)
                    cloneSlots.Add(checked(newRva + NewPortraitId * RowSize + slot - sourceRowRva));
            }
            Require(copiedSlots.Count == 373 && cloneSlots.Count == 4, "Unexpected table-pointer relocation coverage.");
            List<uint> newSlots = new List<uint>(copiedSlots); newSlots.AddRange(cloneSlots);
            byte[] extraRelocations = MakeRelocationBlocks(newSlots);
            int virtualSize = checked(relocationPayloadOffset + oldRelocationSize + extraRelocations.Length);
            int rawSize = checked((int)Align((uint)virtualSize, info.FileAlignment));
            byte[] patched = new byte[checked(newRaw + rawSize)];
            Buffer.BlockCopy(original, 0, patched, 0, original.Length);
            Buffer.BlockCopy(oldTable, 0, patched, newRaw, oldTable.Length);
            Buffer.BlockCopy(newRow, 0, patched, newRaw + oldTable.Length, newRow.Length);
            Buffer.BlockCopy(name, 0, patched, newRaw + nameOffset, name.Length);
            Buffer.BlockCopy(oldRelocations, 0, patched, newRaw + relocationPayloadOffset, oldRelocationSize);
            Buffer.BlockCopy(extraRelocations, 0, patched, newRaw + relocationPayloadOffset + oldRelocationSize, extraRelocations.Length);

            foreach (IndexedReference reference in IndexedReferences)
            {
                Require(Matches(original, reference.Operand - reference.Prefix.Length, reference.Prefix) &&
                    U32(original, reference.Operand) == reference.Target,
                    "Unexpected indexed table instruction at 0x" + reference.Operand.ToString("X"));
                uint replacement = checked(newRva + reference.Target - TableRva);
                Require(replacement < 0x80000000U, "Table displacement does not fit signed disp32.");
                W32(patched, reference.Operand, replacement);
            }
            int[] ripInstructions = { 0x99099, 0xC9279 };
            byte[][] ripPrefixes = { new byte[] { 0x48, 0x8D, 0x1D }, new byte[] { 0x48, 0x8D, 0x0D } };
            for (int i = 0; i < ripInstructions.Length; ++i)
            {
                int instruction = ripInstructions[i];
                Require(Matches(original, instruction, ripPrefixes[i]), "Unexpected RIP-relative instruction.");
                uint nextRva = checked(FileToRva(info, instruction) + 7);
                int oldDisplacement = unchecked((int)U32(original, instruction + 3));
                Require((long)nextRva + oldDisplacement == TableRva, "Unexpected RIP-relative target.");
                long displacement = (long)newRva - nextRva;
                Require(displacement >= Int32.MinValue && displacement <= Int32.MaxValue, "RIP displacement out of range.");
                W32(patched, instruction + 3, unchecked((uint)(int)displacement));
            }

            Buffer.BlockCopy(Encoding.ASCII.GetBytes(".oasis\0\0"), 0, patched, newHeader, 8);
            W32(patched, newHeader + 8, (uint)virtualSize); W32(patched, newHeader + 12, newRva);
            W32(patched, newHeader + 16, (uint)rawSize); W32(patched, newHeader + 20, (uint)newRaw);
            W32(patched, newHeader + 36, 0xC0000040U); // Initialized, readable, writable data.
            W16(patched, info.Pe + 6, checked((ushort)(info.Count + 1)));
            W32(patched, optional + 8, checked(U32(original, optional + 8) + (uint)rawSize));
            W32(patched, optional + 56, Align(checked(newRva + (uint)virtualSize), info.SectionAlignment));
            W32(patched, directoryOffset, checked(newRva + (uint)relocationPayloadOffset));
            W32(patched, directoryOffset + 4, (uint)(oldRelocationSize + extraRelocations.Length));
            W32(patched, optional + 64, Checksum(patched, optional + 64));

            Require(ParsePe(patched).Count == 8, "Section-count verification failed.");
            Require(Matches(patched, TableFileOffset, oldTable) && Matches(patched, newRaw, oldTable),
                "Preserved original portrait rows changed.");
            List<uint> finalSlots = RelocationSlots(patched, newRaw + relocationPayloadOffset,
                oldRelocationSize + extraRelocations.Length);
            HashSet<uint> expectedSlots = new HashSet<uint>(oldSlots); expectedSlots.UnionWith(newSlots);
            Require(finalSlots.Count == oldSlots.Count + 377 && expectedSlots.SetEquals(finalSlots),
                "Merged relocation verification failed.");
            Require(Sha256(patched) == PatchedSha256, "Executable output failed the reference SHA-256 check.");
            return patched;
        }

        public static byte[] PatchScript(byte[] original)
        {
            if (original == null) throw new ArgumentNullException("original");
            Require(Sha256(original) == SourceScriptSha256,
                "Unsupported or already modified Stage10-1.bin script. The original supported script is required.");
            byte[] expected = { 0x42, 0x0A, 0x00, 0x4B, 0x00, 0x01, 0x00, 0xC7, 0x00, 0x04 };
            // Keep every original command and text address in place. The Mint
            // line shares its earlier portrait cue with another line, so give
            // only the Mint line a small native call/return block at the end.
            Require(original.Length == 0xC30C, "Unexpected original scene length.");
            Require(Matches(original, 0xADF5, new byte[] { 0x46,0x07,0x00,0x31,0xBE,0x00,0x00 }),
                "Unexpected Elemina Mint dialogue command.");
            Require(Matches(original, 0xADE4, new byte[] { 0x42,0x0A,0x00,0x0D,0x00,0x00,0x00,0x00,0x00,0x05 }),
                "Unexpected Yggdra portrait layout.");
            Require(Matches(original, 0xAE3C, new byte[] { 0x2B,0x06,0x01,0x00,0x49,0x00 }) &&
                Matches(original, 0xAE42, new byte[] { 0x42,0x0A,0x00,0x0D,0x00,0x00,0x00,0x00,0x00,0x05 }),
                "Unexpected Yggdra scream portrait command.");
            byte[] patched = new byte[original.Length + 19];
            Buffer.BlockCopy(original, 0, patched, 0, original.Length);
            foreach (int offset in ScriptOffsets)
            {
                Require(Matches(original, offset, expected), "Unexpected oasis fairy command at 0x" + offset.ToString("X"));
                // Only the uint16 portrait ID changes. Keep name 199 (Desert Fairy),
                // visibility, layout, and every other command byte unchanged.
                W16(patched, offset + 3, NewPortraitId);
            }
            // Script07/type0 retains the current script frame base, including
            // when a trainer uses a private replay copy. Its native return
            // resumes at ADFC, immediately after the original dialogue site.
            byte[] mintCall = { 0x07,0x07,0x00,0x0C,0xC3,0x00,0x00 };
            Buffer.BlockCopy(mintCall, 0, patched, 0xADF5, mintCall.Length);
            Buffer.BlockCopy(original, 0xADE4, patched, original.Length, 10);
            W16(patched, original.Length + 3, 72);
            patched[original.Length + 5] = 1; // Load bustup72 for this line.
            Buffer.BlockCopy(original, 0xADF5, patched, original.Length + 10, 7);
            patched[original.Length + 17] = 0x06;
            patched[original.Length + 18] = 0x02;
            // Existing override AE3C already chooses bustup73 for the scream.
            patched[0xAE47] = 1;
            Require(Sha256(patched) == PatchedScriptSha256, "Script output failed the reference SHA-256 check.");
            return patched;
        }
    }
}
