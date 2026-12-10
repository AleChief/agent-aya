// Agent aYa bridge, the folder of incoming files (UPD XML) on the accountant's computer. Compiled by aya-bridge.ps1
// together with AyaLink.cs (C# 5, .NET Framework 4.x). Keep this file ASCII: the names of the folders come from
// texts.json.
//
// A link has the folder <root>\<base name>-<hash>\ with a subfolder per state of a file (incoming, work, done, skipped,
// duplicate, unrecognized, declined, cancelled). Names of files come from the directory listing only: 1C never names a path, and the base
// name taken from the link's connection string is reduced to one plain folder name. A file is opened without following
// a reparse point: a symbolic link or a junction (a name surrogate tag) is never read, a placeholder of a cloud folder
// (OneDrive) is read as a file. The handle that read a file stays open until the file is moved; it lets others read the
// file but not write it, so the bytes sent to 1C are the bytes that move.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace AgentAYa
{
    public class InboxFile
    {
        public string Name;
        public string Path;
        public long Length;
        public DateTime WrittenUtc;
        public bool IsLink;
        // The entry could not be read from the listing (a long path, no access): reported, never touched.
        public string Problem;
    }

    // A file opened for the inbox. Dispose after the move (or when the file stays).
    public class InboxOpen : IDisposable
    {
        public byte[] Data;
        public long Length;
        // Another process holds the file open for writing: it is left for the next scan.
        public bool Busy;
        public bool Gone;
        public bool IsLink;
        public bool TooBig;
        public string Problem;
        internal FileStream Stream;

        public void Dispose()
        {
            if (Stream != null) { Stream.Dispose(); Stream = null; }
        }
    }

    public class Inbox
    {
        public const long MaxBytes = 3L * 1024 * 1024;
        public static readonly string[] Keys = { "incoming", "work", "done", "skipped", "duplicate", "unrecognized", "declined", "cancelled" };
        const uint NameSurrogate = 0x20000000;
        const uint GenericRead = 0x80000000;
        const uint ShareReadDelete = 0x1 | 0x4;
        const uint OpenExisting = 3;
        const uint OpenReparsePoint = 0x00200000;
        const uint BackupSemantics = 0x02000000;
        const uint ReadAttributes = 0x80;
        const uint ShareAll = 0x1 | 0x2 | 0x4;
        const uint AttributeReparsePoint = 0x400;
        const uint AttributeDirectory = 0x10;
        static readonly Regex Reserved = new Regex(@"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9]|CONIN\$|CONOUT\$)(\..*)?$", RegexOptions.IgnoreCase);
        // Files of other programs, left where they are: partial downloads and copies, Office locks.
        static readonly string[] TempExtensions = { ".crdownload", ".part", ".partial", ".tmp" };

        readonly string[] names;
        public string Root { get; private set; }

        // names: the folder of each state, in the order of Keys.
        public Inbox(string root, string[] names)
        {
            if (names == null || names.Length != Keys.Length) throw new ArgumentException("one folder name per state is needed");
            Root = root;
            this.names = names;
        }

        public string Folder(string key)
        {
            int index = Array.IndexOf(Keys, key);
            if (index < 0) throw new ArgumentException("unknown state folder " + key);
            return Path.Combine(Root, names[index]);
        }

        public string FolderName(string key) { return names[Array.IndexOf(Keys, key)]; }

        // Creates the folder of the link and its subfolders on first use; null, or what is wrong.
        public string Prepare()
        {
            try
            {
                Directory.CreateDirectory(Root);
                if (IsLink(Root)) return "the folder " + Root + " is a link to another place";
                foreach (string key in Keys)
                {
                    string folder = Folder(key);
                    Directory.CreateDirectory(folder);
                    if (IsLink(folder)) return "the folder " + folder + " is a link to another place";
                }
                return null;
            }
            catch (Exception e) { return e.Message; }
        }

        // The files directly in a state folder (no subfolders), the oldest write first. Hidden and system files,
        // desktop.ini, Office locks (~$...) and partial downloads are left out; an entry that cannot be read comes with
        // its problem, and a file that vanished meanwhile is not listed.
        public List<InboxFile> List(string key)
        {
            List<InboxFile> files = new List<InboxFile>();
            IEnumerator<FileInfo> entries = new DirectoryInfo(Folder(key)).EnumerateFiles().GetEnumerator();
            while (true)
            {
                FileInfo info;
                try
                {
                    if (!entries.MoveNext()) break;
                    info = entries.Current;
                }
                catch (Exception e)
                {
                    files.Add(new InboxFile { Name = "?", Problem = e.Message, WrittenUtc = DateTime.MaxValue });
                    break;
                }
                string name = "?";
                try
                {
                    name = info.Name;
                    if (Ignored(name)) continue;
                    FileAttributes attributes = info.Attributes;
                    if ((attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                    bool reparse = (attributes & FileAttributes.ReparsePoint) != 0;
                    files.Add(new InboxFile
                    {
                        Name = name,
                        Path = info.FullName,
                        Length = reparse ? 0 : info.Length,
                        WrittenUtc = info.LastWriteTimeUtc,
                        IsLink = reparse && IsLink(info.FullName)
                    });
                }
                catch (FileNotFoundException) { }
                catch (Exception e) { files.Add(new InboxFile { Name = name, Problem = e.Message, WrittenUtc = DateTime.MaxValue }); }
            }
            files.Sort(delegate (InboxFile a, InboxFile b)
            {
                int byTime = a.WrittenUtc.CompareTo(b.WrittenUtc);
                return byTime != 0 ? byTime : string.CompareOrdinal(a.Name, b.Name);
            });
            return files;
        }

        public static bool Ignored(string name)
        {
            if (name.StartsWith("~$", StringComparison.Ordinal)) return true;
            if (string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase)) return true;
            string extension = Path.GetExtension(name);
            foreach (string temp in TempExtensions)
                if (string.Equals(extension, temp, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // Opens a file for the inbox without following a link and keeps it open: others may read it, nobody may write
        // it. read: the bytes are read too (up to cap). A file open for writing elsewhere is busy; one past cap is too
        // big and not read.
        public static InboxOpen Open(string path, long cap, bool read)
        {
            InboxOpen opened = new InboxOpen();
            SafeFileHandle handle = OpenHandle(path, OpenReparsePoint, opened);
            if (handle == null) return opened;
            try
            {
                TagInfo tag;
                if (!GetFileInformationByHandleEx(handle, 9, out tag, (uint)Marshal.SizeOf(typeof(TagInfo))))
                {
                    opened.Problem = new Win32Exception(Marshal.GetLastWin32Error()).Message;
                    handle.Dispose();
                    return opened;
                }
                if ((tag.Attributes & AttributeDirectory) != 0) { opened.Problem = "a folder"; handle.Dispose(); return opened; }
                if ((tag.Attributes & AttributeReparsePoint) != 0)
                {
                    handle.Dispose();
                    if ((tag.ReparseTag & NameSurrogate) != 0) { opened.IsLink = true; return opened; }
                    // A cloud placeholder: opened again the usual way, which brings its content.
                    handle = OpenHandle(path, 0, opened);
                    if (handle == null) return opened;
                }
                opened.Stream = new FileStream(handle, FileAccess.Read);
                opened.Length = opened.Stream.Length;
                if (opened.Length > cap) { opened.TooBig = true; return opened; }
                if (!read) return opened;
                byte[] data = new byte[opened.Length];
                int done = 0;
                while (done < data.Length)
                {
                    int n = opened.Stream.Read(data, done, data.Length - done);
                    if (n <= 0) { opened.Problem = "the file ended before its length"; return opened; }
                    done += n;
                }
                opened.Data = data;
            }
            catch (Exception e)
            {
                opened.Problem = e.Message;
                if (opened.Stream == null) handle.Dispose();
            }
            return opened;
        }

        static SafeFileHandle OpenHandle(string path, uint flags, InboxOpen opened)
        {
            SafeFileHandle handle = CreateFileW(path, GenericRead, ShareReadDelete, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
            if (!handle.IsInvalid) return handle;
            int code = Marshal.GetLastWin32Error();
            handle.Dispose();
            // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION: someone still writes it; FILE_NOT_FOUND, PATH_NOT_FOUND: gone.
            if (code == 32 || code == 33) opened.Busy = true;
            else if (code == 2 || code == 3) opened.Gone = true;
            else opened.Problem = new Win32Exception(code).Message;
            return null;
        }

        // Whether the file at path is still the one this handle opened (volume serial and file index): a file put under
        // the same name meanwhile is not moved. Without a kept handle (a link) there is nothing to compare.
        public static bool SameFile(InboxOpen opened, string path)
        {
            if (opened == null || opened.Stream == null) return true;
            HandleInfo held, now;
            if (!GetFileInformationByHandle(opened.Stream.SafeFileHandle, out held)) return false;
            SafeFileHandle handle = CreateFileW(path, ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting,
                OpenReparsePoint | BackupSemantics, IntPtr.Zero);
            using (handle)
            {
                if (handle.IsInvalid || !GetFileInformationByHandle(handle, out now)) return false;
            }
            return held.VolumeSerial == now.VolumeSerial && held.IndexHigh == now.IndexHigh && held.IndexLow == now.IndexLow;
        }

        public static string Sha256Hex(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data);
                StringBuilder hex = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) hex.Append(b.ToString("x2"));
                return hex.ToString();
            }
        }

        // Moves a file into a state folder and returns the name it got there: a name taken there gets " (2)", " (3)"...
        // before the extension; nothing is overwritten. The handle of Open may stay open meanwhile.
        public string Move(string path, string key)
        {
            string folder = Folder(key);
            string name = Path.GetFileName(path);
            string stem = Path.GetFileNameWithoutExtension(name);
            string extension = Path.GetExtension(name);
            for (int number = 1; number < 10000; number++)
            {
                string candidate = number == 1 ? name : stem + " (" + number + ")" + extension;
                string target = Path.Combine(folder, candidate);
                if (File.Exists(target) || Directory.Exists(target)) continue;
                try
                {
                    File.Move(path, target);
                    return candidate;
                }
                catch (IOException)
                {
                    // Taken meanwhile: the next number; any other fault goes to the caller.
                    if (File.Exists(target) || Directory.Exists(target)) continue;
                    throw;
                }
            }
            throw new IOException("no free name for " + name);
        }

        // One plain folder name for a link from its connection string: Ref="..." of a server base, the last part of
        // File="..." of a file base or of ws="..." of a web base, otherwise the whole string; characters a file name
        // cannot hold become _. Eight hex digits of the SHA-256 of a normalized key keep two bases of the same name apart,
        // and the same base written another way (case, a trailing slash) in one folder: the server and the base in lower
        // case, the full path of a file base in lower case, the address of a web base in lower case, else the whole string.
        public static string BaseFolderName(string infobase)
        {
            string text = infobase ?? "";
            string name = null;
            string key = text;
            Match match = Regex.Match(text, "(?:^|;)\\s*Ref\\s*=\\s*\"?([^\";]*)", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                name = match.Groups[1].Value;
                Match server = Regex.Match(text, "(?:^|;)\\s*Srvr\\s*=\\s*\"?([^\";]*)", RegexOptions.IgnoreCase);
                key = "ref:" + (server.Success ? server.Groups[1].Value.Trim() : "").ToLowerInvariant() + "/" + name.Trim().ToLowerInvariant();
            }
            else
            {
                match = Regex.Match(text, "(?:^|;)\\s*(File|ws)\\s*=\\s*\"?([^\";]*)", RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    string value = match.Groups[2].Value.Trim();
                    if (string.Equals(match.Groups[1].Value, "File", StringComparison.OrdinalIgnoreCase))
                    {
                        string full = value;
                        try { full = Path.GetFullPath(value); } catch (Exception) { }
                        key = "file:" + full.TrimEnd('\\', '/').ToLowerInvariant();
                    }
                    else key = "ws:" + value.TrimEnd('/').ToLowerInvariant();
                    name = value.TrimEnd('\\', '/');
                    int cut = name.LastIndexOfAny(new[] { '\\', '/' });
                    if (cut >= 0) name = name.Substring(cut + 1);
                }
            }
            if (name == null) name = text;
            char[] invalid = Path.GetInvalidFileNameChars();
            StringBuilder clean = new StringBuilder();
            foreach (char c in name) clean.Append(c < 32 || Array.IndexOf(invalid, c) >= 0 ? '_' : c);
            name = clean.ToString().Trim().Trim('.', ' ');
            if (name.Length > 60) name = name.Substring(0, 60).Trim().Trim('.', ' ');
            if (name.Length == 0) name = "base";
            else if (Reserved.IsMatch(name)) name = "base_" + name;
            return name + "-" + Sha256Hex(Encoding.UTF8.GetBytes(key)).Substring(0, 8);
        }

        // A reparse point whose tag is a name surrogate (symbolic link, junction) points elsewhere; an unreadable tag counts
        // as a link too.
        static bool IsLink(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) return false;
            FindData data;
            IntPtr handle = FindFirstFileW(path, out data);
            if (handle == new IntPtr(-1)) return true;
            FindClose(handle);
            return (data.Reserved0 & NameSurrogate) != 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct HandleInfo
        {
            public uint Attributes;
            public uint CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
            public uint VolumeSerial;
            public uint SizeHigh, SizeLow;
            public uint Links;
            public uint IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);

        [StructLayout(LayoutKind.Sequential)]
        struct TagInfo
        {
            public uint Attributes;
            public uint ReparseTag;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct FindData
        {
            public uint Attributes;
            public uint CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
            public uint SizeHigh, SizeLow;
            public uint Reserved0, Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string AlternateName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        // Information class 9: FileAttributeTagInfo.
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out TagInfo info, uint size);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr FindFirstFileW(string name, out FindData data);

        [DllImport("kernel32.dll")]
        static extern bool FindClose(IntPtr handle);
    }
}
