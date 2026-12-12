using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace OasisPatcher
{
    public sealed class ArtPackage
    {
        public Dictionary<string, string> Entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public List<string> Errors = new List<string>();
        public List<string> Notes = new List<string>();
        public bool IsValid { get { return Errors.Count == 0 && Images.Count == 5; } }
        internal Dictionary<string, byte[]> Images = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
    }
    public sealed class ArtworkSelection
    {
        public string TargetKey;
        public string FilePath;
        public bool IsValid;
        public string Message;
        public int Width;
        public int Height;
        public List<string> Notes = new List<string>();
    }
    public sealed class GameState
    {
        public bool IsValid;
        public string Message;
        public bool CanRestore;
    }
    public sealed class PatchReport
    {
        public bool Success;
        public string Message;
        public string BackupPath;
    }
    public sealed class BackupState
    {
        public string Tool = "YggdraOasisCgPatcher";
        public int Version = 1;
        public string Status;
        public Dictionary<string, string> CurrentHashes;
        public Dictionary<string, string> PendingHashes;
        public Dictionary<string, string> PreviousHashes;
        public string PendingFolder;
    }
    internal sealed class Context
    {
        public string Game;
        public string Backup;
        public string Original;
        public BackupState State;
        public Dictionary<string, string> Current;
    }

    public static class OasisPatchEngine
    {
        public static readonly string[] ArtNames = { "EvtCg.webp", "EX_EvtCg.webp", "bustup72.webp", "bustup73.webp", "bustup75.webp" };
        private static readonly string[] GameFiles = { "YggdraUnion.exe", "assets/data.bin", "assets/data_en.bin" };
        private static readonly Dictionary<string, string> OriginalHashes = new Dictionary<string, string> {
            { "YggdraUnion.exe", "16d5191f51f14fac0a860b27125efc31c0a9ac5b528034cad6d2b62cafdab817" },
            { "assets/data.bin", "48d313ab62c22e44aa09714efcad84e8ba623042c2d34e75e8287e728f7a19f7" },
            { "assets/data_en.bin", "aa5f7662bd529597ede3863a684750b279fe60487e99ebc56ad469b5e260f320" }
        };
        private const string BackupName = ".oasis-cg-backup";
        private const string ScriptName = "data/Script/Stage10-1.bin";
        private const string NewFairy = "data/Bustup/bustup75_oasis.webp";
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        public static string Hash(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create()) return Hex(sha.ComputeHash(bytes));
        }
        private static string HashFile(string path)
        {
            using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (SHA256 sha = SHA256.Create()) return Hex(sha.ComputeHash(file));
        }
        private static string Hex(byte[] bytes) { return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant(); }
        private static void Require(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
        private static string At(string root, string relative)
        {
            string full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            Require(full.StartsWith(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "A file path left the selected folder.");
            return full;
        }
        private static void NoLink(string path)
        {
            if (File.Exists(path) || Directory.Exists(path))
                Require((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0, "Linked files or folders are not supported: " + Path.GetFileName(path));
        }
        private static Dictionary<string, string> HashGame(string root)
        {
            Dictionary<string, string> hashes = new Dictionary<string, string>();
            NoLink(root); NoLink(At(root, "assets"));
            foreach (string relative in GameFiles)
            {
                string path = At(root, relative); NoLink(path);
                Require(File.Exists(path), "Select the game folder containing YggdraUnion.exe and the assets folder.");
                hashes[relative] = HashFile(path);
            }
            return hashes;
        }
        private static bool SameHashes(Dictionary<string, string> first, Dictionary<string, string> second)
        {
            return first != null && second != null && GameFiles.All(delegate(string p) { return first.ContainsKey(p) && second.ContainsKey(p) && first[p] == second[p]; });
        }
        private static bool KnownHash(string path, string hash, params Dictionary<string, string>[] choices)
        {
            return choices.Any(delegate(Dictionary<string, string> choice) { return choice != null && choice.ContainsKey(path) && choice[path] == hash; });
        }

        private static string CanonicalTarget(string targetKey)
        {
            string canonical = ArtNames.FirstOrDefault(delegate(string name) { return String.Equals(name,targetKey,StringComparison.OrdinalIgnoreCase); });
            Require(canonical != null,"Choose one of the five artwork slots.");
            return canonical;
        }

        private static byte[] ReadArtwork(string targetKey, string filePath, out ArtworkSelection selection)
        {
            string canonical = CanonicalTarget(targetKey);
            selection = new ArtworkSelection { TargetKey=canonical, FilePath=Path.GetFullPath(filePath) };
            byte[] bytes;
            using(FileStream stream = new FileStream(selection.FilePath,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                Require(stream.Length>=12,"This file is empty or too short to identify as a WebP image.");
                Require(stream.Length<=0x3FFFFFFF,"This file exceeds the game archive's maximum entry size.");
                byte[] signature=new byte[12];ReadFully(stream,signature,signature.Length);
                if(signature[0]==0x89 && Encoding.ASCII.GetString(signature,1,3)=="PNG")
                    throw new InvalidDataException("This file contains PNG data. Export it as a still WebP image; changing the filename alone does not convert it.");
                if(signature[0]==0x50 && signature[1]==0x4B)
                    throw new InvalidDataException("This is an archive. Extract your images yourself, then drop one WebP image into this slot.");
                Require(Encoding.ASCII.GetString(signature,0,4)=="RIFF" && Encoding.ASCII.GetString(signature,8,4)=="WEBP","This file is not a WebP image. Select a WebP export for this slot.");
                stream.Position=0;
                bytes=new byte[(int)stream.Length];ReadFully(stream,bytes,bytes.Length);
            }
            int width,height;ReadWebPDimensions(bytes,out width,out height);
            selection.Width=width;selection.Height=height;selection.IsValid=true;
            selection.Message=width>0 && height>0 ? "Loaded — "+width+" × "+height : "Loaded — dimensions unavailable";
            return bytes;
        }

        public static ArtworkSelection InspectArtwork(string targetKey,string filePath)
        {
            try
            {
                ArtworkSelection result;ReadArtwork(targetKey,filePath,out result);return result;
            }
            catch(Exception error)
            {
                return new ArtworkSelection {TargetKey=targetKey,FilePath=filePath,IsValid=false,Message=error.Message};
            }
        }

        public static ArtPackage InspectFiles(Dictionary<string,string> files)
        {
            ArtPackage package=new ArtPackage();
            Dictionary<string,string> mapped=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            if(files==null) {package.Errors.Add("Assign one image to each of the five slots.");return package;}
            foreach(KeyValuePair<string,string> pair in files)
            {
                try
                {
                    string key=CanonicalTarget(pair.Key);
                    Require(!mapped.ContainsKey(key),"An artwork slot was assigned more than once.");mapped.Add(key,pair.Value);
                }
                catch(Exception error) {package.Errors.Add(error.Message);}
            }
            foreach(string key in ArtNames)
            {
                string path;
                if(!mapped.TryGetValue(key,out path) || String.IsNullOrWhiteSpace(path)) {package.Errors.Add("No image assigned to "+key+".");continue;}
                try
                {
                    ArtworkSelection selected;byte[] bytes=ReadArtwork(key,path,out selected);
                    package.Images.Add(key,bytes);package.Entries.Add(key,selected.FilePath);
                    foreach(string note in selected.Notes)package.Notes.Add(key+": "+note);
                }
                catch(Exception error) {package.Errors.Add(key+": "+error.Message);}
            }
            return package;
        }

        private static uint U32(byte[] bytes, int offset) { return BitConverter.ToUInt32(bytes, offset); }
        private static int U24(byte[] bytes, int offset) { return bytes[offset] | bytes[offset + 1] << 8 | bytes[offset + 2] << 16; }
        // Size is display metadata only. Importing never depends on decoding pixels,
        // matching an original size, or satisfying a particular WebP chunk layout.
        private static void ReadWebPDimensions(byte[] bytes,out int width,out int height)
        {
            width=0;height=0;long at=12;
            while(at+8<=bytes.Length)
            {
                string tag=Encoding.ASCII.GetString(bytes,(int)at,4);
                uint length=U32(bytes,(int)at+4);long end=at+8+length;
                if(end>bytes.Length)return;
                int data=(int)at+8;
                if(tag=="VP8X" && length>=10)
                {
                    width=U24(bytes,data+4)+1;height=U24(bytes,data+7)+1;return;
                }
                if(tag=="VP8 " && length>=10 && bytes[data+3]==0x9D && bytes[data+4]==1 && bytes[data+5]==0x2A)
                {
                    width=BitConverter.ToUInt16(bytes,data+6)&0x3FFF;height=BitConverter.ToUInt16(bytes,data+8)&0x3FFF;return;
                }
                if(tag=="VP8L" && length>=5 && bytes[data]==0x2F)
                {
                    uint bits=U32(bytes,data+1);width=(int)(bits&0x3FFF)+1;height=(int)((bits>>14)&0x3FFF)+1;return;
                }
                at=end+(length&1);
            }
        }

        private static Context LoadContext(string gamePath)
        {
            Context context = new Context(); context.Game = Path.GetFullPath(gamePath);
            Require(Directory.Exists(context.Game), "Choose the installed Yggdra Union folder.");
            context.Current = HashGame(context.Game); context.Backup = At(context.Game, BackupName); NoLink(context.Backup);
            if (Directory.Exists(context.Backup))
            {
                string stateFile = At(context.Backup, "state.json"); NoLink(stateFile);
                Require(File.Exists(stateFile), "An incomplete or unrelated backup folder exists. Keep it intact and resolve it before patching.");
                context.State = Json.Deserialize<BackupState>(File.ReadAllText(stateFile));
                Require(context.State != null && context.State.Tool == "YggdraOasisCgPatcher" && context.State.Version == 1, "The backup belongs to another tool or version.");
                context.Original = At(context.Backup, "original");
                Require(SameHashes(HashGame(context.Original), OriginalHashes), "The original backup failed verification. The game will not be changed.");
                if (context.State.PendingFolder != null)
                    Require(Regex.IsMatch(context.State.PendingFolder, "^transaction-[a-f0-9]{32}$"), "Invalid pending transaction record.");
                foreach (string file in GameFiles)
                    Require(KnownHash(file, context.Current[file], OriginalHashes, context.State.CurrentHashes, context.State.PreviousHashes, context.State.PendingHashes), "The installed " + file + " was changed by another update or mod. Restore or resolve that change before using this tool.");
            }
            else
            {
                Require(SameHashes(context.Current, OriginalHashes), "This game version is not supported, or its files are already modified. This tool requires the original version inspected for this project.");
                context.Original = context.Game;
            }
            return context;
        }

        public static GameState InspectGame(string gamePath)
        {
            try
            {
                Context context = LoadContext(gamePath); bool pending = context.State != null && context.State.PendingFolder != null;
                return new GameState { IsValid = !pending, CanRestore = context.State != null,
                    Message = pending ? "An interrupted patch was found. Use Restore originals before patching again." : context.State == null ? "Supported original game. A backup will be created when you click Apply patch." : "Original backup verified. Ready to apply the selected artwork or restore originals." };
            }
            catch (Exception error) { return new GameState { IsValid = false, CanRestore = false, Message = error.Message }; }
        }
        private static void SaveState(Context context)
        {
            string path = At(context.Backup, "state.json"); string temporary = At(context.Backup, "state-" + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(temporary, Json.Serialize(context.State), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temporary, path, null, true); else File.Move(temporary, path);
        }
        private static void CopyGameFiles(string from, string to)
        {
            foreach (string relative in GameFiles)
            {
                string destination = At(to, relative); Directory.CreateDirectory(Path.GetDirectoryName(destination));
                File.Copy(At(from, relative), destination, false);
            }
        }
        private static void EnsureBackup(Context context, Action<string> progress)
        {
            if (context.State != null) return;
            progress("Backing up the original game files...");
            Require(!Directory.Exists(context.Backup), "The backup folder appeared during the build. Please try again after checking it.");
            string temporary = At(context.Game, BackupName + ".creating-" + Guid.NewGuid().ToString("N"));
            Require(!Directory.Exists(temporary), "Unexpected backup folder collision.");
            Directory.CreateDirectory(temporary);
            try
            {
                string original = At(temporary, "original"); Directory.CreateDirectory(original);
                CopyGameFiles(context.Game, original);
                Require(SameHashes(HashGame(original), OriginalHashes), "Backup verification failed. The installed game has not been changed.");
                BackupState ready = new BackupState { Status = "Ready", CurrentHashes = context.Current };
                File.WriteAllText(At(temporary,"state.json"), Json.Serialize(ready), new UTF8Encoding(false));
                // Both resolved paths are fixed children of the selected game folder.
                Directory.Move(temporary,context.Backup);
                context.State = ready; context.Original = At(context.Backup,"original");
            }
            catch { try { DeleteOwned(temporary,context.Game,BackupName + ".creating-"); } catch { } throw; }
        }
        private static void CheckWritable(Context context)
        {
            foreach (string relative in GameFiles)
            {
                // Exclusive opens are probes only: no file content is written here.
                using (FileStream probe = new FileStream(At(context.Game, relative), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            }
        }
        private static void DeleteOwned(string path, string parent, string prefix)
        {
            string full = Path.GetFullPath(path); string expectedParent = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar);
            Require(String.Equals(Path.GetDirectoryName(full), expectedParent, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(full).StartsWith(prefix, StringComparison.Ordinal), "Refusing to remove an unexpected working folder.");
            if (!Directory.Exists(full)) return;
            NoLink(full);
            foreach (string item in Directory.GetFileSystemEntries(full))
            {
                NoLink(item);
                if (Directory.Exists(item)) DeleteTreeInside(item, full); else File.Delete(item);
            }
            Directory.Delete(full);
        }
        private static void DeleteTreeInside(string path, string root)
        {
            Require(Path.GetFullPath(path).StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Unexpected cleanup path."); NoLink(path);
            foreach (string item in Directory.GetFileSystemEntries(path))
            {
                NoLink(item); if (Directory.Exists(item)) DeleteTreeInside(item, root); else File.Delete(item);
            }
            Directory.Delete(path);
        }

        private static void Commit(Context context, string prepared, Dictionary<string,string> desired, string finalStatus, Action<string> progress)
        {
            Require(SameHashes(HashGame(context.Game), context.Current), "The game changed while preparing the patch. Nothing was installed.");
            CheckWritable(context);
            string folderName = "transaction-" + Guid.NewGuid().ToString("N"); string transaction = At(context.Backup, folderName);
            Directory.CreateDirectory(transaction);
            string incoming = At(transaction, "incoming"), rollback = At(transaction, "rollback");
            Directory.CreateDirectory(incoming); Directory.CreateDirectory(rollback);
            CopyGameFiles(prepared, incoming); CopyGameFiles(context.Game, rollback);
            Require(SameHashes(HashGame(incoming), desired) && SameHashes(HashGame(rollback), context.Current), "Transaction verification failed. The installed files were not changed.");
            context.State.PreviousHashes = context.Current; context.State.PendingHashes = desired;
            context.State.PendingFolder = folderName; context.State.Status = "Applying"; SaveState(context);
            try
            {
                progress(finalStatus == "Restored" ? "Restoring the original game files..." : "Installing the verified artwork patch...");
                foreach (string relative in GameFiles) File.Replace(At(incoming, relative), At(context.Game, relative), null, true);
                Require(SameHashes(HashGame(context.Game), desired), "Installed file verification failed.");
                context.State.CurrentHashes = desired; context.State.PreviousHashes = null; context.State.PendingHashes = null;
                context.State.PendingFolder = null; context.State.Status = finalStatus; SaveState(context);
            }
            catch (Exception failure)
            {
                bool rolledBack = false;
                try
                {
                    foreach (string relative in GameFiles)
                    {
                        string source = At(rollback, relative); string temporary = At(transaction, "recover/" + relative);
                        Directory.CreateDirectory(Path.GetDirectoryName(temporary)); File.Copy(source, temporary, false);
                        File.Replace(temporary, At(context.Game, relative), null, true);
                    }
                    rolledBack = SameHashes(HashGame(context.Game), context.Current);
                    if (rolledBack)
                    {
                        context.State.CurrentHashes = context.Current; context.State.PreviousHashes = null; context.State.PendingHashes = null;
                        context.State.PendingFolder = null; context.State.Status = "RolledBack"; SaveState(context);
                    }
                }
                catch { rolledBack = false; }
                if (rolledBack) throw new IOException("Patching failed and the previous files were restored. " + failure.Message, failure);
                throw new IOException("Patching was interrupted. Close the game and use Restore originals. Verified backups are in " + context.Backup + ". " + failure.Message, failure);
            }
            try { DeleteOwned(transaction, context.Backup, "transaction-"); } catch { progress("The patch succeeded. Temporary transaction files remain in the backup folder."); }
        }

        private static void CompareUntouched(YggdraArchive original, YggdraArchive patched, HashSet<string> changed)
        {
            using (FileStream before = File.OpenRead(original.SourcePath))
            using (FileStream after = File.OpenRead(patched.SourcePath))
            {
                byte[] a = new byte[65536], b = new byte[65536];
                foreach (ArchiveEntry entry in original.Entries)
                {
                    if (changed.Contains(entry.Path)) continue;
                    ArchiveEntry same = patched.Find(entry.Path);
                    Require(entry.Size == same.Size && entry.Compressed == same.Compressed, "An unrelated entry changed: " + entry.Path);
                    before.Position = entry.AbsoluteOffset; after.Position = same.AbsoluteOffset; int remain = entry.Size;
                    while (remain > 0)
                    {
                        int count = Math.Min(remain, a.Length); ReadFully(before, a, count); ReadFully(after, b, count);
                        for (int i = 0; i < count; i++) if (a[i] != b[i]) throw new InvalidDataException("An unrelated resource changed: " + entry.Path);
                        remain -= count;
                    }
                }
            }
        }
        private static void ReadFully(Stream stream, byte[] buffer, int count)
        {
            int offset = 0; while (offset < count) { int read = stream.Read(buffer, offset, count - offset); Require(read > 0, "A file was truncated during verification."); offset += read; }
        }
        private static string Prepare(Context context, ArtPackage art, Action<string> progress)
        {
            string staging = Path.Combine(Path.GetTempPath(), "YggdraOasisPatcher-" + Guid.NewGuid().ToString("N"));
            Require(!Directory.Exists(staging), "Unexpected staging folder collision."); Directory.CreateDirectory(staging); Directory.CreateDirectory(At(staging,"assets"));
            try
            {
                string dataSource = At(context.Original, "assets/data.bin"), enSource = At(context.Original,"assets/data_en.bin");
                YggdraArchive data = new YggdraArchive(dataSource), english = new YggdraArchive(enSource);
                byte[] originalPackage = english.Read("data/Ending/Event_CG.pck");
                byte[] cgPackage = Package.ReplaceMember(originalPackage, "EvtCg.webp", art.Images["EvtCg.webp"]);
                byte[] script = ExePatcher.PatchScript(english.Read(ScriptName));
                Dictionary<string,byte[]> replacements = new Dictionary<string,byte[]> {
                    {"data/Extra/EX_EvtCg.webp", art.Images["EX_EvtCg.webp"]},
                    {"data/Bustup/bustup72.webp", art.Images["bustup72.webp"]},
                    {"data/Bustup/bustup73.webp", art.Images["bustup73.webp"]}
                };
                progress("Preparing the gallery, portraits, and oasis-only fairy...");
                ArchiveRebuilder.Rebuild(dataSource, At(staging,"assets/data.bin"), replacements, new Dictionary<string,byte[]> { {NewFairy,art.Images["bustup75.webp"]} });
                progress("Preparing the scene CG and oasis references...");
                ArchiveRebuilder.Rebuild(enSource, At(staging,"assets/data_en.bin"), new Dictionary<string,byte[]> { {"data/Ending/Event_CG.pck",cgPackage}, {ScriptName,script} }, new Dictionary<string,byte[]>());
                File.WriteAllBytes(At(staging,"YggdraUnion.exe"), ExePatcher.Patch(File.ReadAllBytes(At(context.Original,"YggdraUnion.exe"))));
                progress("Verifying all replacements and the resources that must stay unchanged...");
                YggdraArchive rebuilt = new YggdraArchive(At(staging,"assets/data.bin")), rebuiltEn = new YggdraArchive(At(staging,"assets/data_en.bin"));
                Require(rebuilt.Entries.Count == data.Entries.Count + 1 && rebuiltEn.Entries.Count == english.Entries.Count, "Unexpected rebuilt archive contents.");
                foreach (KeyValuePair<string,byte[]> pair in replacements) Require(rebuilt.Read(pair.Key).SequenceEqual(pair.Value), "Artwork verification failed: " + pair.Key);
                Require(rebuilt.Read(NewFairy).SequenceEqual(art.Images["bustup75.webp"]), "The new fairy artwork failed verification.");
                Require(Package.ReadMember(rebuiltEn.Read("data/Ending/Event_CG.pck"),"EvtCg.webp").SequenceEqual(art.Images["EvtCg.webp"]), "The scene CG failed verification.");
                Require(Package.ReadMember(originalPackage,"BriefingText_99.webp").SequenceEqual(Package.ReadMember(rebuiltEn.Read("data/Ending/Event_CG.pck"),"BriefingText_99.webp")), "The unrelated CG package member changed.");
                Require(rebuiltEn.Read(ScriptName).SequenceEqual(script), "The oasis references failed verification.");
                CompareUntouched(data,rebuilt,new HashSet<string>(replacements.Keys));
                CompareUntouched(english,rebuiltEn,new HashSet<string> {"data/Ending/Event_CG.pck",ScriptName});
                return staging;
            }
            catch { try { DeleteOwned(staging,Path.GetTempPath(),"YggdraOasisPatcher-"); } catch { } throw; }
        }

        public static PatchReport ApplyFiles(string gamePath, Dictionary<string,string> files, Action<string> progress)
        {
            if (progress == null) progress = delegate(string message) { };
            ArtPackage art = InspectFiles(files); Require(art.IsValid, String.Join(Environment.NewLine,art.Errors));
            progress("Checking the selected game and original backup..."); Context context = LoadContext(gamePath);
            Require(context.State == null || context.State.PendingFolder == null, "Use Restore originals to finish recovery from the interrupted patch first.");
            CheckWritable(context);
            string staging = Prepare(context, art, progress);
            try
            {
                Require(SameHashes(HashGame(context.Game),context.Current), "The game changed while preparing the patch. Nothing was installed.");
                EnsureBackup(context, progress);
                Dictionary<string,string> desired = HashGame(staging);
                Commit(context,staging,desired,"Installed",progress);
                progress("Patch complete. Original files are backed up.");
                return new PatchReport { Success=true,BackupPath=context.Backup,Message="The five artwork replacements are installed. The fairy change is isolated to the oasis. Use Restore originals to undo this patch." };
            }
            finally { try { DeleteOwned(staging,Path.GetTempPath(),"YggdraOasisPatcher-"); } catch { } }
        }

        public static PatchReport Restore(string gamePath, Action<string> progress)
        {
            if (progress == null) progress = delegate(string message) { };
            progress("Verifying the original backup..."); Context context = LoadContext(gamePath);
            Require(context.State != null,"No backup from this tool was found in the selected game folder.");
            if (SameHashes(context.Current,OriginalHashes))
            {
                context.State.CurrentHashes=context.Current; context.State.PendingHashes=null;context.State.PreviousHashes=null;context.State.PendingFolder=null;context.State.Status="Restored";SaveState(context);
                return new PatchReport {Success=true,BackupPath=context.Backup,Message="The game already matches the original files. Your backup is retained."};
            }
            Commit(context,context.Original,OriginalHashes,"Restored",progress);
            return new PatchReport {Success=true,BackupPath=context.Backup,Message="The original three game files have been restored. Your selected artwork files and backup are retained."};
        }
    }
}
