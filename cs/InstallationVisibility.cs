using System;
using System.Collections.Generic;
using System.IO;

namespace Pel
{
    // Scanning happens on other request threads, so AsyncLocal cannot guard it.
    // A task publishes new version directories only after its completion/rollback.
    internal sealed class InstallationVisibility : IDisposable
    {
        private static readonly object Gate = new object();
        private static readonly HashSet<InstallationVisibility> Active = new HashSet<InstallationVisibility>();
        private readonly string root;
        private readonly HashSet<string> existing;

        public InstallationVisibility(string gameRoot)
        {
            root = Path.GetFullPath(Path.Combine(gameRoot, "versions"));
            existing = new HashSet<string>(Directory.Exists(root)
                ? Directory.GetDirectories(root) : new string[0], StringComparer.OrdinalIgnoreCase);
            lock (Gate) Active.Add(this);
        }

        internal static bool IsPending(string directory)
        {
            string full = Path.GetFullPath(directory);
            lock (Gate)
                foreach (var task in Active)
                    if (string.Equals(Path.GetDirectoryName(full), task.root, StringComparison.OrdinalIgnoreCase)
                        && !task.existing.Contains(full)) return true;
            return false;
        }

        public void Dispose() { lock (Gate) Active.Remove(this); }
    }
}
