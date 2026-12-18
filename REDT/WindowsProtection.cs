using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows.Forms;
using Microsoft.Win32;

namespace nsREDT
{
    /// <summary>
    /// Detects folders Windows itself protects or depends on, which must never be deleted
    /// even when empty. (Desktop, Documents, ... carry the ReadOnly attribute only because
    /// Explorer uses it to flag a customized folder, so ReadOnly alone does not identify them.)
    ///
    ///   1. Known Folders  - Desktop, Documents, Downloads, OneDrive, AppData, ... for the
    ///                       current user, the Public profile, and the same paths in other profiles.
    ///   2. Controlled Folder Access - Defender ransomware protection blocks changes there.
    ///   3. Permissions    - an ACL that denies this user delete access.
    ///
    /// Thread-safe: the lookup tables are built once and then only read.
    /// </summary>
    public static class WindowsProtection
    {
        private sealed class Tables
        {
            // Full path -> display name.
            public readonly Dictionary<string, string> Known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // Path relative to a user profile (e.g. "Desktop", "AppData\Roaming") -> display name.
            public readonly Dictionary<string, string> ProfileRelative = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public string ProfilesRoot;     // e.g. C:\Users
            public readonly List<string> CfaRoots = new List<string>();
        }

        private static readonly Lazy<Tables> tables = new Lazy<Tables>(Build);
        private static readonly Lazy<HashSet<SecurityIdentifier>> mySids = new Lazy<HashSet<SecurityIdentifier>>(GetMySids);

        /// <summary>Build the lookup tables now (optional; otherwise done on first use).</summary>
        public static void Init()
        {
            Tables unused = tables.Value;
        }

        /// <returns>Why Windows protects the folder, or null if it does not.</returns>
        /// <param name="checkPermissions">Also read the folder ACL (slower; use for delete candidates).</param>
        public static string GetReason(DirectoryInfo dir, bool checkPermissions)
        {
            Tables t = tables.Value;
            string path = Normalize(dir.FullName);

            string name;
            if (t.Known.TryGetValue(path, out name))
                return "Windows known folder (" + name + ")";

            if (t.ProfilesRoot != null && path.StartsWith(t.ProfilesRoot + "\\", StringComparison.OrdinalIgnoreCase))
            {
                string rest = path.Substring(t.ProfilesRoot.Length + 1);
                int slash = rest.IndexOf('\\');
                if (slash < 0)
                    return "Windows user profile folder";
                if (t.ProfileRelative.TryGetValue(rest.Substring(slash + 1), out name))
                    return "Windows known folder (" + name + ") of user " + rest.Substring(0, slash);
            }

            foreach (string root in t.CfaRoots)
                if (path.Equals(root, StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                    return "Controlled Folder Access (Defender ransomware protection)";

            if (checkPermissions && DeleteDenied(dir))
                return "Folder permissions deny delete";

            return null;
        }

        private static string Normalize(string path)
        {
            try { path = Path.GetFullPath(path); } catch { /* keep as given */ }
            return path.Length > 3 ? path.TrimEnd('\\') : path;
        }

        #region ---- Table construction

        private static Tables Build()
        {
            Tables t = new Tables();
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(profile))
            {
                profile = Normalize(profile);
                DirectoryInfo parent = Directory.GetParent(profile);
                if (parent != null)
                    t.ProfilesRoot = Normalize(parent.FullName);
            }

            // First source wins the display name, so the friendliest names go first.
            foreach (Environment.SpecialFolder folder in Enum.GetValues(typeof(Environment.SpecialFolder)))
                Add(t, Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify), folder.ToString());

            // Every registered Known Folder (covers Downloads, Saved Games, OneDrive, ...).
            try
            {
                using (RegistryKey descriptions = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\FolderDescriptions"))
                {
                    if (descriptions != null)
                        foreach (string sub in descriptions.GetSubKeyNames())
                        {
                            Guid id;
                            if (!Guid.TryParse(sub, out id))
                                continue;
                            string name;
                            using (RegistryKey key = descriptions.OpenSubKey(sub))
                                name = key == null ? null : key.GetValue("Name") as string;
                            Add(t, GetKnownFolderPath(id), name);
                        }
                }
            }
            catch { /* fall back to the sources below */ }

            foreach (RegistryKey hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
                foreach (string keyName in new[] { "User Shell Folders", "Shell Folders" })
                    AddRegistryValues(t, hive, @"Software\Microsoft\Windows\CurrentVersion\Explorer\" + keyName);

            // OneDrive roots (personal and business accounts).
            foreach (string env in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
                Add(t, Environment.GetEnvironmentVariable(env), "OneDrive");
            try
            {
                using (RegistryKey accounts = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts"))
                    if (accounts != null)
                        foreach (string sub in accounts.GetSubKeyNames())
                            using (RegistryKey key = accounts.OpenSubKey(sub))
                                if (key != null)
                                    Add(t, key.GetValue("UserFolder") as string, "OneDrive");
            }
            catch { /* no OneDrive */ }

            // Paths inside the current profile also identify the same folder in other profiles.
            if (profile != null)
                foreach (KeyValuePair<string, string> kv in t.Known)
                    if (kv.Key.StartsWith(profile + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        string rel = kv.Key.Substring(profile.Length + 1);
                        if (!t.ProfileRelative.ContainsKey(rel))
                            t.ProfileRelative.Add(rel, kv.Value);
                    }

            AddControlledFolderAccess(t);
            return t;
        }

        private static void Add(Tables t, string path, string name)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            path = Normalize(Environment.ExpandEnvironmentVariables(path));
            if (path.Length <= 3 || !Path.IsPathRooted(path))
                return;     // Never treat a whole drive (or a virtual folder) as a known folder.
            if (string.IsNullOrEmpty(name) || name.StartsWith("{"))
                name = Path.GetFileName(path);
            if (!t.Known.ContainsKey(path))
                t.Known.Add(path, name);
        }

        private static void AddRegistryValues(Tables t, RegistryKey hive, string keyPath)
        {
            try
            {
                using (RegistryKey key = hive.OpenSubKey(keyPath))
                    if (key != null)
                        foreach (string name in key.GetValueNames())
                            Add(t, key.GetValue(name) as string, name);
            }
            catch { /* unreadable */ }
        }

        private const uint KF_FLAG_DONT_VERIFY = 0x4000;

        [DllImport("shell32.dll")]
        private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid,
            uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

        private static string GetKnownFolderPath(Guid id)
        {
            IntPtr ptr = IntPtr.Zero;
            try
            {
                return SHGetKnownFolderPath(id, KF_FLAG_DONT_VERIFY, IntPtr.Zero, out ptr) == 0
                    ? Marshal.PtrToStringUni(ptr) : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (ptr != IntPtr.Zero)
                    Marshal.FreeCoTaskMem(ptr);
            }
        }

        /// <summary>Folders guarded by Defender Controlled Folder Access, if it is on and blocks this app.</summary>
        private static void AddControlledFolderAccess(Tables t)
        {
            const string cfa = @"SOFTWARE\Microsoft\Windows Defender\Windows Defender Exploit Guard\Controlled Folder Access";
            const string policy = @"SOFTWARE\Policies\Microsoft\Windows Defender\Windows Defender Exploit Guard\Controlled Folder Access";
            try
            {
                object mode = ReadValue(policy, "EnableControlledFolderAccess") ?? ReadValue(cfa, "EnableControlledFolderAccess");
                if (!(mode is int) || (int)mode != 1)
                    return;     // 0 = off, 2 = audit only (nothing is blocked).

                string exe = Application.ExecutablePath;
                if (ValueNames(cfa + @"\AllowedApplications").Concat(ValueNames(policy + @"\AllowedApplications"))
                        .Any(app => string.Equals(Environment.ExpandEnvironmentVariables(app), exe, StringComparison.OrdinalIgnoreCase)))
                    return;

                // Default protected folders, for the current user and Public.
                foreach (Environment.SpecialFolder f in new[] {
                    Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures,
                    Environment.SpecialFolder.MyVideos, Environment.SpecialFolder.MyMusic,
                    Environment.SpecialFolder.Desktop, Environment.SpecialFolder.Favorites,
                    Environment.SpecialFolder.CommonDocuments, Environment.SpecialFolder.CommonPictures,
                    Environment.SpecialFolder.CommonVideos, Environment.SpecialFolder.CommonMusic,
                    Environment.SpecialFolder.CommonDesktopDirectory })
                    AddCfaRoot(t, Environment.GetFolderPath(f, Environment.SpecialFolderOption.DoNotVerify));

                foreach (string folder in ValueNames(cfa + @"\ProtectedFolders").Concat(ValueNames(policy + @"\ProtectedFolders")))
                    AddCfaRoot(t, Environment.ExpandEnvironmentVariables(folder));
            }
            catch { /* Defender settings unreadable */ }
        }

        private static void AddCfaRoot(Tables t, string path)
        {
            if (!string.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path))
                t.CfaRoots.Add(Normalize(path));
        }

        private static object ReadValue(string keyPath, string name)
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(keyPath))
                    return key == null ? null : key.GetValue(name);
            }
            catch
            {
                return null;
            }
        }

        private static string[] ValueNames(string keyPath)
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(keyPath))
                    return key == null ? new string[0] : key.GetValueNames();
            }
            catch
            {
                return new string[0];
            }
        }

        #endregion

        #region ---- Permissions

        private static HashSet<SecurityIdentifier> GetMySids()
        {
            HashSet<SecurityIdentifier> sids = new HashSet<SecurityIdentifier>();
            using (WindowsIdentity me = WindowsIdentity.GetCurrent())
            {
                if (me.User != null)
                    sids.Add(me.User);
                if (me.Groups != null)
                    foreach (IdentityReference group in me.Groups)
                    {
                        SecurityIdentifier sid = group as SecurityIdentifier;
                        if (sid != null)
                            sids.Add(sid);
                    }
            }
            return sids;
        }

        /// <summary>
        /// True if an ACL denies this user deleting the folder. Windows allows the delete when
        /// either the folder grants Delete or its parent grants "Delete subfolders and files",
        /// so a deny on the folder only counts if the parent does not grant that right.
        /// </summary>
        private static bool DeleteDenied(DirectoryInfo dir)
        {
            try
            {
                if (!HasRule(dir, FileSystemRights.Delete, AccessControlType.Deny))
                    return false;
                DirectoryInfo parent = dir.Parent;
                return parent == null
                    || !HasRule(parent, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Allow)
                    || HasRule(parent, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Deny);
            }
            catch
            {
                return false;   // Unreadable ACL: let the delete attempt decide.
            }
        }

        private static bool HasRule(DirectoryInfo dir, FileSystemRights right, AccessControlType type)
        {
            DirectorySecurity security = dir.GetAccessControl(AccessControlSections.Access);
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                if (rule.AccessControlType == type
                    && (rule.FileSystemRights & right) == right
                    && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0
                    && mySids.Value.Contains((SecurityIdentifier)rule.IdentityReference))
                    return true;
            return false;
        }

        #endregion
    }
}
