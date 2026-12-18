using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace nsREDT
{
    /// <summary>
    /// Decides whether a file is "trash" (may be deleted so its folder counts as empty).
    /// One instance is shared by the scanner and the deleter so both apply identical rules.
    /// Immutable after construction, so it is safe to use from many threads.
    ///
    /// Pattern lines (one per line, case-insensitive):
    ///   name.ext   exact file name
    ///   *.tmp      wildcard (* = any characters)
    ///   /regex/    regular expression. If invalid (e.g. "/*.tmp$/") the body is used
    ///              as a wildcard instead, with any ^ and $ anchors removed.
    /// </summary>
    public sealed class TrashMatcher
    {
        private readonly HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<Regex> regexes = new List<Regex>();
        private readonly bool zeroLengthIsTrash;

        /// <summary>Descriptions of patterns that needed the wildcard fallback (for logging).</summary>
        public readonly List<string> Warnings = new List<string>();

        public TrashMatcher(string patternLines, bool zeroLengthIsTrash)
        {
            this.zeroLengthIsTrash = zeroLengthIsTrash;
            foreach (string pattern in SplitLines(patternLines))
            {
                if (pattern.Length > 2 && pattern.StartsWith("/") && pattern.EndsWith("/"))
                {
                    string body = pattern.Substring(1, pattern.Length - 2);
                    try
                    {
                        regexes.Add(new Regex(body, RegexOptions.IgnoreCase));
                    }
                    catch (ArgumentException ex)
                    {
                        string wildcard = body.TrimStart('^').TrimEnd('$');
                        Warnings.Add(string.Format("Invalid regex {0} ({1}), using wildcard {2}", pattern, ex.Message, wildcard));
                        AddWildcard(wildcard);
                    }
                }
                else if (pattern.Contains("*"))
                    AddWildcard(pattern);
                else
                    names.Add(pattern);
            }
        }

        private void AddWildcard(string pattern)
        {
            regexes.Add(new Regex("^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase));
        }

        public bool IsTrash(FileInfo file)
        {
            return (zeroLengthIsTrash && file.Length == 0)
                || names.Contains(file.Name)
                || regexes.Any(r => r.IsMatch(file.Name));
        }

        /// <summary>Split multi-line text into trimmed, non-blank lines.</summary>
        public static string[] SplitLines(string text)
        {
            return text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length != 0)
                .ToArray();
        }
    }

    /// <summary>
    /// Scans directory trees for folders that are empty or contain only trash files.
    /// Sub-folders are scanned in parallel. Each empty folder (other than a root) is passed
    /// to the onEmptyFolder callback, which is invoked on a worker thread.
    /// </summary>
    public sealed class FolderScanner
    {
        public int MaxDepth = 100;
        public bool IgnoreHiddenFolders;
        public bool KeepSystemFolders;
        public string[] IgnoreFolders = new string[0];

        private readonly TrashMatcher matcher;
        // (folder, hasTrashFiles, why Windows protects it or null)
        private readonly Action<DirectoryInfo, bool, string> onEmptyFolder;
        private CancellationToken token;

        private int folderCount, emptyCount, ignoredCount;
        public int FolderCount { get { return Volatile.Read(ref folderCount); } }
        public int EmptyCount { get { return Volatile.Read(ref emptyCount); } }
        public int IgnoredCount { get { return Volatile.Read(ref ignoredCount); } }

        /// <summary>Most recently visited folder (for status display only).</summary>
        public volatile string CurrentFolder = string.Empty;

        public FolderScanner(TrashMatcher matcher, Action<DirectoryInfo, bool, string> onEmptyFolder)
        {
            this.matcher = matcher;
            this.onEmptyFolder = onEmptyFolder;
        }

        /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
        public void Scan(IEnumerable<DirectoryInfo> roots, CancellationToken cancel)
        {
            token = cancel;
            foreach (DirectoryInfo root in roots)
                ScanFolder(root, 1);
            token.ThrowIfCancellationRequested();
        }

        /// <returns>true if the folder contains nothing but trash files and empty sub-folders.</returns>
        private bool ScanFolder(DirectoryInfo dir, int depth)
        {
            if (depth > MaxDepth || token.IsCancellationRequested)
                return false;

            Interlocked.Increment(ref folderCount);
            CurrentFolder = dir.FullName;

            bool hasTrash;
            bool hasRealFiles = ContainsRealFiles(dir, out hasTrash);

            DirectoryInfo[] subDirs;
            try
            {
                subDirs = dir.GetDirectories();
            }
            catch
            {
                return false;   // Unreadable folder - never delete it.
            }

            int nonEmptySubDirs = 0;
            Parallel.ForEach(subDirs, subDir =>
            {
                if (IsIgnored(subDir) || !ScanFolder(subDir, depth + 1))
                    Interlocked.Increment(ref nonEmptySubDirs);
            });

            bool isEmpty = !hasRealFiles && nonEmptySubDirs == 0 && !token.IsCancellationRequested;
            if (isEmpty && depth > 1)
            {
                Interlocked.Increment(ref emptyCount);
                string protectedReason = WindowsProtection.GetReason(dir, true);
                onEmptyFolder(dir, hasTrash, protectedReason);
                // A folder Windows protects stays, so its parent is not empty either.
                if (protectedReason != null)
                    return false;
            }
            return isEmpty;
        }

        /// <summary>True if the folder holds any non-trash file (or cannot be read).</summary>
        private bool ContainsRealFiles(DirectoryInfo dir, out bool hasTrash)
        {
            hasTrash = false;
            try
            {
                foreach (FileInfo file in dir.EnumerateFiles())
                {
                    if (!matcher.IsTrash(file))
                        return true;    // Stop at first real file.
                    hasTrash = true;
                }
                return false;
            }
            catch
            {
                return true;            // Play safe: unreadable means keep.
            }
        }

        private bool IsIgnored(DirectoryInfo dir)
        {
            FileAttributes attr = dir.Attributes;   // Cached from the GetDirectories() enumeration.
            bool ignore = (attr & FileAttributes.ReparsePoint) != 0     // Junction / symlink: never follow or delete.
                || (IgnoreHiddenFolders && (attr & FileAttributes.Hidden) != 0)
                || (KeepSystemFolders && (attr & FileAttributes.System) != 0)
                || IgnoreFolders.Any(f => dir.FullName.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0);

            if (ignore)
                Interlocked.Increment(ref ignoredCount);
            return ignore;
        }
    }

    public static class FolderDeleter
    {
        /// <summary>
        /// Delete trash files in a folder, then the folder itself. Directory.Delete is
        /// non-recursive, so it fails (safely) if anything else is still inside.
        /// </summary>
        public static bool TryDelete(DirectoryInfo dir, TrashMatcher matcher, bool deleteReadonly, Action<string> log)
        {
            try
            {
                dir.Refresh();
                if (!dir.Exists)
                    return false;

                foreach (FileInfo file in dir.GetFiles())
                {
                    if (!matcher.IsTrash(file))
                    {
                        log("Not empty " + dir.FullName + " (" + file.Name + ")");
                        return false;
                    }
                    if (deleteReadonly && file.IsReadOnly)
                        file.IsReadOnly = false;
                    file.Delete();
                }

                if (deleteReadonly && (dir.Attributes & FileAttributes.ReadOnly) != 0)
                    dir.Attributes &= ~FileAttributes.ReadOnly;

                dir.Delete();
                log(dir.FullName);
                return true;
            }
            catch (Exception ex)
            {
                log("Failed " + dir.FullName + " " + ex.Message);
                return false;
            }
        }
    }
}
