using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Pel
{
    internal sealed class ConfigurationTarget
    {
        public string Id, Key, Name, GameDir, StorageRoot, McVersion, Loader, LoaderVersion;
    }

    internal static class ConfigurationTargets
    {
        internal static List<ConfigurationTarget> ReadAll()
        {
            var targets = new List<ConfigurationTarget>();
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var version in StartupVersions.ReadAll(Store.LoadSettings()))
            {
                string id = Json.Str(Json.Pick(version, "id"));
                string gameDir = Json.Str(Json.Pick(version, "gameRoot"));
                string storageRoot = Json.Str(Json.Pick(version, "gameDir"));
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(gameDir) || string.IsNullOrWhiteSpace(storageRoot)
                    || !Directory.Exists(gameDir)) continue;
                var target = new ConfigurationTarget
                {
                    Id = id, Name = Json.Str(Json.Pick(version, "name"), id),
                    GameDir = Path.GetFullPath(gameDir), StorageRoot = Path.GetFullPath(storageRoot),
                    McVersion = Json.Str(Json.Pick(version, "mc"), ""), Loader = Json.Str(Json.Pick(version, "loader"), ""),
                    LoaderVersion = Json.Str(Json.Pick(version, "loaderVersion"), ""),
                };
                target.Key = KeyFor(target.Id, target.GameDir);
                if (keys.Add(target.Key)) targets.Add(target);
            }
            return targets;
        }

        internal static bool IsRunning(ConfigurationTarget target)
        {
            lock (Launcher.Running)
                return Launcher.Running.Values.Any(game =>
                {
                    try { if (game.Process != null && game.Process.HasExited) return false; } catch { }
                    // GameDir identifies the storage root; WorkingDir is where options.txt/config actually live.
                    return SameDirectory(game.WorkingDir, target.GameDir)
                        || (string.Equals(game.Version, target.Id, StringComparison.OrdinalIgnoreCase)
                            && SameDirectory(game.GameDir, target.StorageRoot));
                });
        }

        internal static bool SameDirectory(string a, string b) =>
            !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
            && string.Equals(NormalizePath(a), NormalizePath(b), StringComparison.OrdinalIgnoreCase);

        private static string NormalizePath(string path)
        {
            try { return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch { return path; }
        }

        // Keep existing mod-config selection keys and backup directory IDs unchanged.
        internal static string KeyFor(string id, string gameDir)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(NormalizePath(gameDir).ToLowerInvariant());
            using (var sha = SHA256.Create())
                return id + "@" + BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").Substring(0, 16).ToLowerInvariant();
        }
    }
}
