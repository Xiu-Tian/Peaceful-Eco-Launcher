using System;
using System.Collections.Generic;
using System.Data.OleDb;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Pel
{
    internal static partial class LauncherGameDirectoryDiscovery
    {
        private const int MaxIndexedGames = 500;
        private static readonly object IndexGate = new object();
        private static Task<string[]> pendingIndexQuery;

        // The Windows catalog is optional and may cover only part of a drive.
        // Overlap it with normal discovery; a stalled provider must not queue more queries.
        private static Task<string[]> StartIndexQuery()
        {
            lock (IndexGate)
            {
                if (pendingIndexQuery == null || pendingIndexQuery.IsCompleted)
                    pendingIndexQuery = Task.Run(QueryWindowsIndex);
                return pendingIndexQuery;
            }
        }

        private static string[] QueryWindowsIndex()
        {
            var paths = new List<string>();
            try
            {
                using (var connection = new OleDbConnection("Provider=Search.CollatorDSO;Extended Properties='Application=Windows';"))
                using (var command = connection.CreateCommand())
                {
                    connection.Open();
                    command.CommandTimeout = 2;
                    command.CommandText = "SELECT TOP " + MaxIndexedGames + " System.ItemPathDisplay FROM SystemIndex " +
                        "WHERE System.FileName = '.minecraft' AND System.ItemType = 'Directory'";
                    using (var rows = command.ExecuteReader())
                        while (rows.Read()) if (rows[0] is string path) paths.Add(path);
                }
            }
            catch (Exception) { /* Missing provider, disabled service or unavailable catalog. */ }
            return paths.ToArray();
        }

        private static string[] ReadGameIndex(string file)
        {
            if (string.IsNullOrEmpty(file)) return Array.Empty<string>();
            try
            {
                var info = new FileInfo(file);
                if (info.Exists && info.Length <= MaxConfigBytes && (info.Attributes & FileAttributes.ReparsePoint) == 0)
                    return File.ReadLines(file).Take(MaxIndexedGames).ToArray();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return Array.Empty<string>();
        }

        // Cache only verified game roots, never the directory tree, profiles or save names.
        private static void SaveGameIndex(string file, IEnumerable<string> matches)
        {
            if (string.IsNullOrEmpty(file)) return;
            string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(temp, matches.Take(MaxIndexedGames));
                if (File.Exists(file)) File.Replace(temp, file, null);
                else File.Move(temp, file);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally
            {
                try { File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        // Treat both indexes as untrusted hints. Check ancestors from the selected
        // root down, applying the same exclusions and stopping at the first game.
        private static void ProbeIndexPaths(IEnumerable<string> paths, FolderSearch search, ScanResult result, string windowsDirectory)
        {
            foreach (string path in paths)
            {
                if (search.Matches.Count >= MaxIndexedGames) break;
                if (string.IsNullOrEmpty(path) || path.Length < 4 || path[1] != ':' || path[2] != '\\' ||
                    !path.EndsWith(@"\.minecraft", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("%") || path.IndexOf(':', 2) >= 0 || search.Matches.Contains(path)) continue;
                try
                {
                    if (!string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase)) continue;
                    var parents = new Stack<DirectoryInfo>();
                    var current = new DirectoryInfo(path);
                    while (current != null && !search.Roots.Contains(current.FullName))
                    {
                        parents.Push(current);
                        current = current.Parent;
                    }
                    if (current == null || !IsOrdinaryDirectory(current.FullName)) continue;
                    foreach (var dir in parents)
                    {
                        bool windows = string.Equals(current.FullName, windowsDirectory, StringComparison.OrdinalIgnoreCase);
                        if (SkipSubtrees.Contains(dir.Name) || (windows && WindowsComponents.Contains(dir.Name)) ||
                            !IsOrdinaryDirectory(dir.FullName)) break;
                        current = dir;
                        if (!dir.Name.Equals(".minecraft", StringComparison.OrdinalIgnoreCase) || !HasGameStructure(dir.FullName)) continue;
                        RecordGameRoot(search, result, dir.FullName, MaxIndexedGames);
                        break;
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                    ex is ArgumentException || ex is NotSupportedException || ex is System.Security.SecurityException) { }
            }
        }
    }
}
